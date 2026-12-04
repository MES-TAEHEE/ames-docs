#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
seed_line_uph_demo.py  (12-03) 로컬 AMES_DEV 전용 — MD-039 라인 생산성(UPH) 분석 확인용 INJ 1 라인 시나리오 샘플.

사용자 시나리오(12-03):
  INJ 1 라인(LINE-INJ-01, 1,800T)에서 10/1 ~ 오늘까지 3명이 생산(A 교대 07:30~16:30, 평일).
  - 처음엔 느리다가(신규 라인·신규 인원 학습) 3주쯤 걸려 빨라짐.
  - 11월 초 1명 이탈(11/3 마지막 근무) → 1주 공백 → 다른 사람 투입.
  - 공백 중에 1명이 더 이탈(11/5 마지막 근무) → 같은 날(11/11) 2명이 함께 투입 → 3명 복귀.
  - 사람이 빠지면 느려지고, 다시 채운 뒤 1주 정도 나쁘다가 서서히 안정.
  - 중간중간 고장(비가동 연결)·자재 대기·불량.
  - 몰드 교체 시간이 처음엔 길다가(150분) 점점 짧아짐(45분).

넣는 것(전부 CreatedBy 'SEED-UPH' — 다시 돌리면 지우고 새로 넣음):
  MD_LaborPosition 3   INJ-01-OP(사출기 운전)·INJ-01-TRIM(후가공)·INJ-01-PACK(검사·적재) — ST-INJ-01
  MD_LaborRequirement  A 교대 각 1명(10/1~)
  MD_Worker 5          W9001~W9005 (이탈 2명은 ActiveFlag 0)
  HR_HirePlan          현재 인원 3명 충원 완료(MD-037 정원·작업인원이 맞도록)
  HR_Attendance        시나리오대로(오늘 교대 중이면 열린 행)
  PR_ProductionResult  시간당 1행(양품), PR_DefectDetail 불량, MNT_FailureRegister + PP_LineDowntimeLog 고장·비가동, PR_MoldChange 몰드 교체
그리고 같은 라인의 기존 샘플(seed_hr_labor_demo 의 INJ-01 포지션 필요 인원·계획·투입)을 지워 시나리오와 섞이지 않게 한다.

