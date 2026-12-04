using AMES.Data.Repositories;
using AMES.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace AMES.Data.Tests;

/// <summary>
/// MD-039 조회(12-03) — AMES_DEV 에 INJ 1 라인 시나리오 샘플(tools/seed_line_uph_demo.py, CreatedBy SEED-UPH)이 있을 때만 돈다(읽기 전용).
/// 시나리오의 인원 변동(11/4·11/6·11/11)·안정화·몰드 교체 단축이 계산 결과에 그대로 나오는지 본다.
/// </summary>
public class LineUphLoadDbTests(ITestOutputHelper output)
{
    [Fact]
    public void Inj01_scenario_shows_crew_changes_stabilization_and_faster_mold_changes()
    {
        if (AmesDevDb.TryFactory() is not { } f) return;
        if (Convert.ToInt32(AmesDevDb.Scalar(f, "SELECT COUNT(*) FROM dbo.PR_ProductionResult WHERE CreatedBy = 'SEED-UPH'")) == 0) return;

        var repo = new LaborRepository(f);
        Assert.Contains(repo.ListUphLines(), l => l.LineID == "LINE-INJ-01");
        var from = new DateTime(2026, 10, 1, 7, 0, 0);
        var data = repo.LoadUph("LINE-INJ-01", from, DateTime.Now.AddHours(1));
        var r = LineUphCalc.Analyze(from, data.Now, LineUphCalc.Grain.Week, data.Prod, data.Presences, data.Stops, data.Points,
                                    data.Shifts, data.Cutoff);

        foreach (var b in r.Buckets)
            output.WriteLine($"{b.Key}  good {b.Good}  work {b.UphWork:0.0}  run {b.UphRun:0.0}  heads {b.AvgHeads:0.0}  stable {b.StableDays}/{b.Days}");
        foreach (var c in r.Changes)
            output.WriteLine($"change {c.Date} {c.HeadsBefore}->{c.HeadsAfter} in[{string.Join(",", c.In)}] out[{string.Join(",", c.Out)}] stable {c.StableFrom} ({c.WorkDaysToStable}d) {c.UphBefore:0.0}/{c.UphRamp:0.0}/{c.UphAfter:0.0}");
        output.WriteLine($"ref {r.Summary.Reference:0.0} total run {r.Summary.Total.UphRun:0.0} stable run {r.Summary.Stable?.UphRun:0.0} mold {r.Summary.MoldFirstMin}->{r.Summary.MoldLastMin}");

        Assert.Equal(new[] { new DateOnly(2026, 11, 4), new DateOnly(2026, 11, 6), new DateOnly(2026, 11, 11) }, r.Changes.Select(c => c.Date));
        Assert.Equal(new[] { 1, 3 }, new[] { r.Changes[1].HeadsAfter, r.Changes[2].HeadsAfter });
        Assert.NotNull(r.Changes[2].StableFrom);
        Assert.True(r.Changes[2].WorkDaysToStable >= 5);   // 다시 채운 뒤 1주 이상 나쁨
        Assert.True(r.Summary.Stable!.UphRun > r.Summary.Total.UphRun);
        Assert.True(r.Summary.MoldFirstMin > r.Summary.MoldLastMin);
        Assert.Equal(120m, data.StdUph);
        Assert.Contains(r.Events, e => e.Kind == LineUphCalc.KindFail && e.Minutes > 0);
        Assert.Contains(r.Events, e => e.Kind == LineUphCalc.KindDefect);
    }

}
