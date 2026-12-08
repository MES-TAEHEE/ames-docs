#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
seed_line_uph_compare_demo.py  (12-08) 로컬 AMES_DEV 전용 — MD-039 「라인 비교」 확인용 샘플.
seed_line_uph_demo.py(INJ-01 시나리오)와 함께 쓰면 INJ-01·02·03·04 네 라인을 겹쳐 비교할 수 있다.

라인마다 모양이 다르다(기간 10/1 ~ 오늘, A 교대 07:30~16:30, 평일):
  LINE-INJ-02  3명  안정적·빠름 — 학습 짧고 이탈 없음, 불량 1%, 고장 적음, 몰드 교체 60→40분
  LINE-INJ-03  3명  중간 — 10/27 한 명 이탈 → 11/2 충원(그 사이 느림·충원 뒤 1주 나쁨), 불량 3%, 몰드 교체 100→60분
  LINE-INJ-04  2명  느림 — 포지션 2개, 최고 85% 수준, 고장·불량(4%) 많음, 몰드 교체 150→90분

넣는 것(전부 CreatedBy 'SEED-UPH2' — 다시 돌리면 지우고 새로 넣음, 사번 W91xx~W93xx):
  MD_LaborPosition · MD_LaborRequirement · MD_Worker · HR_HirePlan(현재 인원 충원 완료) · HR_Attendance
  PR_ProductionResult(시간당 1행) · PR_DefectDetail · MNT_FailureRegister + PP_LineDowntimeLog · PR_MoldChange
그리고 같은 라인의 기존 인력 샘플(seed_hr_labor_demo 의 필요 인원·계획·투입)은 지워 시나리오와 섞이지 않게 한다.
(되돌리려면 tools/seed_hr_labor_demo.py 를 다시 돌린다.)

