using AMES.Data.Connection;
using AMES.Data.Services.SapIf;

namespace AMES.Web.Services;

/// <summary>
/// SYS-006 「SAP 수신」 — AMES.Api 의 SAP 수신 Worker(EOS_IF → AMES)를 즉시 실행시킨다(POST /api/pp/sap-in/run?source=).
/// source 는 IF-M01~M06·IF-T04·IF-T08. HTTP·서비스 키·상태 코드 분기는 <see cref="WorkerRunClient"/> 공용.
/// </summary>
public sealed class SapInClient(IHttpClientFactory http, IConfiguration cfg, AmesConnectionFactory factory)
{
    static readonly TimeSpan Timeout = TimeSpan.FromMinutes(2);

    public Task<WorkerRunOutcome<SapInRunResult>> RunAsync(string ifId, CancellationToken ct = default)
        => WorkerRunClient.RunAsync<SapInRunResult>(http, cfg, factory, "/api/pp/sap-in/run", ifId, Timeout, ct);
}
