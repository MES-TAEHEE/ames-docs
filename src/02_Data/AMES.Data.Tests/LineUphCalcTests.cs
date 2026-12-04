using AMES.Data.Services;
using Xunit;
using static AMES.Data.Services.LineUphCalc;

namespace AMES.Data.Tests;

/// <summary>MD-039 라인 생산성(UPH) 분석 규칙(12-03) — <see cref="LineUphCalc"/>.</summary>
public class LineUphCalcTests
{
    static readonly ShiftWin[] Wins = { new("A", "0730-1630"), new("B", "1630-0130"), new("C", "0200-0700") };
    static readonly TimeSpan Cutoff = TimeSpan.FromHours(7);
    static DateTime T(int m, int d, int h, int mi = 0) => new(2026, m, d, h, mi, 0);

    static Presence P(int w, string name, int m, int d, int h1, int m1, int h2, int m2)
        => new(w, name, "INJ-01", "1,800T", "ST-INJ-01", new DateOnly(2026, m, d), "A", T(m, d, h1, m1), T(m, d, h2, m2), false);

    [Fact]
    public void Uph_counts_worked_and_running_time_separately()
    {
        // 8:00~10:00 두 명, 9:00~9:30 고장 → 근무 120분, 가동 90분, 양품 120
        var prod = new[] { new ProdHour(T(10, 1, 8), 60, 2), new ProdHour(T(10, 1, 9), 60, 0) };
        var pres = new[] { P(1, "Kim", 10, 1, 8, 0, 10, 0), P(2, "Lee", 10, 1, 8, 0, 10, 0) };
        var stops = new[] { new Stop(KindFail, T(10, 1, 9), T(10, 1, 9, 30), "hydraulic") };

        var r = Analyze(T(10, 1, 0), T(10, 2, 0), Grain.Hour, prod, pres, stops, Array.Empty<PointEvent>(), Wins, Cutoff);

        var t = r.Summary.Total;
        Assert.Equal(120, t.WorkedMin);
        Assert.Equal(30, t.StopMin);
        Assert.Equal(60.0, t.UphWork!.Value, 3);
        Assert.Equal(80.0, t.UphRun!.Value, 3);
        Assert.Equal(2.0, t.AvgHeads!.Value, 3);
        Assert.Equal(30.0, t.UphPerHead!.Value, 3);
        Assert.Equal(2, r.Buckets.Count);
        Assert.Equal("A", r.Buckets[0].Shift);
        Assert.Equal(120.0, r.Summary.Fastest!.UphRun!.Value, 3);   // 8시 칸 60/60분, 9시 칸 60/30분 → 가장 빠른 칸은 9시(가동 기준)
        Assert.Equal(T(10, 1, 9), r.Summary.Fastest.Start);
        Assert.Equal(T(10, 1, 8), r.Summary.Slowest!.Start);
    }

    [Fact]
    public void A_stop_while_nobody_is_on_the_line_does_not_count()
    {
        var prod = new[] { new ProdHour(T(10, 1, 8), 30, 0) };
        var pres = new[] { P(1, "Kim", 10, 1, 8, 0, 8, 30) };
        var stops = new[] { new Stop(KindDown, T(10, 1, 8, 30), T(10, 1, 9, 0), "material") };

        var r = Analyze(T(10, 1, 0), T(10, 2, 0), Grain.Day, prod, pres, stops, Array.Empty<PointEvent>(), Wins, Cutoff);

        Assert.Equal(30, r.Summary.Total.WorkedMin);
        Assert.Equal(0, r.Summary.Total.StopMin);
    }

    [Fact]
    public void Output_without_attendance_counts_a_full_hour_with_unknown_headcount()
    {
        var r = Analyze(T(10, 1, 0), T(10, 2, 0), Grain.Hour, new[] { new ProdHour(T(10, 1, 10), 45, 0) },
                        Array.Empty<Presence>(), Array.Empty<Stop>(), Array.Empty<PointEvent>(), Wins, Cutoff);

        var b = Assert.Single(r.Buckets);
        Assert.Equal(60, b.WorkedMin);
        Assert.Null(b.AvgHeads);
        Assert.Equal(45.0, b.UphWork!.Value, 3);
        Assert.Equal("A", b.Shift);   // 투입이 없으면 교대 창으로
    }

    [Fact]
    public void Night_shift_hours_belong_to_the_previous_work_date()
    {
        var pres = new[] { new Presence(1, "Kim", "INJ-01", "1,800T", "ST-INJ-01", new DateOnly(2026, 10, 1), "B", T(10, 1, 23), T(10, 2, 1), false) };
        var prod = new[] { new ProdHour(T(10, 2, 0), 50, 0) };

        var r = Analyze(T(10, 1, 0), T(10, 3, 0), Grain.Day, prod, pres, Array.Empty<Stop>(), Array.Empty<PointEvent>(), Wins, Cutoff);

        var d = Assert.Single(r.Buckets);
        Assert.Equal(new DateOnly(2026, 10, 1), d.WorkDate);
        Assert.Equal(120, d.WorkedMin);
    }