사용: python tools/seed_line_uph_demo.py > out.sql  →  sqlcmd -f 65001 -I -b -i out.sql   (reapply_local_hr.sh 가 함께 돌림)
"""
import random
from datetime import date, datetime, time, timedelta

MARK = "SEED-UPH"
LINE, STATION, EQUIP, PROC = "LINE-INJ-01", "ST-INJ-01", "INJ-01-01-1800", "INJ"
STD = 120                      # MD_MoldLine.UPH (INJ-01 금형 공통)
CYCLE = 30
MOLDS = ["NEAFUC--", "NEARUC--", "NEAWFUC-", "NEAWRUC-"]
START = date(2026, 10, 1)
NOW = datetime.now().replace(second=0, microsecond=0)
TODAY = NOW.date()
rnd = random.Random(20261203)

POS = [("INJ-01-OP", "사출기 운전", "Press Operator", 1),
       ("INJ-01-TRIM", "후가공·트리밍", "Trimming", 2),
       ("INJ-01-PACK", "검사·적재", "Inspection & Packing", 3)]
WORKERS = [  # 사번, 이름, 포지션, 첫 근무, 마지막 근무
    ("W9001", "Marcus Reed",    "INJ-01-OP",   date(2026, 10, 1),  None),
    ("W9002", "Tyler Brooks",   "INJ-01-TRIM", date(2026, 10, 1),  date(2026, 11, 3)),
    ("W9003", "Jasmine Cole",   "INJ-01-PACK", date(2026, 10, 1),  date(2026, 11, 5)),
    ("W9004", "Luis Ortega",    "INJ-01-TRIM", date(2026, 11, 11), None),
    ("W9005", "Hannah Pierce",  "INJ-01-PACK", date(2026, 11, 11), None),
]
# 고장(FAIL — 비가동 + 고장 등록)·비가동(DOWN) — (날짜, 시작, 분, 종류, 사유코드, 내용)
STOPS = [
    (date(2026, 10, 8),  time(10, 0),  90, "FAIL", "MACHINE",  "유압 누유 — 실린더 패킹 교체"),
    (date(2026, 10, 16), time(8, 0),   40, "DOWN", "MATERIAL", "수지 건조 지연 — 자재 대기"),
    (date(2026, 10, 22), time(14, 0),  45, "FAIL", "MACHINE",  "히터 밴드 단선"),
    (date(2026, 11, 6),  time(9, 0),   60, "DOWN", "MANPOWER", "인원 부족 — 1명 단독, 후가공 대기"),
    (date(2026, 11, 13), time(9, 15),  60, "FAIL", "MACHINE",  "취출 로봇 알람 — 그리퍼 센서"),
    (date(2026, 11, 25), time(13, 0),  30, "DOWN", "MATERIAL", "인서트 자재 대기"),
    (date(2026, 12, 1),  time(10, 30), 30, "FAIL", "MACHINE",  "노즐 막힘"),
]
MOLD_MIN = [150, 140, 125, 115, 105, 95, 90, 80, 75, 65, 60, 55, 50, 45]
DEFECTS = ["INJ-D01", "INJ-D02", "INJ-D03", "INJ-D04"]


def workdays():
    d = START
    while d <= TODAY:
        if d.weekday() < 5:
            yield d
        d += timedelta(days=1)


DAYS = list(workdays())


def lerp(a, b, t):
    return a + (b - a) * max(0.0, min(1.0, t))


def factor(d):
    """시나리오 생산성(기준 대비) — 학습 곡선 → 결원 → 신규 투입 후 회복."""
    if d <= date(2026, 11, 3):
        return lerp(0.55, 0.97, (d - START).days / 20)
    if d <= date(2026, 11, 5):
        return 0.70
    if d <= date(2026, 11, 10):
        return 0.38
    k = (d - date(2026, 11, 11)).days
    if k < 7:
        return lerp(0.58, 0.68, k / 6)
    return lerp(0.72, 0.97, (k - 7) / 12)


def defect_rate(d):
    if d <= date(2026, 10, 14):
        return 0.045
    if date(2026, 11, 4) <= d <= date(2026, 11, 18):
        return 0.05
    return 0.015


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
# 지우기 — 이 샘플 + 같은 라인의 이전 인력 샘플
w(f"""DELETE dd FROM dbo.PR_DefectDetail dd JOIN dbo.PR_ProductionResult r ON r.ResultID = dd.ResultID WHERE r.CreatedBy = '{MARK}';
DELETE dbo.PR_DefectDetail WHERE CreatedBy = '{MARK}';
DELETE dbo.PR_ProductionResult WHERE CreatedBy = '{MARK}';
DELETE dbo.PP_LineDowntimeLog WHERE CreatedBy = '{MARK}';
DELETE dbo.MNT_FailureRegister WHERE CreatedBy = '{MARK}';
DELETE dbo.PR_MoldChange WHERE CreatedBy = '{MARK}';
DELETE a FROM dbo.HR_Attendance a JOIN dbo.MD_LaborPosition p ON p.PositionID = a.PositionID WHERE p.LineID = '{LINE}';
DELETE a FROM dbo.HR_Attendance a JOIN dbo.MD_Worker k ON k.WorkerID = a.WorkerID WHERE k.CreatedBy = '{MARK}';
DELETE dbo.HR_HirePlan WHERE CreatedBy = '{MARK}' OR PositionID IN (SELECT PositionID FROM dbo.MD_LaborPosition WHERE LineID = '{LINE}');
DELETE dbo.MD_LaborRequirement WHERE CreatedBy = '{MARK}' OR PositionID IN (SELECT PositionID FROM dbo.MD_LaborPosition WHERE LineID = '{LINE}');
DELETE dbo.MD_LaborPosition WHERE CreatedBy = '{MARK}';
DELETE dbo.MD_Worker WHERE CreatedBy = '{MARK}';""")

ts0 = datetime(2026, 9, 20, 9, 0)
w("INSERT dbo.MD_LaborPosition (PositionID, ProcessCode, PositionName, PositionNameEn, LineID, StationCode, LeaderFlag, SortOrder, ActiveFlag, CreatedBy, CreatedTS) VALUES")
w(",\n".join(f"({s(p[0])},'{PROC}',{s(p[1])},{s(p[2])},'{LINE}','{STATION}',0,{500 + p[3]},1,'{MARK}',{s(ts0)})" for p in POS) + ";")
w("INSERT dbo.MD_LaborRequirement (PositionID, ShiftCode, EffectiveFrom, ReqHeadcount, Note, CreatedBy, CreatedTS) VALUES")
w(",\n".join(f"({s(p[0])},'A','2026-10-01',1,N'1,800T 신규 — 3명 1조',{s(MARK)},{s(ts0)})" for p in POS) + ";")
w("INSERT dbo.MD_Worker (EmployeeNo, EmployeeName, PinHash, ActiveFlag, HireDate, ProcessCode, DefaultShift, CreatedBy, CreatedTS) VALUES")
w(",\n".join(f"({s(x[0])},{s(x[1])},NULL,{0 if x[4] else 1},{s(x[3])},'{PROC}','A','{MARK}',{s(datetime.combine(x[3] - timedelta(days=7), time(9)))})"
             for x in WORKERS) + ";")
w("INSERT dbo.HR_HirePlan (PlanType, PositionID, ShiftCode, FromShiftCode, PlannedDate, CandidateName, WorkerID, Status, Note, CreatedBy, CreatedTS)")
w(f"SELECT 'HIRE', v.P, 'A', NULL, v.D, v.C, k.WorkerID, 'FILLED', v.N, '{MARK}', DATEADD(day, -14, CAST(v.D AS datetime2)) FROM (VALUES")
w(",\n".join(f"({s(x[2])},{s(x[3])},{s(x[1])},{s(x[0])},{s('1,800T 신규' if x[3] == START else '결원 충원(2명 동시 투입)')})"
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
        att.append((x[0], d, x[2], tin, tout))
for i in range(0, len(att), 400):
    w("INSERT dbo.HR_Attendance (WorkerID, WorkDate, ShiftCode, PositionID, InTS, OutTS, BreakMin, Source, AutoCloseFlag, TerminalID, Note, CreatedBy, CreatedTS)")
    w("SELECT k.WorkerID, v.WD, 'A', v.P, v.I, v.O, 30, 'BADGE', 0, 'ST-INJ-01', NULL, k.EmployeeNo, v.I FROM (VALUES")
    w(",\n".join(f"({s(a[0])},{s(a[1])},{s(a[2])},{s(a[3])},{s(a[4])})" for a in att[i:i + 400]))
    w(") v(No, WD, P, I, O) JOIN dbo.MD_Worker k ON k.EmployeeNo = v.No;")

# 정지 구간(분 단위) — 날짜별
stops_by_day = {}
for (d, t0, mins, kind, reason, text) in STOPS:
    if d in DAYS:
        a = datetime.combine(d, t0)
        stops_by_day.setdefault(d, []).append((a, a + timedelta(minutes=mins)))
mold_days = DAYS[2::4][:len(MOLD_MIN)]
molds = []
cur = 0
for i, d in enumerate(mold_days):
    mins = MOLD_MIN[i] + rnd.randint(-5, 5)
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


# 실적 — 시간당 1행
prod = []
defects = []
for d in DAYS:
    crew = [x for x in WORKERS if on_shift(x, d)]
    if not crew:
        continue
    f = factor(d)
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
            m0, m1 = max(a, sa), min(b, sb)
            t = m0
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
    # 하루 불량 — 1~2건
    day_good = sum(p[3] for p in prod if p[0] == d)
    n = round(day_good * defect_rate(d) * rnd.uniform(0.8, 1.2))
    if n > 0 and day_good > 0:
        k = n if n < 4 else rnd.randint(1, n - 1)
        for code, q in ((rnd.choice(DEFECTS), k), (rnd.choice(DEFECTS), n - k)):
            if q > 0:
                hs = datetime.combine(d, time(rnd.choice([9, 10, 11, 14, 15]), 0))
                if hs + timedelta(minutes=50) <= NOW:
                    defects.append((d, hs, hs + timedelta(minutes=rnd.randint(5, 50)), code, q, lead))

for i in range(0, len(prod), 400):
    w("INSERT dbo.PR_ProductionResult (EntryNo, WoID, LotID, LineID, ProcessCode, GoodQty, CycleSec, MoldID, OperatorID, SessionID, DefectFlag, EntryAt, ProdDate, ShiftCode, StationCode, CreatedBy, CreatedTS) VALUES")
    w(",\n".join(f"({s('U' + p[1].strftime('%y%m%d%H') + '-INJ01')},NULL,NULL,'{LINE}','{PROC}',{p[3]},{CYCLE},{s(p[5])},{s(p[4])},NULL,0,{s(p[2])},{s(p[0])},'A','{STATION}','{MARK}',{s(p[2])})"
                 for p in prod[i:i + 400]) + ";")
for (d, hs, at, code, q, lead) in defects:
    w(f"""INSERT dbo.PR_DefectDetail (ResultID, WoID, LotID, ProcessCode, DefectCode, Qty, DetectedAt, RegisteredBy, Disposition, StationCode, CreatedBy, CreatedTS)
