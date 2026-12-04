using AMES.Contracts.Dto;
using AMES.Data.Connection;
using AMES.Data.Repositories;
using AMES.Data.Services;
using AMES.Pop.Common;

namespace AMES.Pop.Services;

/// <summary>
/// POP 투입 체크(11-30 2단계) — 작업자 각자 배지를 찍으면 이 POP 의 위치(고정 위치 PopTerminal:Location, 없으면 로그인한 라인·스테이션)에
/// 연결된 포지션으로 체크인·체크아웃한다(규칙 <see cref="AttendanceRules"/>). DB 가 끊겨도 받는다 — 공용 큐(<see cref="OfflineWork"/>)에
/// 올렸다가 복구 때 찍은 시각으로 같은 저장소 메서드에 반영한다. 화면의 「지금 투입 중」은 마지막으로 읽은 사본 + 아직 못 올린 작업.
/// </summary>
/// <summary>POP 투입 위치(라인·스테이션·공정). StationCode null = 라인만 고정(스테이션 미선택) — 라인에 연결된 포지션으로 찾는다.</summary>
public sealed record AttendLocation(string LineId, string? StationCode, string? ProcessCode);

internal static class OfflineAttend
{
    public const string Process = "ATTEND";
    public const string KindIn = "In", KindOut = "Out";

    const string KeyPositions = "attend.positions";
    static string KeyOpen(AttendLocation loc) => $"attend.open.{loc.LineId}.{loc.StationCode ?? "-"}".ToUpperInvariant();

    public sealed record OpenPerson(string EmployeeNo, string Name, string PositionID, DateTime InTS, bool Pending);

