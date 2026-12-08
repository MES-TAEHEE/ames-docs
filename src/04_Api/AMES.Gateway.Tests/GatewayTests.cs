using System.Net;
using System.Text;
using AMES.Gateway;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Xunit;

public class GatewayTests
{
    const string MesKey = "mes-test-key-0123456789";
    const string SapKey = "sap-test-key-0123456789";
    const string Sql = "SIS.EOS_GET_PO";

    static string Body(string sql = Sql, string pure = "false") =>
        $$"""{"SQL":"{{sql}}","Parameters":{},"IsPureSQL":{{pure}},"IsEncryptedSQL":false}""";

    [Theory]
    [InlineData("""{"SQL":"SIS.OTHER","Parameters":{},"IsPureSQL":false,"IsEncryptedSQL":false}""")]
    [InlineData("""{"SQL":"SIS.EOS_GET_PO","Parameters":{},"IsPureSQL":true,"IsEncryptedSQL":false}""")]
    [InlineData("""{"SQL":"SIS.EOS_GET_PO","Parameters":{},"IsEncryptedSQL":false}""")]
    [InlineData("""{"SQL":"SIS.EOS_GET_PO","SQL":"SELECT 1","IsPureSQL":false,"IsEncryptedSQL":false}""")]
    [InlineData("""{"SQL":"SIS.EOS_GET_PO","sql":"SELECT 1","IsPureSQL":false,"IsEncryptedSQL":false}""")]
    [InlineData("""[1]""")]
    [InlineData("not json")]
    public void Rejects_unsafe_body(string body)
        => Assert.NotNull(RequestRules.CheckBody(Encoding.UTF8.GetBytes(body), [Sql]).Error);

    [Fact]
    public void Short_key_and_wrong_ip_are_closed()
    {
        var clients = new Dictionary<string, GatewayClient>
        {
            ["A"] = new() { Key = "short" },
            ["B"] = new() { Key = MesKey, AllowedIps = ["10.0.0.5"] },
        };
        Assert.Null(RequestRules.FindClient(clients, "short", IPAddress.Loopback));
        Assert.Null(RequestRules.FindClient(clients, MesKey, IPAddress.Loopback));
        Assert.Equal("B", RequestRules.FindClient(clients, MesKey, IPAddress.Parse("::ffff:10.0.0.5")));
    }

    [Fact]
    public async Task Cache_on_gives_mes_and_sap_the_same_response()
    {
        var calls = 0;
        string? leakedKey = null;
        await using var upstream = await Upstream(async ctx =>
        {
            calls++;
            leakedKey = ctx.Request.Headers["X-Gateway-Key"];
            await ctx.Response.WriteAsJsonAsync(new { value = new[] { calls } });
        });
        await using var gateway = await Gateway(upstream.Urls.Single(), cacheSeconds: 300);
        using var http = new HttpClient { BaseAddress = new Uri(gateway.Urls.Single()) };

        var mes = await Post(http, MesKey, Body());
        var sap = await Post(http, SapKey, Body());

        Assert.Equal(HttpStatusCode.OK, mes.StatusCode);
        Assert.Equal(await mes.Content.ReadAsStringAsync(), await sap.Content.ReadAsStringAsync());
        Assert.Equal("HIT", sap.Headers.GetValues("X-Gateway-Cache").Single());
        Assert.Equal(1, calls);
        Assert.True(string.IsNullOrEmpty(leakedKey));
    }

    [Fact]
    public async Task Every_call_goes_to_upstream_by_default()
    {
        var calls = 0;
        await using var upstream = await Upstream(async ctx => await ctx.Response.WriteAsJsonAsync(new { n = ++calls }));
        await using var gateway = await Gateway(upstream.Urls.Single());
        using var http = new HttpClient { BaseAddress = new Uri(gateway.Urls.Single()) };

        await Post(http, MesKey, Body());
        var second = await Post(http, SapKey, Body());

        Assert.Equal("MISS", second.Headers.GetValues("X-Gateway-Cache").Single());
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task Upstream_error_passes_through_and_is_not_cached()
    {
        var calls = 0;
        await using var upstream = await Upstream(async ctx =>
        {
            calls++;
            ctx.Response.StatusCode = 500;
            await ctx.Response.WriteAsync("ORA-20002: too many rows");
        });
        await using var gateway = await Gateway(upstream.Urls.Single());
        using var http = new HttpClient { BaseAddress = new Uri(gateway.Urls.Single()) };

        var first = await Post(http, MesKey, Body());
        await Post(http, MesKey, Body());

        Assert.Equal(HttpStatusCode.InternalServerError, first.StatusCode);
        Assert.Contains("ORA-20002", await first.Content.ReadAsStringAsync());
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task Denied_requests_never_reach_upstream()
    {
        var calls = 0;
        await using var upstream = await Upstream(ctx => { calls++; return Task.CompletedTask; });
        await using var gateway = await Gateway(upstream.Urls.Single());
        using var http = new HttpClient { BaseAddress = new Uri(gateway.Urls.Single()) };

        Assert.Equal(HttpStatusCode.Unauthorized, (await Post(http, "wrong-key-0123456789", Body())).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Post(http, MesKey, Body("SIS.OTHER"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Post(http, MesKey, Body(), "/eos/none")).StatusCode);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await Post(http, MesKey, new string(' ', 70_000))).StatusCode);
        Assert.Equal(0, calls);
    }

    static Task<HttpResponseMessage> Post(HttpClient http, string key, string body, string path = "/eos/sav")
    {
        var req = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        req.Headers.Add("X-Gateway-Key", key);
        return http.SendAsync(req);
    }

    static async Task<WebApplication> Upstream(RequestDelegate handler)
    {
        var b = WebApplication.CreateBuilder();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        b.Logging.ClearProviders();
        var app = b.Build();
        app.Run(handler);
        await app.StartAsync();
        return app;
    }

    static async Task<WebApplication> Gateway(string upstreamUrl, int? cacheSeconds = null)
    {
        var app = GatewayApp.Build([], b =>
        {
            b.WebHost.UseUrls("http://127.0.0.1:0");
            b.Logging.ClearProviders();
            b.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Gateway:LogDir"] = "",
                ["Gateway:CacheSeconds"] = cacheSeconds?.ToString(),
                ["Gateway:Sites:sav:Url"] = upstreamUrl,
                ["Gateway:Sites:sav:AllowedSql:0"] = Sql,
                ["Gateway:Clients:MES:Key"] = MesKey,
                ["Gateway:Clients:SAP:Key"] = SapKey,
            });
        });
        await app.StartAsync();
        return app;
    }
}