    /// <summary>한 사람 교체 → 처음 이틀 느리고 사흘째부터 기준 90% 이상 3일 → 사흘째가 안정 시작.</summary>
    [Fact]
    public void Stabilization_starts_at_the_first_streak_after_a_crew_change()
    {
        var prod = new List<ProdHour>(); var pres = new List<Presence>();
        // 10/1~10/5 Kim+Lee 100/h, 10/6~ Kim+Park: 50, 70, 100, 100, 100
        var uph = new[] { 100, 100, 100, 100, 100, 50, 70, 100, 100, 100 };
        for (var i = 0; i < uph.Length; i++)
        {
            var d = 1 + i;
            prod.Add(new ProdHour(T(10, d, 8), uph[i], 0));
            pres.Add(P(1, "Kim", 10, d, 8, 0, 9, 0));
            pres.Add(i < 5 ? P(2, "Lee", 10, d, 8, 0, 9, 0) : P(3, "Park", 10, d, 8, 0, 9, 0));
        }

        var r = Analyze(T(10, 1, 0), T(10, 12, 0), Grain.Day, prod, pres, Array.Empty<Stop>(), Array.Empty<PointEvent>(), Wins, Cutoff);

        var c = Assert.Single(r.Changes);
        Assert.Equal(new DateOnly(2026, 10, 6), c.Date);
        Assert.Equal(new[] { "Park" }, c.In);
        Assert.Equal(new[] { "Lee" }, c.Out);
        Assert.Equal(new DateOnly(2026, 10, 8), c.StableFrom);
        Assert.Equal(2, c.WorkDaysToStable);
        Assert.Equal(100.0, c.UphBefore!.Value, 3);
        Assert.Equal(60.0, c.UphRamp!.Value, 3);
        Assert.Equal(100.0, c.UphAfter!.Value, 3);
        Assert.False(r.StableDays.Contains(new DateOnly(2026, 10, 6)));
        Assert.True(r.StableDays.Contains(new DateOnly(2026, 10, 8)));
        Assert.Equal(100.0, r.Summary.Stable!.UphRun!.Value, 3);

        Assert.Contains(r.Events, e => e.Kind == KindIn && e.Text.StartsWith("Park"));
        Assert.Contains(r.Events, e => e.Kind == KindOut && e.Text.StartsWith("Lee"));
    }

    [Fact]
    public void Coarse_grains_roll_up_and_mold_change_trend_is_reported()
    {
        var prod = new[] { new ProdHour(T(10, 30, 8), 10, 0), new ProdHour(T(11, 2, 8), 20, 0) };
        var pres = new[] { P(1, "Kim", 10, 30, 8, 0, 9, 0), P(1, "Kim", 11, 2, 8, 0, 9, 0) };
        var stops = new[] { new Stop(KindMold, T(10, 30, 12), T(10, 30, 14), "M1"), new Stop(KindMold, T(11, 2, 12), T(11, 2, 12, 45), "M2") };

        var month = Analyze(T(10, 1, 0), T(12, 1, 0), Grain.Month, prod, pres, stops, Array.Empty<PointEvent>(), Wins, Cutoff);
        Assert.Equal(new[] { "2026-10", "2026-11" }, month.Buckets.Select(b => b.Key));
        Assert.Equal(2, month.Summary.MoldCount);
        Assert.Equal(120, month.Summary.MoldFirstMin);
        Assert.Equal(45, month.Summary.MoldLastMin);

        var week = Analyze(T(10, 1, 0), T(12, 1, 0), Grain.Week, prod, pres, stops, Array.Empty<PointEvent>(), Wins, Cutoff);
        Assert.Equal(new[] { 10, 20 }, week.Buckets.Select(b => b.Good));   // 10/30(금)·11/2(월)은 다른 주(월요일 시작)
        Assert.StartsWith("2026-10-26", week.Buckets[0].Key);

        var year = Analyze(T(10, 1, 0), T(12, 1, 0), Grain.Year, prod, pres, stops, Array.Empty<PointEvent>(), Wins, Cutoff);
        Assert.Equal(30, Assert.Single(year.Buckets).Good);
    }

    [Fact]
    public void Roster_lists_who_is_on_the_line_at_a_moment()
    {
        var pres = new[]
        {
            P(1, "Kim", 10, 1, 8, 0, 12, 0),
            new Presence(2, "Lee", "INJ-01", "1,800T", "ST-INJ-01", new DateOnly(2026, 10, 1), "A", T(10, 1, 9), T(10, 1, 10), true),
        };
        var at = RosterAt(pres, T(10, 1, 11));
        Assert.Equal(new[] { "Kim", "Lee" }, at.Select(x => x.WorkerName));   // 열린 행은 끝 시각과 무관하게 지금 투입 중
        Assert.Null(at[1].Out);
    }
}
