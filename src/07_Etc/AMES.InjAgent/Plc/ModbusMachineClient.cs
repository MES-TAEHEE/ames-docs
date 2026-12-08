using System.Net.Sockets;
using AMES.InjAgent.Core;
using NModbus;

namespace AMES.InjAgent.Plc;

/// <summary>
/// 사출기 Modbus TCP 클라이언트 (NModbus). 주소·형식·유닛 ID 는 <see cref="ModbusMap"/>(기본값 = 원본 에이전트 맵). 읽기 전용.
/// 읽기 실패 시 연결을 버리고 예외를 올린다 → 폴러가 로그 후 다음 tick 에 재접속.
/// </summary>
public sealed class ModbusMachineClient : IInjectionMachine, IDisposable
{
    private readonly string _ip;
    private readonly int _port;
    private readonly ModbusMap _map;
    private readonly object _sync = new();
    private TcpClient? _tcp;
    private IModbusMaster? _master;
    private volatile bool _connected;
    private bool _disposed;
    private DateTime _lastConnectAttempt = DateTime.MinValue;
    private DateTime _lastRequestEnd = DateTime.MinValue;

    public ModbusMachineClient(string ip, int port = 502, ModbusMap? map = null)
    {
        _ip = ip;
        _port = port;
        _map = map ?? ModbusMap.Default;
    }

    public bool Connected => _connected;

    public bool EnsureConnected()
    {
        lock (_sync)
        {
            if (_disposed) return false;
            if (_tcp?.Connected == true) return true;
            if ((DateTime.UtcNow - _lastConnectAttempt).TotalMilliseconds < 1000) return false; // 백오프
            _lastConnectAttempt = DateTime.UtcNow;
            CleanupLocked();
            var tcp = new TcpClient();
            try
            {
                if (!tcp.ConnectAsync(_ip, _port).Wait(1000)) { tcp.Close(); return false; }
                tcp.ReceiveTimeout = 1000;
                _master = new ModbusFactory().CreateMaster(tcp);
                _master.Transport.ReadTimeout = 1000;
                _master.Transport.WriteTimeout = 1000;
                _tcp = tcp;
                _connected = true;
                return true;
            }
            catch
            {
                try { tcp.Close(); } catch { }
                CleanupLocked();
                return false;
            }
        }
    }

    public long   ReadShotCount()      => ReadLong(_map.ShotAddress);
    public string ReadMoldCode()
    {
        // 글자 수 레지스터가 있으면(HICOM 5100) 그만큼만 — 자유 문자열 뒤의 찌꺼기를 금형명으로 읽지 않는다.
        if (_map.MoldLengthAddress is { } lengthAddress)
        {
            int length = Read(lengthAddress, 1)[0];
            if (length == 0) return string.Empty;
            ushort words = (ushort)Math.Min(_map.MoldWords, (length + 1) / 2);
            var text = PlcCodec.ToAscii(Read(_map.MoldAddress, words), _map.ByteHighFirst);
            return text.Length > length ? text[..length] : text;
        }
        return PlcCodec.ToAscii(Read(_map.MoldAddress, _map.MoldWords), _map.ByteHighFirst);
    }
    public long   ReadLong(int addr)   => PlcCodec.ToInt64(Read((ushort)addr, _map.LongWords), _map.WordHighFirst);
    public float  ReadFloat(int addr)  => PlcCodec.ToFloat(Read((ushort)addr, 2), _map.WordHighFirst);

    ushort[] Read(ushort address, ushort count)
    {
        lock (_sync)
        {
            if (_master is null) throw new InvalidOperationException("modbus not connected");
            try
            {
                // 장비가 요구하는 요청 간격(HICOM 60ms)을 지킨다 — 한 폴링에서 샷·금형명 등을 연달아 읽어도 그 안쪽이다.
                int wait = _map.RequestIntervalMs - (int)(DateTime.UtcNow - _lastRequestEnd).TotalMilliseconds;
                if (wait > 0) Thread.Sleep(wait);
                try
                {
                    return _map.InputRegister
                        ? _master.ReadInputRegisters(_map.UnitId, address, count)
                        : _master.ReadHoldingRegisters(_map.UnitId, address, count);
                }
                finally { _lastRequestEnd = DateTime.UtcNow; }
            }
            catch
            {
                CleanupLocked();
                throw;
            }
        }
    }

    public void Disconnect() { lock (_sync) CleanupLocked(); }

    void CleanupLocked()
    {
        _connected = false;
        try { _master?.Dispose(); } catch { }
        try { _tcp?.Close(); } catch { }
        _master = null;
        _tcp = null;
    }

    public void Dispose()
    {
        lock (_sync)
        {
            _disposed = true;
            CleanupLocked();
        }
    }
}
