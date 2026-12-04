namespace AMES.Data.Services.Srm;

/// <summary>
/// 서연이화 공장 고객 — 업로드 화면(PP-001·PP-002)의 고객 선택은 이 고객들로만 제한한다(고객이 고정이라 품번 매핑은 두지 않는다).
/// 11-30: 고객 ID 를 코드에 고정하지 않고 고객 마스터에서 유형 PLANT · 상태 ACTIVE 인 고객으로 고른다 — 고객 ID 가 SAP 거래처 코드로
/// 바뀌거나(CUS-SAV → SESV) SAP 에서 새 공장 고객을 받아도 코드를 고치지 않는다.
/// </summary>
public static class PlantCustomers
{
    public const string PlantType = "PLANT";
    public const string ActiveStatus = "ACTIVE";

    public static bool Is(string? customerType, string? status) =>
        string.Equals(customerType?.Trim(), PlantType, StringComparison.OrdinalIgnoreCase)
        && string.Equals(status?.Trim(), ActiveStatus, StringComparison.OrdinalIgnoreCase);

    public static bool Is(Repositories.MasterDataRepository.CustomerRow c) => Is(c.CustomerType, c.Status);
}

/// <summary>
/// SRM 연동 설정(공통코드 SW_POSYNC_SOURCE · SW_DPSYNC_SOURCE)의 설명란 "CORCD=…;BIZCD=…;VENDCD=…;PURC_ORG=…" 에서
/// 협력사 코드를 읽어 업로드 파일의 업체 코드와 대조한다. 설정이 없으면 대조할 수 없으므로 건너뛴다(경고만).
/// 업로드 대조는 UPLOAD_VENDCD 를 먼저 쓰고, 없으면 VENDCD 를 쓴다(12-04 — EOS 수집의 VENDCD(312598)와 고객사 파일의 업체 코드가 다르다).
/// API 수집은 UPLOAD_VENDCD 를 보지 않는다.
/// </summary>
public static class SrmVendorCheck
{
    /// <summary>설명란 한 줄에서 VENDCD 값. 없으면 null.</summary>
    public static string? VendCdOf(string? description) => ValueOf(description, "VENDCD");

    /// <summary>설명란 한 줄에서 업로드 대조 전용 UPLOAD_VENDCD 값. 없으면 null.</summary>
    public static string? UploadVendCdOf(string? description) => ValueOf(description, "UPLOAD_VENDCD");

    static string? ValueOf(string? description, string key)
    {
        if (string.IsNullOrWhiteSpace(description)) return null;
        foreach (var part in description.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0) continue;
            if (!part[..eq].Trim().Equals(key, StringComparison.OrdinalIgnoreCase)) continue;
            var v = part[(eq + 1)..].Trim();
            return v.Length == 0 ? null : v;
        }
        return null;
    }

    /// <summary>VENDCD 값 하나를 협력사 코드 목록으로 — 「309224,312598」 처럼 쉼표로 여러 개(11-25, 같은 고객이 차종마다 다른 코드로 발주). 공백·빈 조각·중복은 뺀다.</summary>
    public static IReadOnlyList<string> Split(string? vendCd) =>
        string.IsNullOrWhiteSpace(vendCd) ? []
        : vendCd.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>
    /// 고객의 업로드 대조용 협력사 코드 목록(쉼표로 나눈 뒤 중복 제거). 활성 소스 어느 한 곳에라도 UPLOAD_VENDCD 가 있으면
    /// 그 값들만 쓰고, 하나도 없으면 VENDCD 를 쓴다. 빈 목록이면 대조 불가.
    /// </summary>
    public static IReadOnlyList<string> ConfiguredVendors(IEnumerable<string?> descriptions)
    {
        var all    = descriptions.ToList();
        var upload = all.SelectMany(d => Split(UploadVendCdOf(d))).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return upload.Count > 0 ? upload
             : all.SelectMany(d => Split(VendCdOf(d))).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>샘플 파일에 넣을 업체 코드: 고객 설정의 첫 VENDCD, 없으면 자리표시자(대조 대상 아님).</summary>
    public static string PickVendor(IReadOnlyList<string> configured, string placeholder) =>
        configured.Count > 0 ? configured[0] : placeholder;

    public enum Verdict { NotConfigured, Match, Mismatch }

    /// <summary>파일의 업체 코드가 고객의 협력사 코드와 맞는지. 파일 코드가 비면 대조하지 않는다(NotConfigured 로 취급).</summary>
    public static Verdict Judge(string? fileVendor, IReadOnlyList<string> configured)
    {
        if (configured.Count == 0 || string.IsNullOrWhiteSpace(fileVendor)) return Verdict.NotConfigured;
        return configured.Contains(fileVendor.Trim(), StringComparer.OrdinalIgnoreCase) ? Verdict.Match : Verdict.Mismatch;
    }
}
