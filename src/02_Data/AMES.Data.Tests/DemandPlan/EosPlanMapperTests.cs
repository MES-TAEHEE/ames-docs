using AMES.Data.Services;
using AMES.Data.Services.DemandPlan;
using Xunit;

namespace AMES.Data.Tests.DemandPlan;

/// <summary>Georgia EOS 계획 조회(SIS.EOS_GET_PLAN, 12-01 — 소스 TYPE=EOS) — 주 단위 응답 → 일별 구매계획 칸, 설정 해석.</summary>
public class EosPlanMapperTests
{
    static string Row(string part, int week, string start, decimal qty, string vend = "312598", int seq = 5)
        => $$"""{"PLAN_DATE":"2026-12-01","PLAN_SEQ":{{seq}},"VENDOR_CODE":"{{vend}}","PART_NO":"{{part}}","REQ_TYPE":"1","UNIT":"EA","BASE_QTY":36237.0,"WEEK_NO":{{week}}.0,"WEEK_START_DATE":"{{start}}","PLAN_QTY":{{qty}}.0}""";

    static SrmMipMapResult Map(string json, string vend = "309224,312598")
        => SrmMipMapper.Map(EosPlanMapper.ToMip(EosPlanMapper.ParseRows(json), vend, new DateOnly(2026, 12, 1)));

    // 12-01 실제 응답 모양 — OUT_CURSOR, 품번마다 주 한 행
    [Fact]
    public void Weekly_rows_land_on_the_week_start_and_the_window_runs_to_the_last_sunday()
    {
        var m = Map($$"""{"OUT_CURSOR":[{{Row("M0211-P1010WK", 0, "2026-11-30", 2333)}},{{Row("M0211-P1010WK", 1, "2026-12-07", 2647)}},{{Row("M0221-P1010WK", 0, "2026-11-30", 2333)}},{{Row("M0221-P1010WK", 20, "2027-04-19", 1598)}}]}""");

        Assert.Equal(4, m.Cells.Count);
        Assert.Contains(m.Cells, c => c.ItemNo == "M0211-P1010WK" && c.PlanDate == new DateOnly(2026, 12, 7) && c.ScheduledQty == 2647 && c.Unit == "EA");
        Assert.Contains(m.Cells, c => c.ItemNo == "M0221-P1010WK" && c.PlanDate == new DateOnly(2027, 4, 19) && c.ScheduledQty == 1598);
        Assert.Equal(new DateOnly(2026, 11, 30), m.From);
        Assert.Equal(new DateOnly(2027, 4, 25), m.To);           // 마지막 주 월요일 + 6
        Assert.All(m.Cells, c => Assert.Equal(0, c.PoQty));
    }

    [Fact]
    public void Other_vendors_are_dropped_and_zero_weeks_make_no_cells()
    {
        var m = Map($$"""{"OUT_CURSOR":[{{Row("A", 0, "2026-11-30", 10, vend: "999999")}},{{Row("B", 0, "2026-11-30", 0)}},{{Row("B", 1, "2026-12-07", 5, vend: "309224")}}]}""");
        var c = Assert.Single(m.Cells);
        Assert.Equal(("B", new DateOnly(2026, 12, 7), 5m), (c.ItemNo, c.PlanDate, c.ScheduledQty));
    }

    [Fact]
    public void Only_the_latest_plan_sequence_is_used_per_vendor_and_part()
    {
        var m = Map($$"""{"OUT_CURSOR":[{{Row("A", 0, "2026-11-30", 100, seq: 4)}},{{Row("A", 0, "2026-11-30", 120, seq: 5)}}]}""");
        Assert.Equal(120m, Assert.Single(m.Cells).ScheduledQty);
    }

    [Fact]
    public void Same_part_under_two_vendor_codes_is_added()
    {
        var m = Map($$"""{"OUT_CURSOR":[{{Row("A", 0, "2026-11-30", 100, vend: "309224")}},{{Row("A", 0, "2026-11-30", 20)}}]}""");
        Assert.Equal(120m, Assert.Single(m.Cells).ScheduledQty);
    }

    [Fact]
    public void Empty_response_maps_to_no_cells_without_error()
    {
        var m = Map("""{"OUT_CURSOR":[]}""");
        Assert.Empty(m.Cells);
        Assert.Equal(0, m.Rows);
    }

    static WorkerCodeRow Src(string k, string cust, string desc) => new(DemandPlanConfig.GroupSource, k, "Name " + k, cust, desc, true);
    static WorkerCodeRow Url(string k, string url) => new(DemandPlanConfig.GroupUrl, k, null, null, url, true);

    [Fact]
    public void Eos_source_needs_only_vendor_code_and_defaults_the_query_name()
    {
        var r = DemandPlanConfig.Resolve([Src("GEO", "SEGA", "TYPE=EOS;VENDCD=309224,312598"), Url("GEO", "http://geo/api/data/Query"),
                                          Src("SRM", "SESV", "VENDCD=1"), Url("SRM", "http://srm")]);
        var s = Assert.Single(r.Sources);
        Assert.True(s.IsEos);
        Assert.Equal("309224,312598", s.VendCd);
        Assert.Equal(EosPlanMapper.DefaultSql, s.Sql);
        Assert.Contains("CORCD", r.Errors.Single(e => e.Key == "SRM").Message);   // SRM 은 여전히 4개 필수
        Assert.Equal(EosPlanMapper.DefaultDateParam, s.DateParam);
    }

    // 12-02 — Savannah 는 SIS.EOS_GET_WEEKLY_PLAN + 기준일 IN_STD_DATE. 설명란 SQL=·DATE_PARAM= 으로 바꾼다
    [Fact]
    public void Savannah_weekly_plan_uses_its_query_name_and_std_date_param()
    {
        var r = DemandPlanConfig.Resolve([Src("SEMS", "SESV", "TYPE=EOS;VENDCD=312598;SQL=SIS.EOS_GET_WEEKLY_PLAN;DATE_PARAM=IN_STD_DATE"),
                                          Url("SEMS", "https://sav/eos/api/data/Query")]);
        var s = Assert.Single(r.Sources);
        Assert.Equal(("SIS.EOS_GET_WEEKLY_PLAN", "IN_STD_DATE"), (s.Sql, s.DateParam));

        using var doc = System.Text.Json.JsonDocument.Parse(EosPlanMapper.BuildBody(s.Sql!, "312598", new DateOnly(2026, 11, 24), s.DateParam));
        Assert.Equal("SIS.EOS_GET_WEEKLY_PLAN", doc.RootElement.GetProperty("SQL").GetString());
        var p = doc.RootElement.GetProperty("Parameters");
        Assert.Equal(["IN_STD_DATE", "IN_VENDCD", "OUT_CURSOR"], p.EnumerateObject().Select(x => x.Name));   // Savannah 규격 순서
        Assert.Equal("312598", p.GetProperty("IN_VENDCD").GetProperty("Value").GetString());
        Assert.Equal(121, p.GetProperty("OUT_CURSOR").GetProperty("DbType").GetInt32());
        Assert.Equal(512, p.GetProperty("OUT_CURSOR").GetProperty("Size").GetInt32());
        Assert.Equal("2026-11-24", p.GetProperty("IN_STD_DATE").GetProperty("Value").GetString());
        Assert.Equal("IN_STD_DATE", p.GetProperty("IN_STD_DATE").GetProperty("Name").GetString());
    }

    [Fact]
    public void Savannah_value_envelope_with_no_rows_maps_to_nothing()
    {
        var m = Map("""{"value":[],"count":0}""");
        Assert.Empty(m.Cells);
    }
}
