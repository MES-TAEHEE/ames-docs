using AMES.InjAgent.Plc;
using AMES.Updater;
using Microsoft.Extensions.Configuration;

namespace AMES.InjAgent.Core;

public sealed class MachineConfig
{
    public string EquipId    { get; set; } = string.Empty;
    public string LineId     { get; set; } = string.Empty;
    public string ModbusIp   { get; set; } = string.Empty;
    public int    ModbusPort { get; set; } = 502;
    public string FenetIp    { get; set; } = string.Empty;
    public int    FenetPort  { get; set; } = 2004;
    /// <summary>false = 취출 로봇 통신 없이 사출기만 읽는다(LOT 은 만들고 로봇 송신·검사 판정 없음). FenetIp 불필요.</summary>
    public bool   RobotEnabled { get; set; } = true;
    /// <summary>사출기 Modbus 주소·형식 — 설정에 없으면 기본 맵.</summary>
    public ModbusMap Map     { get; set; } = ModbusMap.Default;
}

/// <summary>appsettings.json 1회 로드 (Pop AppConfig 와 같은 패턴).</summary>
public sealed class AgentConfig
{
    public string              ConnectionString { get; }
    public int                 PollingMs        { get; }
    /// <summary>스캔 확정 뒤에 온 로봇 NG 를 자동 불량 등록할 불량코드. 비우면 경고 로그만 남긴다.</summary>
    public string?             LateNgDefectCode { get; }
    public List<MachineConfig> Machines         { get; }
    /// <summary>자동 업데이트(Update 절). ApplyHour 기본 3 — 생산 중 재시작을 피해 새벽에 적용한다. Source 가 비면 끔.</summary>
    public AppUpdateSettings Update { get; }

    private static readonly Lazy<AgentConfig> _instance = new(Load);
    public static AgentConfig Current => _instance.Value;

    private AgentConfig(IConfigurationRoot root)
    {
        Update = new AppUpdateSettings(root["Update:Source"],
            int.TryParse(root["Update:CheckIntervalMinutes"], out var uim) && uim > 0 ? uim : 30,
            int.TryParse(root["Update:ApplyHour"], out var uah) && uah is >= 0 and <= 23 ? uah : 3,
            root["Update:Channel"]);
        ConnectionString = root.GetConnectionString("AMES")
            ?? throw new InvalidOperationException("ConnectionStrings:AMES is missing in appsettings.json");
        PollingMs = int.TryParse(root["Agent:PollingMs"], out var ms) ? ms : 100;
        LateNgDefectCode = string.IsNullOrWhiteSpace(root["Agent:LateNgDefectCode"]) ? null : root["Agent:LateNgDefectCode"]!.Trim();

        Machines = new List<MachineConfig>();
        foreach (var m in root.GetSection("Agent:Machines").GetChildren())
        {
            bool robot = ParseBool(m, "RobotEnabled", true);
            Machines.Add(new MachineConfig
            {
                EquipId    = m["EquipId"]  ?? throw new InvalidOperationException("Machines[].EquipId missing"),
                LineId     = m["LineId"]   ?? throw new InvalidOperationException("Machines[].LineId missing"),
                ModbusIp   = m["ModbusIp"] ?? throw new InvalidOperationException("Machines[].ModbusIp missing"),
                ModbusPort = int.TryParse(m["ModbusPort"], out var mp) ? mp : 502,
                FenetIp    = m["FenetIp"]  ?? (robot ? throw new InvalidOperationException("Machines[].FenetIp missing") : string.Empty),
                FenetPort  = int.TryParse(m["FenetPort"], out var fp) ? fp : 2004,
                RobotEnabled = robot,
                Map        = ParseMap(m),
            });
        }
        if (Machines.Count == 0)
            throw new InvalidOperationException("Agent:Machines is empty in appsettings.json");
    }

