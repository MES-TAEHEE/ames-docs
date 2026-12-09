using Velopack;

namespace AMES.Updater;

/// <summary>업데이트 설정(appsettings 의 Update 절).</summary>
public sealed record AppUpdateSettings(string? Source, int CheckIntervalMinutes = 30, int? ApplyHour = null, string? Channel = null);

/// <summary>
/// 자동 업데이트 — 서버(HTTP 주소 또는 공유 폴더)의 새 버전을 백그라운드에서 받아 두고, 적용 시점은 앱이 정한다.
/// 생산을 막지 않는다: 확인·다운로드 실패는 로그만 남기고 다음 주기에 다시 시도하며, 적용은 호출한 쪽이 한가할 때만 한다.
/// 설치형(Velopack)이 아니거나 Source 가 비어 있으면 아무것도 하지 않는다.
/// </summary>
public sealed class AppUpdater : IDisposable
{
    private readonly AppUpdateSettings _cfg;
    private readonly Action<string> _log;
    private readonly UpdateManager? _mgr;
    private Timer? _timer;
    private int _busy;
    private VelopackAsset? _pending;

    public AppUpdater(AppUpdateSettings cfg, Action<string>? log = null)
    {
        _cfg = cfg; _log = log ?? (_ => { });
        if (string.IsNullOrWhiteSpace(cfg.Source)) return;
        try
        {
            var opt = string.IsNullOrWhiteSpace(cfg.Channel) ? null : new UpdateOptions { ExplicitChannel = cfg.Channel };
            var m = new UpdateManager(cfg.Source.Trim(), opt);
            if (m.IsInstalled) { _mgr = m; _pending = m.UpdatePendingRestart; }   // 이미 받아 둔 것(재시작 대기)도 인식
        }
        catch (Exception ex) { _log($"update init failed: {ex.Message}"); }
    }

    /// <summary>설치형이고 서버 위치가 설정돼 있어 실제로 동작하는지.</summary>
    public bool Enabled => _mgr is not null;

    public string CurrentVersion => _mgr?.CurrentVersion?.ToString() ?? "dev";

    /// <summary>받아 두고 재시작을 기다리는 새 버전. 없으면 null.</summary>
    public string? PendingVersion => _pending?.Version.ToString();
    public bool HasPending => _mgr is not null && _pending is not null;

    /// <summary>상태(대기 버전)가 바뀔 때 — 스레드 풀에서 발생.</summary>
    public event Action? StateChanged;

    /// <summary>주기 확인 시작. 첫 확인은 시작 1분 뒤(시작 부하를 피한다).</summary>
    public void Start()
    {
        if (!Enabled || _timer is not null) return;
        var every = TimeSpan.FromMinutes(Math.Max(5, _cfg.CheckIntervalMinutes));
        _timer = new Timer(_ => _ = CheckAsync(), null, TimeSpan.FromMinutes(1), every);
        _log($"auto-update on — version {CurrentVersion}, source {_cfg.Source}, every {every.TotalMinutes:0} min");
    }

    /// <summary>새 버전이 있으면 받아 둔다(적용은 하지 않는다). 겹쳐 호출돼도 한 번만 돈다.</summary>
    public async Task CheckAsync()
    {
        if (_mgr is null || Interlocked.Exchange(ref _busy, 1) == 1) return;
        try
        {
            var info = await _mgr.CheckForUpdatesAsync().ConfigureAwait(false);
            if (info is null) return;
            await _mgr.DownloadUpdatesAsync(info).ConfigureAwait(false);
            _pending = info.TargetFullRelease;
            _log($"update downloaded: {CurrentVersion} -> {info.TargetFullRelease.Version}");
            StateChanged?.Invoke();
        }
        catch (Exception ex) { _log($"update check failed: {ex.Message}"); }
        finally { Volatile.Write(ref _busy, 0); }
    }

    /// <summary>
    /// 받아 둔 업데이트가 있으면 적용하고 앱을 다시 시작한다(성공하면 돌아오지 않는다). 없으면 false.
    /// 호출 시점은 앱이 정한다 — POP 은 로그인 화면(작업자 없음), InjAgent 는 설정한 시각.
    /// </summary>
    public bool ApplyIfPending()
    {
        if (_mgr is null) return false;
        var asset = _pending;
        if (asset is null) return false;
        _log($"applying update {asset.Version} and restarting");
        _mgr.ApplyUpdatesAndRestart(asset);
        return true;
    }

    /// <summary>설정한 적용 시각(시)이 지금이면 적용 — InjAgent 처럼 로그인 화면이 없는 앱의 타이머가 부른다.</summary>
    public bool ApplyIfDue(DateTime now) => _cfg.ApplyHour is int h && now.Hour == h && ApplyIfPending();

    public void Dispose() => _timer?.Dispose();
}
