using AMES.Data.Connection;
using AMES.Data.Services;
using Microsoft.Data.SqlClient;

namespace AMES.Data.Repositories;

/// <summary>
/// MD-038 배치도 맵(12-02) — 배치도 영역(MD_MapZone, Layer LABOR = 스테이션), 스테이션 목록, 그 날 WO 슬롯(가동 라인 판정), 교대 시간 경계.
/// 규칙은 <see cref="LaborFloorCalc"/>.
/// </summary>
public sealed partial class LaborRepository
{
    public const string MapLayerLabor = "LABOR", MapTargetStation = "STATION";

    public sealed record MapZoneRow(int ZoneID, string Layer, string ImageKey, string TargetType, string TargetKey, string? Label,
                                    decimal X, decimal Y, decimal W, decimal H);
    public sealed record MapZoneInput(string Layer, string ImageKey, string TargetType, string TargetKey, string? Label,
                                      decimal X, decimal Y, decimal W, decimal H);
    /// <summary>스테이션(= POP) — 라인의 공정(MD_WorkCenter.ProcessCode).</summary>
    public sealed record StationRow(string StationCode, string StationName, string? StationNameEn, string LineID, string LineName, string? ProcessCode);

    public List<MapZoneRow> ListMapZones(string layer, string imageKey)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand("""
            SELECT ZoneID, Layer, ImageKey, TargetType, TargetKey, Label, X, Y, W, H
            FROM   dbo.MD_MapZone WHERE Layer = @Layer AND ImageKey = @Img ORDER BY ZoneID
            """, conn);
        ColumnParams.AddFilter(cmd, "@Layer", "MD_MapZone.Layer", layer);
        ColumnParams.AddFilter(cmd, "@Img", "MD_MapZone.ImageKey", imageKey);
        using var r = cmd.ExecuteReader();
        var list = new List<MapZoneRow>();
        while (r.Read())
            list.Add(new MapZoneRow(r.GetInt32(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), Str(r, 5),
                r.GetDecimal(6), r.GetDecimal(7), r.GetDecimal(8), r.GetDecimal(9)));
        return list;
    }

    /// <summary>영역 저장 — 같은 대상(레이어·도면·스테이션)은 하나뿐이라 있으면 좌표를 바꾸고 없으면 넣는다. 반환 = ZoneID.</summary>
    public int SaveMapZone(MapZoneInput z, string actor)
    {
        if (z.X < 0 || z.Y < 0 || z.W < .25m || z.H < .25m || z.X + z.W > 100 || z.Y + z.H > 100)
            throw new ArgumentException("MD.Attend.Map.Err.Rect");
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand("""
            UPDATE dbo.MD_MapZone SET Label = @Label, X = @X, Y = @Y, W = @W, H = @H, ModifiedBy = @Actor, ModifiedTS = SYSDATETIME()
            WHERE  Layer = @Layer AND ImageKey = @Img AND TargetType = @Type AND TargetKey = @Key;
            IF @@ROWCOUNT = 0
                INSERT dbo.MD_MapZone (Layer, ImageKey, TargetType, TargetKey, Label, X, Y, W, H, CreatedBy, CreatedTS)
                VALUES (@Layer, @Img, @Type, @Key, @Label, @X, @Y, @W, @H, @Actor, SYSDATETIME());
            SELECT ZoneID FROM dbo.MD_MapZone WHERE Layer = @Layer AND ImageKey = @Img AND TargetType = @Type AND TargetKey = @Key;
            """, conn);
        ColumnParams.Add(cmd, "@Layer", "MD_MapZone.Layer", z.Layer);
        ColumnParams.Add(cmd, "@Img", "MD_MapZone.ImageKey", z.ImageKey);
        ColumnParams.Add(cmd, "@Type", "MD_MapZone.TargetType", z.TargetType);
        ColumnParams.Add(cmd, "@Key", "MD_MapZone.TargetKey", z.TargetKey);
        ColumnParams.Add(cmd, "@Label", "MD_MapZone.Label", string.IsNullOrWhiteSpace(z.Label) ? null : z.Label.Trim());
        ColumnParams.Add(cmd, "@X", "MD_MapZone.X", z.X);
        ColumnParams.Add(cmd, "@Y", "MD_MapZone.Y", z.Y);
        ColumnParams.Add(cmd, "@W", "MD_MapZone.W", z.W);
        ColumnParams.Add(cmd, "@H", "MD_MapZone.H", z.H);
        ColumnParams.Add(cmd, "@Actor", "MD_MapZone.CreatedBy", actor);
        return (int)cmd.ExecuteScalar()!;
    }

    public void DeleteMapZone(int zoneId)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand("DELETE dbo.MD_MapZone WHERE ZoneID = @Id", conn);
        ColumnParams.AddFilter(cmd, "@Id", "MD_MapZone.ZoneID", zoneId);
        cmd.ExecuteNonQuery();
    }

    /// <summary>사용 중인 스테이션(= POP) — 라인 공정이 INJ·IMG·PNT 인 것.</summary>
    public List<StationRow> ListStations()
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand("""
            SELECT s.StationCode, s.StationName, s.StationNameEn, s.LineID, l.LineName, wc.ProcessCode, l.LineNameEn
            FROM   dbo.MD_Station s
            JOIN   dbo.MD_Line l ON l.LineID = s.LineID
            LEFT JOIN dbo.MD_WorkCenter wc ON wc.WCID = l.WCID
            WHERE  ISNULL(s.Status,'ACTIVE') <> 'INACTIVE' AND ISNULL(l.Status,'ACTIVE') <> 'INACTIVE'
              AND  wc.ProcessCode IN ('INJ','IMG','PNT')
            ORDER  BY wc.ProcessCode, s.LineID, s.OrderSeq, s.StationCode
            """, conn);
        using var r = cmd.ExecuteReader();
        var list = new List<StationRow>();
        while (r.Read())
            list.Add(new StationRow(r.GetString(0), r.GetString(1), Str(r, 2), r.GetString(3), MasterDataRepository.LocalName(Str(r, 4), Str(r, 6)), Str(r, 5)));
        return list;
    }

    /// <summary>
    /// 가동 판정용 WO 슬롯 — <paramref name="from"/>~<paramref name="to"/> 의 PP_LineSchedule EntryType WO(취소 제외).
    /// 교대가 자정을 넘으므로 근무일과 다음 날을 함께 읽는다.
    /// </summary>
    public List<LaborFloorCalc.Slot> ListWoSlots(DateOnly from, DateOnly to)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand("""
            SELECT LineID, ScheduleDate, StartMin, EndMin
            FROM   dbo.PP_LineSchedule
            WHERE  ScheduleDate BETWEEN @From AND @To AND EntryType = 'WO' AND WoID IS NOT NULL
              AND  ISNULL(Status,'') NOT IN ('CANCELLED','CANCELED','CANCEL')
            """, conn);
        ColumnParams.AddFilter(cmd, "@From", "PP_LineSchedule.ScheduleDate", from.ToDateTime(TimeOnly.MinValue));
        ColumnParams.AddFilter(cmd, "@To", "PP_LineSchedule.ScheduleDate", to.ToDateTime(TimeOnly.MinValue));
        using var r = cmd.ExecuteReader();
        var list = new List<LaborFloorCalc.Slot>();
        while (r.Read())
            list.Add(new LaborFloorCalc.Slot(r.GetString(0), DateOnly.FromDateTime(r.GetDateTime(1)), Convert.ToInt32(r.GetValue(2)), Convert.ToInt32(r.GetValue(3))));
        return list;
    }

    /// <summary>전기일 경계(SYS_Config DAY_CUTOFF_TIME, 없으면 자정).</summary>
    public TimeSpan ReadDayCutoff()
    {
        using var conn = _factory.OpenConnection();
        return ProdCalendar.ReadCutoff(conn, null);
    }
}