사용: python tools/seed_line_uph_compare_demo.py > out.sql  →  sqlcmd -f 65001 -I -b -i out.sql   (reapply_local_hr.sh 6단계)
"""
import random
import sys
from datetime import date, datetime, time, timedelta

MARK = "SEED-UPH2"
START = date(2026, 10, 1)
NOW = datetime.now().replace(second=0, microsecond=0)
TODAY = NOW.date()
CYCLE = 30
PROC = "INJ"
DEFECTS = ["INJ-D01", "INJ-D02", "INJ-D03", "INJ-D04"]

POSNAME = {"OP": ("사출기 운전", "Press Operator", 1), "TRIM": ("후가공·트리밍", "Trimming", 2), "PACK": ("검사·적재", "Inspection & Packing", 3)}

LINES = [
    dict(  # 안정적·빠름
        line="LINE-INJ-02", no="02", station="ST-INJ-02", equip="INJ-02-01-1800", std=120,
        molds=["LQ2DTRUC", "LQ2DTRUS", "LQ2RLGDU", "LQ2RLOPT"],
        mold_min=[60, 55, 50, 48, 45, 42, 40],
        f0=0.72, peak=0.99, ramp=10, dips=[], defect=lambda d: 0.02 if d <= date(2026, 10, 10) else 0.01,
        workers=[("W9101", "Olivia Grant", "OP", date(2026, 10, 1), None),
                 ("W9102", "Ethan Wells", "TRIM", date(2026, 10, 1), None),
                 ("W9103", "Sophia Lane", "PACK", date(2026, 10, 1), None)],
        stops=[(date(2026, 10, 14), time(10, 0), 30, "DOWN", "MATERIAL", "수지 건조 지연 — 자재 대기"),
               (date(2026, 11, 9), time(14, 0), 40, "FAIL", "MACHINE", "히터 밴드 점검"),
               (date(2026, 11, 30), time(9, 30), 25, "DOWN", "MATERIAL", "인서트 자재 대기")],
        seed=20261208),
    dict(  # 중간 — 이탈·충원
        line="LINE-INJ-03", no="03", station="ST-INJ-03", equip="INJ-03-01-1800", std=111,
        molds=["LXAFUS--", "LXARLF--", "LXARLRC-", "LXARLRS-"],
        mold_min=[100, 95, 90, 82, 78, 72, 68, 62, 60],
        f0=0.60, peak=0.94, ramp=18,
        dips=[(date(2026, 10, 27), date(2026, 11, 1), 0.45, date(2026, 11, 2), 7)],   # (결원 시작, 끝, 배수, 충원일, 충원 뒤 회복 일수)
        defect=lambda d: 0.045 if d <= date(2026, 10, 14) else (0.05 if date(2026, 10, 27) <= d <= date(2026, 11, 14) else 0.025),
        workers=[("W9111", "Noah Fisher", "OP", date(2026, 10, 1), None),
                 ("W9112", "Ava Mitchell", "TRIM", date(2026, 10, 1), date(2026, 10, 26)),
                 ("W9113", "Liam Ford", "PACK", date(2026, 10, 1), None),
                 ("W9114", "Mia Hayes", "TRIM", date(2026, 11, 2), None)],
        stops=[(date(2026, 10, 9), time(9, 0), 60, "FAIL", "MACHINE", "유압 펌프 소음 — 점검"),
               (date(2026, 10, 28), time(9, 0), 60, "DOWN", "MANPOWER", "인원 부족 — 후가공 대기"),
               (date(2026, 11, 18), time(13, 30), 45, "FAIL", "MACHINE", "취출 로봇 알람"),
               (date(2026, 12, 2), time(10, 0), 30, "DOWN", "MATERIAL", "수지 대기")],
        seed=20261209),
    dict(  # 느림 — 2명, 고장·불량 많음
        line="LINE-INJ-04", no="04", station="ST-INJ-04", equip="INJ-04-01-1400", std=100,
        molds=["MEADTRUC", "MEADTRUP", "MEADTFUP"],
        mold_min=[150, 145, 138, 130, 125, 118, 110, 105, 98, 90],
        f0=0.48, peak=0.85, ramp=26, dips=[],
        defect=lambda d: 0.07 if d <= date(2026, 10, 20) else 0.04,
        workers=[("W9121", "Lucas Hart", "OP", date(2026, 10, 1), None),
                 ("W9122", "Emma Cruz", "PACK", date(2026, 10, 1), None)],
        stops=[(date(2026, 10, 6), time(9, 0), 80, "FAIL", "MACHINE", "금형 냉각수 누수"),
               (date(2026, 10, 15), time(13, 0), 50, "FAIL", "MACHINE", "히터 밴드 단선"),
               (date(2026, 10, 23), time(8, 30), 45, "DOWN", "MATERIAL", "자재 대기"),
               (date(2026, 11, 4), time(10, 0), 90, "FAIL", "MACHINE", "스크류 마모 — 교체"),
               (date(2026, 11, 20), time(14, 0), 40, "FAIL", "MACHINE", "취출 로봇 센서"),
               (date(2026, 12, 1), time(9, 30), 35, "DOWN", "MANPOWER", "2명 체제 — 교대 인수 지연")],
        seed=20261210),
]


def workdays():
    d = START
    while d <= TODAY:
        if d.weekday() < 5:
            yield d
        d += timedelta(days=1)


DAYS = list(workdays())


def lerp(a, b, t):
    return a + (b - a) * max(0.0, min(1.0, t))


def factor(cfg, d):
    f = lerp(cfg["f0"], cfg["peak"], (d - START).days / cfg["ramp"])
    for (a, b, mult, fill, rec) in cfg["dips"]:
        if a <= d <= b:
            f *= mult
        elif d >= fill:
            k = (d - fill).days
            if k < rec:
                f *= lerp(0.80, 0.97, k / max(1, rec - 1))
    return f


def s(v):
    if v is None:
        return "NULL"
    if isinstance(v, bool):
        return "1" if v else "0"
    if isinstance(v, (int, float)):
        return str(v)
    if isinstance(v, datetime):
        return "'" + v.strftime("%Y-%m-%d %H:%M:%S") + "'"
    if isinstance(v, date):
        return "'" + v.isoformat() + "'"
    return "N'" + str(v).replace("'", "''") + "'"


def on_shift(w, d):
    return w[3] <= d and (w[4] is None or d <= w[4])


out = []
w = out.append
w("SET NOCOUNT ON; SET XACT_ABORT ON;")
w("BEGIN TRAN;")
w(f"""DELETE dd FROM dbo.PR_DefectDetail dd JOIN dbo.PR_ProductionResult r ON r.ResultID = dd.ResultID WHERE r.CreatedBy = '{MARK}';
DELETE dbo.PR_DefectDetail WHERE CreatedBy = '{MARK}';
DELETE dbo.PR_ProductionResult WHERE CreatedBy = '{MARK}';
DELETE dbo.PP_LineDowntimeLog WHERE CreatedBy = '{MARK}';
DELETE dbo.MNT_FailureRegister WHERE CreatedBy = '{MARK}';
DELETE dbo.PR_MoldChange WHERE CreatedBy = '{MARK}';
DELETE a FROM dbo.HR_Attendance a JOIN dbo.MD_Worker k ON k.WorkerID = a.WorkerID WHERE k.CreatedBy = '{MARK}';
DELETE dbo.HR_HirePlan WHERE CreatedBy = '{MARK}';
DELETE dbo.MD_LaborRequirement WHERE CreatedBy = '{MARK}';
DELETE dbo.MD_LaborPosition WHERE CreatedBy = '{MARK}';
DELETE dbo.MD_Worker WHERE CreatedBy = '{MARK}';""")

summary = []
for cfg in LINES:
    LINE, STATION, EQUIP, STD, NO = cfg["line"], cfg["station"], cfg["equip"], cfg["std"], cfg["no"]
    MOLDS = cfg["molds"]
    rnd = random.Random(cfg["seed"])
    WORKERS = cfg["workers"]
    pos_codes = sorted({x[2] for x in WORKERS}, key=lambda c: POSNAME[c][2])
    POS = [(f"INJ-{NO}-{c}",) + POSNAME[c] for c in pos_codes]
    lead_no = WORKERS[0][0]

    w(f"""DELETE a FROM dbo.HR_Attendance a JOIN dbo.MD_LaborPosition p ON p.PositionID = a.PositionID WHERE p.LineID = '{LINE}';
