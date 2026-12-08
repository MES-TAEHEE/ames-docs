using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace AMES.Gateway;

/// <summary>
/// 고객사 EOS 조회(고객 계획·납품 요청) 중계. MES·SAP 는 고객사에 보내던 것과 똑같은 본문을
/// <c>POST /eos/{site}</c> 로 보내고, 고객사 응답(상태 코드·본문)을 그대로 받는다.
/// </summary>
public static class GatewayApp
{
    private const string Upstream = "eos";

    private sealed record Cached(byte[] Body, string ContentType, int Status, DateTimeOffset FetchedAt);

    public static WebApplication Build(string[] args, Action<WebApplicationBuilder>? configure = null)
    {
        var builder = WebApplication.CreateBuilder(args);
        configure?.Invoke(builder);

        builder.Services.Configure<GatewayOptions>(builder.Configuration.GetSection("Gateway"));
        builder.Services.AddMemoryCache(o => o.SizeLimit = 64 * 1024 * 1024);
        builder.Services.AddSingleton<RelayLog>();
        builder.Services.AddHttpClient(Upstream)
            // 리다이렉트를 따라가면 허용한 주소 밖으로 나갈 수 있다
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });

        var app = builder.Build();

        var options = app.Services.GetRequiredService<IOptions<GatewayOptions>>().Value;
        foreach (var (name, client) in options.Clients)
            if (client.Key is not { Length: >= RequestRules.MinKeyLength })
                app.Logger.LogWarning("클라이언트 {Client} 의 키가 없거나 {Min}자 미만이라 접속을 받지 않습니다.", name, RequestRules.MinKeyLength);

        app.MapGet("/health", () => Results.Ok(new { status = "ok" }));
        app.MapPost("/eos/{site}", RelayAsync);
        return app;
    }

    private static async Task RelayAsync(
        string site, HttpContext ctx, IOptions<GatewayOptions> opt, IHttpClientFactory http,
        IMemoryCache cache, RelayLog log)
    {
        var o = opt.Value;
        var ct = ctx.RequestAborted;
        var clock = Stopwatch.StartNew();
        var ip = ctx.Connection.RemoteIpAddress;

        var client = RequestRules.FindClient(o.Clients, ctx.Request.Headers[RequestRules.KeyHeader], ip);
        if (client is null)
        {
            log.Write($"DENY ip={ip} 401");
            await Fail(ctx, 401, "인증 실패");
            return;
        }
        if (!o.Sites.TryGetValue(site, out var target))
        {
            await Fail(ctx, 404, "등록되지 않은 사이트");
            return;
        }

        var body = await ReadLimitedAsync(ctx.Request.Body, o.MaxRequestBytes, ct);
        if (body is null)
        {
            await Fail(ctx, 413, "본문이 너무 큽니다");
            return;
        }

        var (sql, error) = RequestRules.CheckBody(body, target.AllowedSql);
        if (error is not null)
        {
            log.Write($"DENY client={client} ip={ip} site={site} 403 {error}");
            await Fail(ctx, 403, error);
            return;
        }

        var key = $"{site.ToLowerInvariant()}:{Convert.ToHexString(SHA256.HashData(body))}";
        var hit = o.CacheSeconds > 0 && cache.TryGetValue(key, out Cached? found) ? found : null;
        var result = hit;
        if (result is null)
        {
            try
            {
                result = await FetchAsync(http, target.Url, body, o.TimeoutSec, ct);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                log.Write($"FAIL client={client} site={site} sql={sql} 504 {clock.ElapsedMilliseconds}ms");
                await Fail(ctx, 504, "고객사 응답 시간 초과");
                return;
            }
            catch (HttpRequestException ex)
            {
                log.Write($"FAIL client={client} site={site} sql={sql} 502 {ex.HttpRequestError} {clock.ElapsedMilliseconds}ms");
                await Fail(ctx, 502, "고객사 서버에 연결하지 못했습니다");
                return;
            }

            // 성공만 보관 — 원격 오류(ORA-20001/20002 등)는 다음 호출에서 다시 묻는다
            if (o.CacheSeconds > 0 && result.Status is >= 200 and < 300)
                cache.Set(key, result, new MemoryCacheEntryOptions
                {
                    AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(o.CacheSeconds),
                    Size = Math.Max(1, result.Body.Length),
                });
        }

        // hash 가 같으면 MES 와 SAP 가 같은 자료를 받은 것
        log.Write($"OK client={client} site={site} sql={sql} {result.Status} bytes={result.Body.Length} " +
                  $"cache={(hit is null ? "MISS" : "HIT")} hash={Convert.ToHexString(SHA256.HashData(result.Body))[..16]} {clock.ElapsedMilliseconds}ms");

        ctx.Response.StatusCode = result.Status;
        ctx.Response.ContentType = result.ContentType;
        ctx.Response.Headers["X-Gateway-Cache"] = hit is null ? "MISS" : "HIT";
        ctx.Response.Headers["X-Gateway-Fetched-At"] = result.FetchedAt.ToString("O");
        await ctx.Response.Body.WriteAsync(result.Body, ct);
    }

    // 고객사로는 본문만 보낸다 — 호출자의 헤더(키 포함)는 넘기지 않는다
    private static async Task<Cached> FetchAsync(IHttpClientFactory http, string url, byte[] body, int timeoutSec, CancellationToken ct)
    {
        var client = http.CreateClient(Upstream);
        client.Timeout = TimeSpan.FromSeconds(timeoutSec);

        using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = new ByteArrayContent(body) };
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var resp = await client.SendAsync(req, ct);
        return new Cached(
            await resp.Content.ReadAsByteArrayAsync(ct),
            resp.Content.Headers.ContentType?.ToString() ?? "application/json",
            (int)resp.StatusCode,
            DateTimeOffset.Now);
    }

    private static async Task<byte[]?> ReadLimitedAsync(Stream stream, int max, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(buffer, ct)) > 0)
        {
            if (ms.Length + read > max) return null;
            ms.Write(buffer, 0, read);
        }
        return ms.ToArray();
    }

    private static Task Fail(HttpContext ctx, int status, string message)
    {
        ctx.Response.StatusCode = status;
        return ctx.Response.WriteAsJsonAsync(new { error = message, source = "AMES.Gateway" });
    }
}
