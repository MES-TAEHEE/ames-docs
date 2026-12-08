namespace AMES.Gateway;

/// <summary>appsettings <c>Gateway</c> 섹션. 클라이언트 키는 파일에 넣지 않고 환경변수 <c>Gateway__Clients__{이름}__Key</c> 로 준다.</summary>
public sealed class GatewayOptions
{
    /// <summary>고객사 호출 제한 시간. MES Worker 의 기본 60초보다 짧아야 MES 가 504 를 받아 볼 수 있다.</summary>
    public int TimeoutSec { get; set; } = 55;

    /// <summary>같은 요청의 성공 응답을 다시 쓰는 시간(초). 기본 0 = 끔 — 호출할 때마다 고객사에서 새로 받는다(12-04 사용자 결정).</summary>
    public int CacheSeconds { get; set; }

    public int MaxRequestBytes { get; set; } = 64 * 1024;

    /// <summary>중계 기록 폴더(상대 경로는 실행 폴더 기준). 비우면 파일 기록 없음.</summary>
    public string LogDir { get; set; } = "logs";

    public Dictionary<string, GatewaySite> Sites { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, GatewayClient> Clients { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class GatewaySite
{
    /// <summary>고객사 EOS 조회 URL.</summary>
    public string Url { get; set; } = "";

    /// <summary>통과시키는 조회 이름. 여기 없는 <c>SQL</c> 값은 고객사로 보내지 않는다.</summary>
    public string[] AllowedSql { get; set; } = [];
}

public sealed class GatewayClient
{
    /// <summary><c>X-Gateway-Key</c> 값(16자 이상). 짧거나 비면 그 클라이언트는 닫힌다.</summary>
    public string? Key { get; set; }

    /// <summary>비면 IP 제한 없음.</summary>
    public string[] AllowedIps { get; set; } = [];
}