DELETE dbo.HR_HirePlan WHERE PositionID IN (SELECT PositionID FROM dbo.MD_LaborPosition WHERE LineID = '{LINE}');
DELETE dbo.MD_LaborRequirement WHERE PositionID IN (SELECT PositionID FROM dbo.MD_LaborPosition WHERE LineID = '{LINE}');""")

    ts0 = datetime(2026, 9, 20, 9, 0)
    w("INSERT dbo.MD_LaborPosition (PositionID, ProcessCode, PositionName, PositionNameEn, LineID, StationCode, LeaderFlag, SortOrder, ActiveFlag, CreatedBy, CreatedTS) VALUES")
    w(",\n".join(f"({s(p[0])},'{PROC}',{s(p[1])},{s(p[2])},'{LINE}','{STATION}',0,{500 + int(NO) * 10 + p[3]},1,'{MARK}',{s(ts0)})" for p in POS) + ";")
    w("INSERT dbo.MD_LaborRequirement (PositionID, ShiftCode, EffectiveFrom, ReqHeadcount, Note, CreatedBy, CreatedTS) VALUES")
    w(",\n".join(f"({s(p[0])},'A','2026-10-01',1,N'비교용 샘플',{s(MARK)},{s(ts0)})" for p in POS) + ";")
    w("INSERT dbo.MD_Worker (EmployeeNo, EmployeeName, PinHash, ActiveFlag, HireDate, ProcessCode, DefaultShift, CreatedBy, CreatedTS) VALUES")
    w(",\n".join(f"({s(x[0])},{s(x[1])},NULL,{0 if x[4] else 1},{s(x[3])},'{PROC}','A','{MARK}',{s(datetime.combine(x[3] - timedelta(days=7), time(9)))})"
                 for x in WORKERS) + ";")
    w("INSERT dbo.HR_HirePlan (PlanType, PositionID, ShiftCode, FromShiftCode, PlannedDate, CandidateName, WorkerID, Status, Note, CreatedBy, CreatedTS)")
    w(f"SELECT 'HIRE', v.P, 'A', NULL, v.D, v.C, k.WorkerID, 'FILLED', v.N, '{MARK}', DATEADD(day, -14, CAST(v.D AS datetime2)) FROM (VALUES")
    w(",\n".join(f"({s(f'INJ-{NO}-{x[2]}')},{s(x[3])},{s(x[1])},{s(x[0])},{s('비교용 샘플 — 신규' if x[3] == START else '결원 충원')})"
                 for x in WORKERS if x[4] is None))
    w(") v(P, D, C, No, N) JOIN dbo.MD_Worker k ON k.EmployeeNo = v.No;")

    # 투입
    att = []
    for d in DAYS:
        for x in WORKERS:
            if not on_shift(x, d):
                continue
            tin = datetime.combine(d, time(7, 20)) + timedelta(minutes=rnd.randint(0, 12))
            tout = datetime.combine(d, time(16, 30)) + timedelta(minutes=rnd.randint(0, 10))
            if tin > NOW:
                continue
            if tout > NOW:
                tout = None
            att.append((x[0], d, f"INJ-{NO}-{x[2]}", tin, tout))
    for i in range(0, len(att), 400):
        w("INSERT dbo.HR_Attendance (WorkerID, WorkDate, ShiftCode, PositionID, InTS, OutTS, BreakMin, Source, AutoCloseFlag, TerminalID, Note, CreatedBy, CreatedTS)")
        w(f"SELECT k.WorkerID, v.WD, 'A', v.P, v.I, v.O, 30, 'BADGE', 0, '{STATION}', NULL, k.EmployeeNo, v.I FROM (VALUES")
        w(",\n".join(f"({s(a[0])},{s(a[1])},{s(a[2])},{s(a[3])},{s(a[4])})" for a in att[i:i + 400]))
        w(") v(No, WD, P, I, O) JOIN dbo.MD_Worker k ON k.EmployeeNo = v.No;")

    # 정지 구간·몰드 교체
    stops_by_day = {}
    for (d, t0, mins, kind, reason, text) in cfg["stops"]:
        if d in DAYS:
            a = datetime.combine(d, t0)
            stops_by_day.setdefault(d, []).append((a, a + timedelta(minutes=mins)))
    mold_days = DAYS[3::5][:len(cfg["mold_min"])]
    molds = []
    cur = 0
    for i, d in enumerate(mold_days):
        mins = cfg["mold_min"][i] + rnd.randint(-4, 4)
        a = datetime.combine(d, time(13, 0))
        if a + timedelta(minutes=mins) > NOW:
            break
        molds.append((d, a, a + timedelta(minutes=mins), MOLDS[cur], MOLDS[(cur + 1) % len(MOLDS)], mins))
        cur = (cur + 1) % len(MOLDS)
        stops_by_day.setdefault(d, []).append((a, a + timedelta(minutes=mins)))

    def mold_at(t):
        m = MOLDS[0]
        for (_, a, b, old, new, _) in molds:
            if b <= t:
                m = new
        return m

    prod, defects = [], []
    for d in DAYS:
        crew = [x for x in WORKERS if on_shift(x, d)]
        if not crew:
            continue
        f = factor(cfg, d)
        lead = crew[0][0]
        for h in range(7, 17):
            hs = datetime.combine(d, time(h, 0))
            he = hs + timedelta(hours=1)
            a = max(hs, datetime.combine(d, time(7, 30)))
            b = min(he, datetime.combine(d, time(16, 30)), NOW)
            if b <= a:
                continue
            busy = set()
            for (sa, sb) in stops_by_day.get(d, []) + [(datetime.combine(d, time(12, 0)), datetime.combine(d, time(12, 30)))]:
                t = max(a, sa)
                m1 = min(b, sb)
                while t < m1:
                    busy.add(t)
                    t += timedelta(minutes=1)
            avail = int((b - a).total_seconds() // 60) - len(busy)
            if avail <= 0:
                continue
            hour_f = 0.88 if h == 7 else (0.93 if h == 12 else 1.0)
            good = round(STD * f * hour_f * rnd.uniform(0.94, 1.06) * avail / 60)
            if good <= 0:
                continue
            at = min(b, hs + timedelta(minutes=55)) - timedelta(seconds=rnd.randint(1, 50))
            prod.append((d, hs, at, good, lead, mold_at(at)))
        day_good = sum(p[3] for p in prod if p[0] == d)
        n = round(day_good * cfg["defect"](d) * rnd.uniform(0.8, 1.2))
        if n > 0 and day_good > 0:
            k = n if n < 4 else rnd.randint(1, n - 1)
            for code, q in ((rnd.choice(DEFECTS), k), (rnd.choice(DEFECTS), n - k)):
                if q > 0:
                    hs = datetime.combine(d, time(rnd.choice([9, 10, 11, 14, 15]), 0))
                    if hs + timedelta(minutes=50) <= NOW:
                        defects.append((d, hs, hs + timedelta(minutes=rnd.randint(5, 50)), code, q, lead))

    for i in range(0, len(prod), 400):
        w("INSERT dbo.PR_ProductionResult (EntryNo, WoID, LotID, LineID, ProcessCode, GoodQty, CycleSec, MoldID, OperatorID, SessionID, DefectFlag, EntryAt, ProdDate, ShiftCode, StationCode, CreatedBy, CreatedTS) VALUES")
        w(",\n".join(f"({s('U' + p[1].strftime('%y%m%d%H') + '-INJ' + NO)},NULL,NULL,'{LINE}','{PROC}',{p[3]},{CYCLE},{s(p[5])},{s(p[4])},NULL,0,{s(p[2])},{s(p[0])},'A','{STATION}','{MARK}',{s(p[2])})"
                     for p in prod[i:i + 400]) + ";")
    for (d, hs, at, code, q, lead) in defects:
        w(f"""INSERT dbo.PR_DefectDetail (ResultID, WoID, LotID, ProcessCode, DefectCode, Qty, DetectedAt, RegisteredBy, Disposition, StationCode, CreatedBy, CreatedTS)
