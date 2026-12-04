using AMES.Data.Connection;
using AMES.Data.Services;
using Microsoft.Data.SqlClient;

namespace AMES.Data.Repositories;

/// <summary>
/// 현장 인력 — 포지션(MD_LaborPosition)·필요 인원(MD_LaborRequirement)·채용·전환 계획(HR_HirePlan)(11-30, MD-036·MD-037).
/// 외래키가 없으므로 사용 중 삭제 거부·포지션 존재 확인은 여기서 한다. 투입 기록(HR_Attendance)은 2단계(POP 투입 체크).
/// </summary>
public sealed partial class LaborRepository
{
    private readonly AmesConnectionFactory _factory;
    public LaborRepository(AmesConnectionFactory factory) => _factory = factory ?? throw new ArgumentNullException(nameof(factory));

    // ── 포지션 ───────────────────────────────────────────────────────────────
    public sealed record PositionRow(
        string PositionID, string ProcessCode, string PositionName, string? PositionNameEn,
        string? LineID, string? StationCode, bool LeaderFlag, int SortOrder, bool ActiveFlag,
        string? CreatedBy, DateTime? CreatedTS, string? ModifiedBy, DateTime? ModifiedTS);

    public List<PositionRow> ListPositions()
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand("""
            SELECT PositionID, ProcessCode, PositionName, PositionNameEn, LineID, StationCode,
                   LeaderFlag, SortOrder, ActiveFlag, CreatedBy, CreatedTS, ModifiedBy, ModifiedTS
            FROM   dbo.MD_LaborPosition
            ORDER  BY ProcessCode, SortOrder, PositionID
            """, conn);
        using var r = cmd.ExecuteReader();
        var list = new List<PositionRow>();
        while (r.Read())
            list.Add(new PositionRow(r.GetString(0), r.GetString(1), r.GetString(2), Str(r, 3), Str(r, 4), Str(r, 5),
                r.GetBoolean(6), r.GetInt32(7), r.GetBoolean(8), Str(r, 9), Dt(r, 10), Str(r, 11), Dt(r, 12)));
        return list;
    }

    public bool PositionExists(string positionId)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand("SELECT COUNT(*) FROM dbo.MD_LaborPosition WHERE PositionID = @Id", conn);
        ColumnParams.AddFilter(cmd, "@Id", "MD_LaborPosition.PositionID", positionId);
        return (int)cmd.ExecuteScalar()! > 0;
    }

    public void InsertPosition(PositionRow p, string actor)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand("""
            INSERT dbo.MD_LaborPosition (PositionID, ProcessCode, PositionName, PositionNameEn, LineID, StationCode,
                                         LeaderFlag, SortOrder, ActiveFlag, CreatedBy, CreatedTS)
            VALUES (@Id, @Proc, @Name, @NameEn, @Line, @Station, @Leader, @Sort, @Active, @Actor, SYSDATETIME())
            """, conn);
        AddPosition(cmd, p);
        ColumnParams.Add(cmd, "@Actor", "MD_LaborPosition.CreatedBy", actor);
        cmd.ExecuteNonQuery();
    }

    public void UpdatePosition(PositionRow p, string actor)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand("""
            UPDATE dbo.MD_LaborPosition
            SET    ProcessCode = @Proc, PositionName = @Name, PositionNameEn = @NameEn, LineID = @Line, StationCode = @Station,
                   LeaderFlag = @Leader, SortOrder = @Sort, ActiveFlag = @Active, ModifiedBy = @Actor, ModifiedTS = SYSDATETIME()
            WHERE  PositionID = @Id
            """, conn);
        AddPosition(cmd, p);
        ColumnParams.Add(cmd, "@Actor", "MD_LaborPosition.ModifiedBy", actor);
        if (cmd.ExecuteNonQuery() == 0) throw new InvalidOperationException($"Position {p.PositionID} was not found.");
    }

    static void AddPosition(SqlCommand cmd, PositionRow p)
    {
        ColumnParams.Add(cmd, "@Id",      "MD_LaborPosition.PositionID",     p.PositionID);
        ColumnParams.Add(cmd, "@Proc",    "MD_LaborPosition.ProcessCode",    p.ProcessCode);
        ColumnParams.Add(cmd, "@Name",    "MD_LaborPosition.PositionName",   p.PositionName);
        ColumnParams.Add(cmd, "@NameEn",  "MD_LaborPosition.PositionNameEn", Blank(p.PositionNameEn));
        ColumnParams.Add(cmd, "@Line",    "MD_LaborPosition.LineID",         Blank(p.LineID));
        ColumnParams.Add(cmd, "@Station", "MD_LaborPosition.StationCode",    Blank(p.StationCode));
        ColumnParams.Add(cmd, "@Leader",  "MD_LaborPosition.LeaderFlag",     p.LeaderFlag);
        ColumnParams.Add(cmd, "@Sort",    "MD_LaborPosition.SortOrder",      p.SortOrder);
        ColumnParams.Add(cmd, "@Active",  "MD_LaborPosition.ActiveFlag",     p.ActiveFlag);
    }

    /// <summary>
    /// 포지션 삭제 — 계획·투입 기록이 있으면 거부(<see cref="PositionInUseException"/>, 사용 안 함으로 돌릴 것).
    /// 필요 인원 이력은 포지션에 딸린 값이라 같은 트랜잭션에서 함께 지운다.
    /// </summary>
    public void DeletePosition(string positionId)
    {
        using var conn = _factory.OpenConnection();
        using var tx = conn.BeginTransaction();
        using (var chk = new SqlCommand("""
            SELECT (SELECT COUNT(*) FROM dbo.HR_HirePlan   WITH (UPDLOCK, HOLDLOCK) WHERE PositionID = @Id),
                   (SELECT COUNT(*) FROM dbo.HR_Attendance WITH (UPDLOCK, HOLDLOCK) WHERE PositionID = @Id)
            """, conn, tx))
        {
            ColumnParams.AddFilter(chk, "@Id", "MD_LaborPosition.PositionID", positionId);
            using var r = chk.ExecuteReader();
            r.Read();
            var (plans, attendance) = (r.GetInt32(0), r.GetInt32(1));
            if (plans + attendance > 0) throw new PositionInUseException(positionId, plans, attendance);
        }
        using (var del = new SqlCommand("""
            DELETE dbo.MD_LaborRequirement WHERE PositionID = @Id;
            DELETE dbo.MD_LaborPosition    WHERE PositionID = @Id;
            """, conn, tx))
        {
            ColumnParams.AddFilter(del, "@Id", "MD_LaborPosition.PositionID", positionId);
            del.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public sealed class PositionInUseException(string positionId, int plans, int attendance)
        : InvalidOperationException($"Position {positionId} is used by {plans} plan(s) and {attendance} attendance record(s).")
    {
        public int Plans { get; } = plans;
        public int Attendance { get; } = attendance;
    }

    // ── 필요 인원 ─────────────────────────────────────────────────────────────
    public sealed record RequirementRow(
        int RequirementID, string PositionID, string ShiftCode, DateOnly EffectiveFrom, int ReqHeadcount, string? Note,
        string? CreatedBy, DateTime? CreatedTS, string? ModifiedBy, DateTime? ModifiedTS)
    {
        public StaffingPlanCalc.Requirement ToCalc() => new(PositionID, ShiftCode, EffectiveFrom, ReqHeadcount);
    }

    public List<RequirementRow> ListRequirements(string? positionId = null)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand("""
            SELECT RequirementID, PositionID, ShiftCode, EffectiveFrom, ReqHeadcount, Note, CreatedBy, CreatedTS, ModifiedBy, ModifiedTS
            FROM   dbo.MD_LaborRequirement
            WHERE  @Id IS NULL OR PositionID = @Id
            ORDER  BY PositionID, ShiftCode, EffectiveFrom
            """, conn);
        ColumnParams.AddFilter(cmd, "@Id", "MD_LaborRequirement.PositionID", positionId);
        using var r = cmd.ExecuteReader();
        var list = new List<RequirementRow>();
        while (r.Read())
            list.Add(new RequirementRow(r.GetInt32(0), r.GetString(1), r.GetString(2), DateOnly.FromDateTime(r.GetDateTime(3)),
                r.GetInt32(4), Str(r, 5), Str(r, 6), Dt(r, 7), Str(r, 8), Dt(r, 9)));
        return list;
    }

    /// <summary>같은 포지션·교대·적용일이 이미 있으면 <see cref="DuplicateRequirementException"/>(수정할 것).</summary>
    public int InsertRequirement(string positionId, string shiftCode, DateOnly effectiveFrom, int headcount, string? note, string actor)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand("""
            IF EXISTS (SELECT 1 FROM dbo.MD_LaborRequirement WITH (UPDLOCK, HOLDLOCK)
                       WHERE PositionID = @Id AND ShiftCode = @Shift AND EffectiveFrom = @From)
                SELECT CAST(-1 AS int);
            ELSE
            BEGIN
                INSERT dbo.MD_LaborRequirement (PositionID, ShiftCode, EffectiveFrom, ReqHeadcount, Note, CreatedBy, CreatedTS)
                VALUES (@Id, @Shift, @From, @Hc, @Note, @Actor, SYSDATETIME());
                SELECT CAST(SCOPE_IDENTITY() AS int);
            END
            """, conn);
        ColumnParams.Add(cmd, "@Id",    "MD_LaborRequirement.PositionID",    positionId);
        ColumnParams.Add(cmd, "@Shift", "MD_LaborRequirement.ShiftCode",     shiftCode);
        ColumnParams.Add(cmd, "@From",  "MD_LaborRequirement.EffectiveFrom", effectiveFrom.ToDateTime(TimeOnly.MinValue));
        ColumnParams.Add(cmd, "@Hc",    "MD_LaborRequirement.ReqHeadcount",  headcount);
        ColumnParams.Add(cmd, "@Note",  "MD_LaborRequirement.Note",          Blank(note));
        ColumnParams.Add(cmd, "@Actor", "MD_LaborRequirement.CreatedBy",     actor);
        var id = (int)cmd.ExecuteScalar()!;
        if (id < 0) throw new DuplicateRequirementException(positionId, shiftCode, effectiveFrom);
        return id;
    }

    /// <summary>인원·메모만 고친다 — 교대·적용일을 바꾸려면 지우고 새로 넣는다(이력 키).</summary>
    public void UpdateRequirement(int requirementId, int headcount, string? note, string actor)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand("""
            UPDATE dbo.MD_LaborRequirement
            SET    ReqHeadcount = @Hc, Note = @Note, ModifiedBy = @Actor, ModifiedTS = SYSDATETIME()
            WHERE  RequirementID = @Id
            """, conn);
        ColumnParams.Add(cmd, "@Id",    "MD_LaborRequirement.RequirementID", requirementId);
        ColumnParams.Add(cmd, "@Hc",    "MD_LaborRequirement.ReqHeadcount",  headcount);
        ColumnParams.Add(cmd, "@Note",  "MD_LaborRequirement.Note",          Blank(note));
        ColumnParams.Add(cmd, "@Actor", "MD_LaborRequirement.ModifiedBy",    actor);
        cmd.ExecuteNonQuery();
    }

    public void DeleteRequirement(int requirementId)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand("DELETE dbo.MD_LaborRequirement WHERE RequirementID = @Id", conn);
        ColumnParams.Add(cmd, "@Id", "MD_LaborRequirement.RequirementID", requirementId);
        cmd.ExecuteNonQuery();
    }

    public sealed class DuplicateRequirementException(string positionId, string shiftCode, DateOnly from)
        : InvalidOperationException($"Requirement {positionId}/{shiftCode}/{from:yyyy-MM-dd} already exists.");

    // ── 채용·전환 계획 ─────────────────────────────────────────────────────────
    public sealed record HirePlanRow(
        int PlanID, string PlanType, string PositionID, string ShiftCode, string? FromShiftCode, DateOnly PlannedDate,
        string? CandidateName, int? WorkerID, string? EmployeeNo, string? EmployeeName, string Status, string? Note,
        string? CreatedBy, DateTime? CreatedTS, string? ModifiedBy, DateTime? ModifiedTS)
    {
        public StaffingPlanCalc.Plan ToCalc() => new(PlanType, PositionID, ShiftCode, FromShiftCode, PlannedDate, Status);
    }

    /// <summary>투입 예정일이 <paramref name="to"/> 이하인 계획 전부 — 누적을 내려면 기간 앞의 계획도 필요하다.</summary>
    public List<HirePlanRow> ListHirePlans(DateOnly to)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand("""
            SELECT p.PlanID, p.PlanType, p.PositionID, p.ShiftCode, p.FromShiftCode, p.PlannedDate, p.CandidateName,
                   p.WorkerID, w.EmployeeNo, w.EmployeeName, p.Status, p.Note, p.CreatedBy, p.CreatedTS, p.ModifiedBy, p.ModifiedTS
            FROM   dbo.HR_HirePlan p
            LEFT   JOIN dbo.MD_Worker w ON w.WorkerID = p.WorkerID
            WHERE  p.PlannedDate <= @To
            ORDER  BY p.PlannedDate, p.PositionID, p.ShiftCode, p.PlanID
            """, conn);
        ColumnParams.AddFilter(cmd, "@To", "HR_HirePlan.PlannedDate", to.ToDateTime(TimeOnly.MinValue));
        using var r = cmd.ExecuteReader();
        var list = new List<HirePlanRow>();
        while (r.Read())
            list.Add(new HirePlanRow(r.GetInt32(0), r.GetString(1), r.GetString(2), r.GetString(3), Str(r, 4),
                DateOnly.FromDateTime(r.GetDateTime(5)), Str(r, 6), r.IsDBNull(7) ? null : r.GetInt32(7), Str(r, 8), Str(r, 9),
                r.GetString(10), Str(r, 11), Str(r, 12), Dt(r, 13), Str(r, 14), Dt(r, 15)));
        return list;
    }

    public sealed record HirePlanInput(
        string PlanType, string PositionID, string ShiftCode, string? FromShiftCode, DateOnly PlannedDate,
        string? CandidateName, int? WorkerID, string Status, string? Note);

    /// <summary>같은 내용으로 <paramref name="count"/> 명(1행 = 1명)을 한 트랜잭션에 넣는다. 새 PlanID 목록을 돌려준다.</summary>
    public List<int> InsertHirePlans(HirePlanInput p, int count, string actor)
    {
        if (count is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(count));
        CheckPlan(p);
        using var conn = _factory.OpenConnection();
        using var tx = conn.BeginTransaction();
        RequirePosition(conn, tx, p.PositionID);
        var ids = new List<int>();
        for (var i = 0; i < count; i++)
        {
            using var cmd = new SqlCommand("""
                INSERT dbo.HR_HirePlan (PlanType, PositionID, ShiftCode, FromShiftCode, PlannedDate, CandidateName, WorkerID,
                                        Status, Note, CreatedBy, CreatedTS)
                VALUES (@Type, @Pos, @Shift, @From, @Date, @Cand, @Worker, @Status, @Note, @Actor, SYSDATETIME());
                SELECT CAST(SCOPE_IDENTITY() AS int);
                """, conn, tx);
            AddPlan(cmd, p);
            ColumnParams.Add(cmd, "@Actor", "HR_HirePlan.CreatedBy", actor);
            ids.Add((int)cmd.ExecuteScalar()!);
        }
        tx.Commit();
        return ids;
    }

    public void UpdateHirePlan(int planId, HirePlanInput p, string actor)
    {
        CheckPlan(p);
        using var conn = _factory.OpenConnection();
        using var tx = conn.BeginTransaction();
        RequirePosition(conn, tx, p.PositionID);
        using var cmd = new SqlCommand("""
            UPDATE dbo.HR_HirePlan
            SET    PlanType = @Type, PositionID = @Pos, ShiftCode = @Shift, FromShiftCode = @From, PlannedDate = @Date,
                   CandidateName = @Cand, WorkerID = @Worker, Status = @Status, Note = @Note,
                   ModifiedBy = @Actor, ModifiedTS = SYSDATETIME()
            WHERE  PlanID = @Id
            """, conn, tx);
        AddPlan(cmd, p);
        ColumnParams.Add(cmd, "@Id",    "HR_HirePlan.PlanID",     planId);
        ColumnParams.Add(cmd, "@Actor", "HR_HirePlan.ModifiedBy", actor);
        if (cmd.ExecuteNonQuery() == 0) throw new InvalidOperationException($"Plan {planId} was not found.");
        tx.Commit();
    }

    public void DeleteHirePlan(int planId)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand("DELETE dbo.HR_HirePlan WHERE PlanID = @Id", conn);
        ColumnParams.Add(cmd, "@Id", "HR_HirePlan.PlanID", planId);
        cmd.ExecuteNonQuery();
    }

    static void CheckPlan(HirePlanInput p)
    {
        var err = StaffingPlanCalc.Validate(p.PlanType, p.ShiftCode, p.FromShiftCode, p.Status, p.WorkerID is not null);
        if (err is not null) throw new InvalidOperationException(err);
    }

    static void AddPlan(SqlCommand cmd, HirePlanInput p)
    {
        var transfer = string.Equals(p.PlanType, StaffingPlanCalc.Transfer, StringComparison.OrdinalIgnoreCase);
        ColumnParams.Add(cmd, "@Type",   "HR_HirePlan.PlanType",      p.PlanType.ToUpperInvariant());
        ColumnParams.Add(cmd, "@Pos",    "HR_HirePlan.PositionID",    p.PositionID);
        ColumnParams.Add(cmd, "@Shift",  "HR_HirePlan.ShiftCode",     p.ShiftCode);
        ColumnParams.Add(cmd, "@From",   "HR_HirePlan.FromShiftCode", transfer ? Blank(p.FromShiftCode) : null);
        ColumnParams.Add(cmd, "@Date",   "HR_HirePlan.PlannedDate",   p.PlannedDate.ToDateTime(TimeOnly.MinValue));
        ColumnParams.Add(cmd, "@Cand",   "HR_HirePlan.CandidateName", Blank(p.CandidateName));
        ColumnParams.Add(cmd, "@Worker", "HR_HirePlan.WorkerID",      p.WorkerID);
        ColumnParams.Add(cmd, "@Status", "HR_HirePlan.Status",        p.Status.ToUpperInvariant());
        ColumnParams.Add(cmd, "@Note",   "HR_HirePlan.Note",          Blank(p.Note));
    }

    // 외래키 대신 — 없는 포지션으로 계획을 넣지 않게
    static void RequirePosition(SqlConnection conn, SqlTransaction tx, string positionId)
    {
        using var cmd = new SqlCommand("SELECT COUNT(*) FROM dbo.MD_LaborPosition WHERE PositionID = @Id", conn, tx);
        ColumnParams.AddFilter(cmd, "@Id", "MD_LaborPosition.PositionID", positionId);
        if ((int)cmd.ExecuteScalar()! == 0) throw new InvalidOperationException($"Position {positionId} was not found.");
    }

    static string? Str(SqlDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);
    static DateTime? Dt(SqlDataReader r, int i) => r.IsDBNull(i) ? null : r.GetDateTime(i);
    static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}
