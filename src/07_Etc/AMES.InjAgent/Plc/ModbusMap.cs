namespace AMES.InjAgent.Plc;

/// <summary>
/// 사출기 Modbus 주소·형식 (12-04 — 설비별 설정, appsettings <c>Agent:Machines[]</c>).
/// 기본값은 예전 에이전트(Ax.Injection_Agent)·<c>registers.json</c> 에서 넘어온 맵이다:
/// 샷카운트 5000(LONG 4워드)·금형 5330(ASCII 6워드), 유닛 1, Holding(FC03), 낮은 주소 = 하위 워드, 앞 글자 = 하위 바이트.
/// 현장 제어기가 다르면 코드 수정 없이 설정만 바꾼다. LS엠트론 HICOM-Gamma 는 프로필 <see cref="HicomGamma"/>(12-08).
/// </summary>
public sealed record ModbusMap
{
    public byte   UnitId        { get; init; } = 1;
    /// <summary>true = Input Register(FC04), false = Holding Register(FC03).</summary>
    public bool   InputRegister { get; init; }
    public ushort ShotAddress   { get; init; } = 5000;
    public ushort MoldAddress   { get; init; } = 5330;
    public ushort MoldWords     { get; init; } = 6;
    /// <summary>
    /// 금형명 글자 수가 들어 있는 레지스터(UINT). 있으면 그 글자 수만큼만 금형명으로 쓴다(HICOM: 5100 글자 수, 5102~ 글자).
    /// 없으면(기본) <see cref="MoldWords"/> 워드를 모두 읽고 끝의 NUL 만 뗀다.
    /// </summary>
    public ushort? MoldLengthAddress { get; init; }
    /// <summary>LONG 값(샷카운트·사출조건 LONG)의 워드 수 — 4(64비트) 또는 2(32비트).</summary>
    public ushort LongWords     { get; init; } = 4;
    /// <summary>여러 워드 값에서 낮은 주소가 상위 워드인지(일반 Modbus 관례 "ABCD"). false = 낮은 주소가 하위 워드.</summary>
    public bool   WordHighFirst { get; init; }
    /// <summary>문자열에서 레지스터의 상위 바이트가 앞 글자인지(일반 Modbus 관례). false = 하위 바이트가 앞 글자.</summary>
    public bool   ByteHighFirst { get; init; }
    /// <summary>요청과 요청 사이 최소 간격(ms). HICOM-Gamma 는 60ms 이상을 요구한다(벤더 문서) — 기본 60.</summary>
    public int    RequestIntervalMs { get; init; } = 60;

    public static ModbusMap Default { get; } = new();

    /// <summary>
    /// LS엠트론 HICOM-Gamma(KEBA) 메모리맵 2024-05-20판 + 12-07 현장 기록. 포트 502, 유닛 1(공정 데이터), FC03 만(FC04 없음),
    /// DINT·FLOAT 2워드(낮은 주소 = 하위 워드), 문자열은 하위 바이트가 앞 글자, 금형명 5100(글자 수)·5102~(최대 96자).
    /// 샷카운트 5000 은 후보 3개(2000·5000·5318) 중 하나 — 현장에서 사출 중 오르는 것으로 확정할 때까지 잠정(12-08).
    /// </summary>
    public static ModbusMap HicomGamma { get; } = new()
    {
        UnitId = 1, InputRegister = false, LongWords = 2, ShotAddress = 5000,
        MoldLengthAddress = 5100, MoldAddress = 5102, MoldWords = 48,
        WordHighFirst = false, ByteHighFirst = false, RequestIntervalMs = 60,
    };

    /// <summary>설정 <c>MapProfile</c> 이름 → 프로필. 모르는 이름이면 null.</summary>
    public static ModbusMap? Profile(string name) => name.Trim().ToLowerInvariant() switch
    {
        "default" or "ames" => Default,
        "hicomgamma" or "hicom-gamma" or "hicom" => HicomGamma,
        _ => null,
    };
}