    /// <summary>
    /// 설비 항목의 Modbus 맵. 없는 값은 기본값, 잘못 쓴 값은 시작 때 오류 —
    /// 조용히 기본값으로 읽으면 엉뚱한 주소로 LOT 을 만들 수 있다.
    /// </summary>
    public static ModbusMap ParseMap(IConfigurationSection m)
    {
        // 프로필(MapProfile)을 바탕으로 두고, 설정에 적은 항목만 덮어쓴다.
        var profileName = m["MapProfile"];
        var d = string.IsNullOrWhiteSpace(profileName) ? ModbusMap.Default
              : ModbusMap.Profile(profileName) ?? throw new InvalidOperationException($"Machines[].MapProfile unknown: '{profileName}' (Default, HicomGamma)");
        ushort Num(string key, ushort fallback)
        {
            var v = m[key];
            if (string.IsNullOrWhiteSpace(v)) return fallback;
            return ushort.TryParse(v, out var n) ? n
                 : throw new InvalidOperationException($"Machines[].{key} is not a number: '{v}'");
        }

        var unit      = Num("UnitId", d.UnitId);
        var moldWords = Num("MoldWords", d.MoldWords);
        var longWords = Num("LongWords", d.LongWords);
        if (unit > 255) throw new InvalidOperationException($"Machines[].UnitId must be 0-255: {unit}");
        if (moldWords is < 1 or > 60) throw new InvalidOperationException($"Machines[].MoldWords must be 1-60: {moldWords}");
        if (longWords is not (2 or 4)) throw new InvalidOperationException($"Machines[].LongWords must be 2 or 4: {longWords}");

        int interval = int.TryParse(m["RequestIntervalMs"], out var ri) ? ri
                     : string.IsNullOrWhiteSpace(m["RequestIntervalMs"]) ? d.RequestIntervalMs
                     : throw new InvalidOperationException($"Machines[].RequestIntervalMs is not a number: '{m["RequestIntervalMs"]}'");
        if (interval is < 0 or > 10000) throw new InvalidOperationException($"Machines[].RequestIntervalMs must be 0-10000: {interval}");

        return new ModbusMap
        {
            UnitId        = (byte)unit,
            RequestIntervalMs = interval,
            MoldLengthAddress = string.IsNullOrWhiteSpace(m["MoldLengthAddress"]) ? d.MoldLengthAddress : Num("MoldLengthAddress", 0),
            InputRegister = ParseBool(m, "InputRegister", d.InputRegister),
            ShotAddress   = Num("ShotAddress", d.ShotAddress),
            MoldAddress   = Num("MoldAddress", d.MoldAddress),
            MoldWords     = moldWords,
            LongWords     = longWords,
            WordHighFirst = ParseBool(m, "WordHighFirst", d.WordHighFirst),
            ByteHighFirst = ParseBool(m, "ByteHighFirst", d.ByteHighFirst),
        };
    }

    private static bool ParseBool(IConfigurationSection m, string key, bool fallback)
    {
        var v = m[key];
        if (string.IsNullOrWhiteSpace(v)) return fallback;
        return bool.TryParse(v, out var b) ? b
             : throw new InvalidOperationException($"Machines[].{key} must be true or false: '{v}'");
    }

    private static Action<Microsoft.Extensions.Configuration.Json.JsonConfigurationSource> LocalSettings()
    {
        var file = AppPaths.LocalSettingsFile("InjAgent");
        return s =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            s.FileProvider = new Microsoft.Extensions.FileProviders.PhysicalFileProvider(Path.GetDirectoryName(file)!);
            s.Path = Path.GetFileName(file); s.Optional = true; s.ReloadOnChange = false;
        };
    }

    private static AgentConfig Load()
    {
        var basePath = Path.GetDirectoryName(AppContext.BaseDirectory)!;
        var env = Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT")
            ?? Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT")
            ?? "Production";
        var root = new ConfigurationBuilder()
            .SetBasePath(basePath)
            .AddJsonFile("appsettings.json", optional: false, reloadOnChange: false)
            .AddJsonFile($"appsettings.{env}.json", optional: true, reloadOnChange: false)
            .AddJsonFile(LocalSettings())   // PC별 덮어쓰기 %LocalAppData%\AMES\InjAgent\appsettings.local.json (업데이트로 지워지지 않음)
            .Build();
        return new AgentConfig(root);
    }
}
