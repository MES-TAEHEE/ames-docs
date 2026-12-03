using System.Net.Http.Headers;
using AMES.Data.Services.DemandPlan;

namespace AMES.Api.Workers.DemandPlanSync;

/// <summary>
/// 고객사 SRM MM30011(일별 구매계획, JIT) 호출(잠정 계약, 스펙 §6): GET {URL}?CORCD=&amp;BIZCD=&amp;PURC_ORG=&amp;VENDCD=&amp;PLAN_DATE=yyyy-MM-dd,
/// 응답은 <see cref="SrmMipMapper.Parse"/> 가 처리하는 JSON 봉투. 인증은 PoSync 와 같은 규칙(<see cref="SrmAuth"/>).
/// 매개변수 이름 <see cref="PlanDateParam"/> 은 잠정이라 실제 SRM 이름으로 바뀌면 이 상수만 고친다.
/// 소스 TYPE=EOS(12-01 Georgia)는 EOS 계획 조회 API — POST {URL} JSON 본문(<see cref="EosPlanMapper.BuildBody"/>, IN_VENDCD·IN_PLAN_DATE),
/// 협력사 코드마다 한 번씩 부르고 주 단위 응답을 <see cref="EosPlanMapper.ToMip"/> 로 같은 봉투로 바꾼다. 인증 행이 없으면 인증 없이 부른다.
/// </summary>
public sealed class HttpDemandPlanSource(IHttpClientFactory http, IConfiguration cfg) : IDemandPlanSource
{
    public const string ClientName = "demand-plan-sync";
    public const string PlanDateParam = "PLAN_DATE";   // 잠정 — SRM 이 정한 이름으로 바꾼다(스펙 §6)

    public async Task<SrmMipResponse> FetchAsync(DemandPlanSource s, DateOnly planDate, CancellationToken ct)
    {
        var client = http.CreateClient(ClientName);
        client.Timeout = TimeSpan.FromSeconds(ScheduledWorkerSettings.TimeoutSec(s.TimeoutSec, cfg));
        if (s.IsEos)
        {
            var rows = new List<EosPlanRow>();
            var raws = new List<string>();
            foreach (var vend in AMES.Data.Services.Srm.SrmVendorCheck.Split(s.VendCd))
            {
                var body = await SendAsync(client, BuildEosRequest(s, vend, planDate), ct);
                raws.Add(body);
                rows.AddRange(EosPlanMapper.ParseRows(body));
            }
            var mip = EosPlanMapper.ToMip(rows, s.VendCd, planDate);
            mip.EosRows = rows;   // 계획 이력 저장용(12-02) — 받은 그대로
            mip.RawJson = raws.Count == 1 ? raws[0] : "[" + string.Join(",", raws) + "]";
            return mip;
        }
        using var req  = BuildRequest(s, planDate);
        using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode) throw new HttpRequestException($"HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}: {Head(text)}");
        return SrmMipMapper.Parse(text);
    }

    static async Task<string> SendAsync(HttpClient client, HttpRequestMessage request, CancellationToken ct)
    {
        using var req  = request;
        using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode) throw new HttpRequestException($"HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}: {Head(text)}");
        return text;
    }

    internal static HttpRequestMessage BuildEosRequest(DemandPlanSource s, string vendCd, DateOnly planDate)
    {
        var query = new List<KeyValuePair<string, string>>();
        var (header, extra) = SrmAuth.Apply(query, s.AuthScheme, s.AuthValue);
        var url = query.Count == 0 ? s.Url
            : s.Url + (s.Url.Contains('?') ? "&" : "?") + string.Join("&", query.Select(kv => Uri.EscapeDataString(kv.Key) + "=" + Uri.EscapeDataString(kv.Value)));
        var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(EosPlanMapper.BuildBody(s.Sql ?? EosPlanMapper.DefaultSql, vendCd, planDate, s.DateParam),
                System.Text.Encoding.UTF8, "application/json"),
        };
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.Authorization = header;
        if (extra is { } h) req.Headers.TryAddWithoutValidation(h.Key, h.Value);
        return req;
    }

    internal static HttpRequestMessage BuildRequest(DemandPlanSource s, DateOnly planDate)
    {
        var query = new List<KeyValuePair<string, string>>
        {
            new("CORCD", s.CorCd), new("BIZCD", s.BizCd), new("PURC_ORG", s.PurcOrg), new("VENDCD", s.VendCd),
            new(PlanDateParam, planDate.ToString("yyyy-MM-dd")),
        };
        var (header, extra) = SrmAuth.Apply(query, s.AuthScheme, s.AuthValue);
        var qs  = string.Join("&", query.Select(kv => Uri.EscapeDataString(kv.Key) + "=" + Uri.EscapeDataString(kv.Value)));
        var req = new HttpRequestMessage(HttpMethod.Get, s.Url + (s.Url.Contains('?') ? "&" : "?") + qs);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.Authorization = header;
        if (extra is { } h) req.Headers.TryAddWithoutValidation(h.Key, h.Value);
        return req;
    }

    private static string Head(string s) => s.Length > 300 ? s[..300] : s;
}
