using Microsoft.Extensions.Options;

namespace AMES.Gateway;

/// <summary>중계 기록 — 콘솔 로그 + 날짜별 파일. 기록 실패가 중계를 막지 않는다. 키·본문은 남기지 않는다.</summary>
public sealed class RelayLog(IOptions<GatewayOptions> options, IHostEnvironment env, ILogger<RelayLog> logger)
{
    private readonly object _gate = new();

    public void Write(string line)
    {
        line = line.ReplaceLineEndings(" ");   // 요청에서 온 값으로 줄을 위조하지 못하게
        logger.LogInformation("{Line}", line);

        var dir = options.Value.LogDir;
        if (string.IsNullOrWhiteSpace(dir)) return;
        try
        {
            dir = Path.Combine(env.ContentRootPath, dir);
            var now = DateTime.Now;
            lock (_gate)
            {
                Directory.CreateDirectory(dir);
                File.AppendAllText(Path.Combine(dir, $"gateway-{now:yyyyMMdd}.log"), $"{now:HH:mm:ss.fff} {line}{Environment.NewLine}");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "중계 기록 파일에 쓰지 못했습니다.");
        }
    }
}