SELECT TOP 1 ResultID, NULL, NULL, '{PROC}', {s(code)}, {q}, {s(at)}, {s(lead)}, 'SCRAP', '{STATION}', '{MARK}', {s(at)}
FROM dbo.PR_ProductionResult WHERE CreatedBy = '{MARK}' AND LineID = '{LINE}' AND EntryNo = {s('U' + hs.strftime('%y%m%d%H') + '-INJ' + NO)};""")

    fn = 0
    for (d, t0, mins, kind, reason, text) in cfg["stops"]:
        a = datetime.combine(d, t0)
        b = a + timedelta(minutes=mins)
        if d not in DAYS or b > NOW:
            continue
        if kind == "FAIL":
            fn += 1
            w(f"""INSERT dbo.MNT_FailureRegister (FailureNumber, EquipID, FailureType, Symptom, Severity, Source, Status, ReportedBy, ReportedAt, ResolvedAt, CreatedBy, CreatedTS)
VALUES ({s(f'FR-U{NO}-{fn:03d}')}, '{EQUIP}', 'BREAKDOWN', {s(text)}, 'MAJOR', 'POP', 'CLOSED', '{lead_no}', {s(a)}, {s(b)}, '{MARK}', {s(a)});
INSERT dbo.PP_LineDowntimeLog (LineID, StartTS, EndTS, DurationMin, ReasonCode, CauseCode, Comment, LoggedBy, FailureID, CreatedBy, CreatedTS)
VALUES ('{LINE}', {s(a)}, {s(b)}, {mins}, '{reason}', NULL, {s(text)}, '{lead_no}', SCOPE_IDENTITY(), '{MARK}', {s(a)});""")
        else:
            w(f"""INSERT dbo.PP_LineDowntimeLog (LineID, StartTS, EndTS, DurationMin, ReasonCode, CauseCode, Comment, LoggedBy, FailureID, CreatedBy, CreatedTS)
VALUES ('{LINE}', {s(a)}, {s(b)}, {mins}, '{reason}', NULL, {s(text)}, '{lead_no}', NULL, '{MARK}', {s(a)});""")
    for (d, a, b, old, new, mins) in molds:
        w(f"""INSERT dbo.PR_MoldChange (EquipID, LineID, OldMoldID, NewMoldID, Reason, DowntimeMin, StartedAt, CompletedAt, ChangedBy, CreatedBy, CreatedTS)
VALUES ('{EQUIP}', '{LINE}', {s(old)}, {s(new)}, 'MODEL', {mins}, {s(a)}, {s(b)}, '{lead_no}', '{MARK}', {s(a)});""")
    summary.append(f"{LINE}: attendance {len(att)}, results {len(prod)}, defects {len(defects)}, failures {fn}, mold changes {len(molds)}")

w("COMMIT;")
w("PRINT N'line uph compare demo — " + " | ".join(summary) + "';")
sys.stdout.reconfigure(encoding="utf-8")
print("\n".join(out))