SELECT TOP 1 ResultID, NULL, NULL, '{PROC}', {s(code)}, {q}, {s(at)}, {s(lead)}, 'SCRAP', '{STATION}', '{MARK}', {s(at)}
FROM dbo.PR_ProductionResult WHERE CreatedBy = '{MARK}' AND EntryNo = {s('U' + hs.strftime('%y%m%d%H') + '-INJ01')};""")

# 고장·비가동
fn = 0
for (d, t0, mins, kind, reason, text) in STOPS:
    a = datetime.combine(d, t0)
    b = a + timedelta(minutes=mins)
    if d not in DAYS or b > NOW:
        continue
    if kind == "FAIL":
        fn += 1
        w(f"""INSERT dbo.MNT_FailureRegister (FailureNumber, EquipID, FailureType, Symptom, Severity, Source, Status, ReportedBy, ReportedAt, ResolvedAt, CreatedBy, CreatedTS)
VALUES ({s(f'FR-UPH-{fn:03d}')}, '{EQUIP}', 'BREAKDOWN', {s(text)}, 'MAJOR', 'POP', 'CLOSED', 'W9001', {s(a)}, {s(b)}, '{MARK}', {s(a)});
INSERT dbo.PP_LineDowntimeLog (LineID, StartTS, EndTS, DurationMin, ReasonCode, CauseCode, Comment, LoggedBy, FailureID, CreatedBy, CreatedTS)
VALUES ('{LINE}', {s(a)}, {s(b)}, {mins}, '{reason}', NULL, {s(text)}, 'W9001', SCOPE_IDENTITY(), '{MARK}', {s(a)});""")
    else:
        w(f"""INSERT dbo.PP_LineDowntimeLog (LineID, StartTS, EndTS, DurationMin, ReasonCode, CauseCode, Comment, LoggedBy, FailureID, CreatedBy, CreatedTS)
VALUES ('{LINE}', {s(a)}, {s(b)}, {mins}, '{reason}', NULL, {s(text)}, 'W9001', NULL, '{MARK}', {s(a)});""")

# 몰드 교체
for (d, a, b, old, new, mins) in molds:
    w(f"""INSERT dbo.PR_MoldChange (EquipID, LineID, OldMoldID, NewMoldID, Reason, DowntimeMin, StartedAt, CompletedAt, ChangedBy, CreatedBy, CreatedTS)
VALUES ('{EQUIP}', '{LINE}', {s(old)}, {s(new)}, 'MODEL', {mins}, {s(a)}, {s(b)}, 'W9001', '{MARK}', {s(a)});""")

w("COMMIT;")
w(f"PRINT N'line uph demo: days {len(DAYS)}, attendance {len(att)}, results {len(prod)}, defects {len(defects)}, failures {fn}, mold changes {len(molds)}';")
import sys
sys.stdout.reconfigure(encoding="utf-8")
print("\n".join(out))
