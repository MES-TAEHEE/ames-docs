using AMES.Api.Workers.DemandPlanSync;
using AMES.Data.Services.DemandPlan;
using Microsoft.AspNetCore.WebUtilities;
using Xunit;

namespace AMES.Api.Tests;

/// <summary>MM30011 요청 형식(잠정 계약): GET + 신원 4개 + PLAN_DATE(+인증). 실제 매개변수 이름이 다르면 HttpDemandPlanSource 상수만 바꾼다.</summary>
public class HttpDemandPlanSourceTests
{
    static DemandPlanSource Src(string? scheme = null, string? value = null)
        => new("SEMS", "SEMS", "SESV", "http://srm/Service/WEBSRV_INQUERY_MIP.ashx", scheme, value, "7700", "7710", "310471", "1A7700", 60, null);
    static Dictionary<string, string> Query(HttpRequestMessage req) => QueryHelpers.ParseQuery(req.RequestUri!.Query).ToDictionary(kv => kv.Key, kv => kv.Value.ToString());

    [Fact]
    public void Builds_a_get_with_identity_and_plan_date()
    {
        using var req = HttpDemandPlanSource.BuildRequest(Src(), new DateOnly(2026, 9, 29));
        Assert.Equal(HttpMethod.Get, req.Method);
        Assert.Equal(new Dictionary<string, string> { ["CORCD"] = "7700", ["BIZCD"] = "7710", ["PURC_ORG"] = "1A7700", ["VENDCD"] = "310471", ["PLAN_DATE"] = "2026-09-29" }, Query(req));
        Assert.Null(req.Headers.Authorization);
    }

    [Theory]
    [InlineData("Query:APIKEY", "k1")]
    [InlineData("Bearer", "tok")]
    [InlineData("Basic", "u:p")]
    [InlineData("Header:X-Api-Key", "hk")]
    public void Applies_auth_like_po_source(string scheme, string value)
    {
        using var req = HttpDemandPlanSource.BuildRequest(Src(scheme, value), new DateOnly(2026, 9, 29));
        switch (scheme)
        {
            case "Query:APIKEY":    Assert.Equal("k1", Query(req)["APIKEY"]); break;
            case "Bearer":          Assert.Equal("tok", req.Headers.Authorization!.Parameter); break;
            case "Basic":           Assert.Equal(Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("u:p")), req.Headers.Authorization!.Parameter); break;
            case "Header:X-Api-Key": Assert.Equal("hk", req.Headers.GetValues("X-Api-Key").Single()); break;
        }
    }

    [Fact]
    public void Unknown_auth_scheme_throws()
        => Assert.Throws<InvalidOperationException>(() => HttpDemandPlanSource.BuildRequest(Src("Digest", "x"), new DateOnly(2026, 9, 29)));

    // 12-01 — Georgia EOS 계획 조회(TYPE=EOS): POST JSON, 협력사 코드 하나 + 계획 기준일
    static DemandPlanSource Eos(string vend = "309224,312598")
        => new("GEO", "Georgia", "SEGA", "http://geo/api/data/Query", null, null, "", "", vend, "", 60, null,
               AMES.Data.Services.PoSync.PoSyncConfig.TypeEos, EosPlanMapper.DefaultSql);

    [Fact]
    public async Task Eos_plan_request_posts_vendor_and_plan_date()
    {
        using var req = HttpDemandPlanSource.BuildEosRequest(Eos(), "312598", new DateOnly(2026, 12, 1));
        Assert.Equal(HttpMethod.Post, req.Method);
        Assert.Equal("http://geo/api/data/Query", req.RequestUri!.ToString());
        Assert.Null(req.Headers.Authorization);
        using var doc = System.Text.Json.JsonDocument.Parse(await req.Content!.ReadAsStringAsync());
        Assert.Equal("SIS.EOS_GET_PLAN", doc.RootElement.GetProperty("SQL").GetString());
        var p = doc.RootElement.GetProperty("Parameters");
        Assert.Equal(["IN_VENDCD", "IN_PLAN_DATE", "OUT_CURSOR"], p.EnumerateObject().Select(x => x.Name));
        Assert.Equal("312598", p.GetProperty("IN_VENDCD").GetProperty("Value").GetString());
        Assert.Equal("2026-12-01", p.GetProperty("IN_PLAN_DATE").GetProperty("Value").GetString());
        Assert.Equal(121, p.GetProperty("OUT_CURSOR").GetProperty("DbType").GetInt32());
    }

    sealed class PlanRemote : HttpMessageHandler
    {
        public readonly List<string> Vendors = new();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            using var doc = System.Text.Json.JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var v = doc.RootElement.GetProperty("Parameters").GetProperty("IN_VENDCD").GetProperty("Value").GetString()!;
            Vendors.Add(v);
            var body = v == "312598"
                ? """{"OUT_CURSOR":[{"PLAN_DATE":"2026-12-01","PLAN_SEQ":5,"VENDOR_CODE":"312598","PART_NO":"M0211-P1010WK","REQ_TYPE":"1","UNIT":"EA","BASE_QTY":36237.0,"WEEK_NO":0.0,"WEEK_START_DATE":"2026-11-30","PLAN_QTY":2333.0}]}"""
                : """{"OUT_CURSOR":[]}""";
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
        }
    }

    sealed class PlanFactory(HttpMessageHandler h) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(h, disposeHandler: false);
    }

    [Fact]
    public async Task Eos_plan_fetch_calls_each_vendor_code_and_maps_weeks()
    {
        var remote = new PlanRemote();
        var source = new HttpDemandPlanSource(new PlanFactory(remote), new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());

        var resp = await source.FetchAsync(Eos(), new DateOnly(2026, 12, 1), CancellationToken.None);
        var map  = SrmMipMapper.Map(resp);

        Assert.Equal(["309224", "312598"], remote.Vendors);
        var c = Assert.Single(map.Cells);
        Assert.Equal(("M0211-P1010WK", new DateOnly(2026, 11, 30), 2333m), (c.ItemNo, c.PlanDate, c.ScheduledQty));
        Assert.Equal((new DateOnly(2026, 11, 30), new DateOnly(2026, 12, 6)), (map.From, map.To));
    }
}