    static bool Eq(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 이 POP 의 투입 위치 — 고정 위치가 있으면 그것(스테이션 고정이 없으면 같은 라인의 로그인·선택 스테이션), 없으면 로그인 세션 또는
    /// 로그인 화면에서 고른 라인·스테이션. 라인을 모르면 null.
    /// </summary>
    public static AttendLocation? Resolve(PopSessionDto? session, string? pickedLine = null, string? pickedStation = null)
    {
        var cfg = AppConfig.Current;
        var line = cfg.FixedLineId ?? session?.LineId ?? pickedLine;
        if (string.IsNullOrWhiteSpace(line)) return null;
        string? station = cfg.FixedStationCode;
        if (station is null)
        {
            if (session is not null && Eq(session.LineId, line)) station = session.TerminalId;
            else if (Eq(pickedLine, line)) station = pickedStation;
        }
        return new AttendLocation(line, string.IsNullOrWhiteSpace(station) ? null : station, OfflineAuth.ProcessOf(line));
    }

    /// <summary>사용 중인 포지션 전부(사본 — 온라인이면 새로 읽는다).</summary>
    public static List<LaborRepository.PositionRow> Positions()
        => OfflineReads.Get(KeyPositions, () => PopServices.Labor.ListPositions().Where(p => p.ActiveFlag).ToList(), new List<LaborRepository.PositionRow>());

    public static List<LaborRepository.PositionRow> Candidates(AttendLocation loc)
        => AttendanceRules.CandidatePositions(Positions(), p => p.LineID, p => p.StationCode, p => p.ProcessCode,
                                              loc.LineId, loc.StationCode, loc.ProcessCode);

    static List<WorkOp> Pending(Func<WorkOp, bool>? filter = null)
        => OfflineWork.PendingOps(o => o.Process == Process && (filter is null || filter(o)));

    /// <summary>이 위치의 포지션에 지금 투입 중인 사람 — 사본(온라인이면 새로 읽음) 위에 아직 못 올린 작업을 얹는다.</summary>
    public static List<OpenPerson> OpenAt(AttendLocation loc)
    {
        var ids = Candidates(loc).Select(p => p.PositionID).ToList();
        var list = OfflineReads.Get(KeyOpen(loc),
            () => PopServices.Labor.ListOpen(ids).Select(r => new OpenPerson(r.EmployeeNo, r.EmployeeName, r.PositionID, r.InTS, false)).ToList(),
            new List<OpenPerson>());
        foreach (var op in Pending())
        {
            list.RemoveAll(p => Eq(p.EmployeeNo, op.EmployeeNo));
            if (op.Kind == KindIn && ids.Contains(op.Args.GetValueOrDefault("Pos") ?? "", StringComparer.OrdinalIgnoreCase))
                list.Add(new OpenPerson(op.EmployeeNo, op.Args.GetValueOrDefault("Name") ?? op.EmployeeNo, op.Args["Pos"]!, op.At, true));
        }
        return list.OrderBy(p => p.InTS).ToList();
    }

    /// <summary>그 사람의 열린 투입(포지션·체크인 시각) — 남은 작업 → 서버(온라인) → 이 위치 사본 순.</summary>
    public static (string? PositionID, DateTime? InTS) OpenOf(string employeeNo, AttendLocation loc)
    {
        if (Pending(o => Eq(o.EmployeeNo, employeeNo)).LastOrDefault() is { } last)
            return last.Kind == KindIn ? (last.Args.GetValueOrDefault("Pos"), last.At) : (null, null);
        if (!PopDb.IsOffline)
        {
            try
            {
                var open = PopServices.Labor.FindOpen(employeeNo);
                return (open?.PositionID, open?.InTS);
            }
            catch (Exception ex) when (DbHealth.IsConnectionFailure(ex)) { /* 사본으로 */ }
        }
        var cached = OfflineReads.Cached(KeyOpen(loc), new List<OpenPerson>()).FirstOrDefault(p => Eq(p.EmployeeNo, employeeNo));
        return (cached?.PositionID, cached?.InTS);
    }

    /// <summary>오프라인(또는 반영 중 연결 오류) — 큐에 올린다. 찍은 시각은 DB 시각 보정이 된 POP 시계.</summary>
    public static void Enqueue(string kind, string employeeNo, string? name, string? positionId, AttendLocation loc, bool eosBadge,
                               string source = LaborRepository.SourceBadge)
    {
        var op = new WorkOp
        {
            Process = Process, Kind = kind, At = DbClock.Now, LineId = loc.LineId, StationCode = loc.StationCode ?? "",
            EmployeeNo = employeeNo, OperatorId = employeeNo, LotCode = $"ATTEND {employeeNo}",
        };
        op.Args["Pos"] = positionId;
        op.Args["Name"] = name;
        op.Args["Eos"] = eosBadge ? "1" : null;
        op.Args["Src"] = source == LaborRepository.SourceBadge ? null : source;   // 옛 큐 항목은 Src 없음 = 배지
        OfflineWork.Enqueue(op);
    }

    /// <summary>복구 반영 — 충돌이면 사유, 정상(재전송 포함)이면 null.</summary>
    public static string? Apply(WorkOp op)
    {
        try
        {
            if (op.Kind == KindIn)
            {
                // 오프라인에서 처음 찍은 EOS 배지 — 로그인 화면 스캔과 같이 그 자리에서 작업자로 등록한다
                if (op.Args.GetValueOrDefault("Eos") == "1" && op.EmployeeNo.Length <= 20)
                    PopServices.Workers.EnsureRegistered(op.EmployeeNo, op.Args.GetValueOrDefault("Name"));
                PopServices.Labor.CheckIn(op.EmployeeNo, op.Args["Pos"] ?? "", NullIfEmpty(op.StationCode),
                    op.Args.GetValueOrDefault("Src") ?? LaborRepository.SourceBadge,
                    op.EmployeeNo, DefaultShift, op.At);
                return null;
            }
            if (op.Kind == KindOut)
            {
                PopServices.Labor.CheckOut(op.EmployeeNo, op.EmployeeNo, op.At);
                return null;
            }
            return $"unknown attend op {op.Kind}";
        }
        catch (LaborRepository.UnknownWorkerException) { return "UnknownWorker"; }
        catch (InvalidOperationException ex) when (ex.Message.StartsWith("Position ")) { return "PositionMissing"; }
    }

    static string? NullIfEmpty(string s) => s.Length == 0 ? null : s;

    // ── POP 로그인 = 자동 투입(12-02) — 규칙 정본 AttendanceRules.LoginCheckInPosition·LogoutEndsAttendance ──

    /// <summary>
    /// 로그인 성공 직후 — 현장 작업자가 INJ·IMG·PNT 단말에 로그인했고 그 자리 포지션이 하나로 정해지면 그 포지션에 투입(Source LOGIN).
    /// 이미 투입 중이면 그대로, 다른 자리에 열려 있으면 이동. 화면 전환을 막지 않게 백그라운드로 돌고, DB 가 끊겨 있으면 큐에 올린다.
    /// </summary>
    public static void LoginCheckInInBackground(PopSessionDto session) => _ = Task.Run(() =>
    {
        try
        {
            if (!session.IsWorker) return;
            var loc = Resolve(session);
            if (loc is null) return;
            var cands = Candidates(loc).Select(p => p.PositionID).ToList();
            var (openPos, _) = OpenOf(session.EmployeeNo, loc);
            var pos = AttendanceRules.LoginCheckInPosition(session.IsWorker, loc.ProcessCode, cands, openPos);
            if (pos is null) return;
            if (!PopDb.IsOffline)
            {
                try
                {
                    PopServices.Labor.CheckIn(session.EmployeeNo, pos, loc.StationCode, LaborRepository.SourceLogin,
                        session.EmployeeNo, DefaultShift);
                    PopLog.Append("attend", "OfflineAttend", $"login check-in {session.EmployeeNo} → {pos}");
                    return;
                }
                catch (Exception ex) when (DbHealth.IsConnectionFailure(ex)) { /* 큐로 */ }
            }
            Enqueue(KindIn, session.EmployeeNo, session.EmployeeName, pos, loc, eosBadge: false, LaborRepository.SourceLogin);
        }
        catch (Exception ex) { PopLog.Append("attend", "OfflineAttend", $"login check-in {session.EmployeeNo}: {ex.Message}"); }
    });

    /// <summary>
    /// 로그아웃 때 — 직접 로그아웃(USER)이면 그 사람의 열린 투입을 끝낸다(어느 자리·어떤 출처든). 유휴 자동 로그아웃(IDLE)은 끝내지 않는다.
    /// </summary>
    public static void LogoutCheckOutInBackground(PopSessionDto session, string reason) => _ = Task.Run(() =>
    {
        try
        {
            if (!session.IsWorker) return;
            var loc = Resolve(session) ?? new AttendLocation(session.LineId, session.TerminalId, OfflineAuth.ProcessOf(session.LineId));
            var (openPos, _) = OpenOf(session.EmployeeNo, loc);
            if (!AttendanceRules.LogoutEndsAttendance(session.IsWorker, reason, openPos)) return;
            if (!PopDb.IsOffline)
            {
                try
                {
                    PopServices.Labor.CheckOut(session.EmployeeNo, session.EmployeeNo);
                    PopLog.Append("attend", "OfflineAttend", $"logout check-out {session.EmployeeNo}");
                    return;
                }
                catch (Exception ex) when (DbHealth.IsConnectionFailure(ex)) { /* 큐로 */ }
            }
            Enqueue(KindOut, session.EmployeeNo, session.EmployeeName, openPos, loc, eosBadge: false, LaborRepository.SourceLogin);
        }
        catch (Exception ex) { PopLog.Append("attend", "OfflineAttend", $"logout check-out {session.EmployeeNo}: {ex.Message}"); }
    });

    // 교대 창에 안 걸릴 때의 교대 — 설정을 못 읽어도(테스트) 반영을 멈추지 않는다
    internal static string DefaultShift { get { try { return AppConfig.Current.DefaultShift; } catch { return "A"; } } }

    // 체크아웃을 빠뜨린 행 닫기 — 투입 체크 화면이 열려 있는 POP 들이 나눠 돌린다(5분에 한 번, 서버가 같은 결과를 내므로 겹쳐도 무해)
    static long _lastCloseTicks;
    public static void CloseExpiredInBackground()
    {
        if (PopDb.IsOffline) return;
        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref _lastCloseTicks);
        if (last != 0 && now - last < 5 * 60_000) return;
        if (Interlocked.CompareExchange(ref _lastCloseTicks, now, last) != last) return;
        _ = Task.Run(() =>
        {
            try { var n = PopServices.Labor.CloseExpired(); if (n > 0) PopLog.Append("attend", "OfflineAttend", $"auto-closed {n}"); }
            catch (Exception ex) { PopLog.Append("attend", "OfflineAttend", $"close expired: {ex.Message}"); }
        });
    }
}
