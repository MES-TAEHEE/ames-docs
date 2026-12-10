#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
seed_hr_test_prod.py  (12-08) 인력(MD-036·037·038·039 인력 쪽) 확인용 TEST 샘플 — 운영에 넣었다가 지울 수 있다.

· 인력 테이블 5개(MD_LaborPosition · MD_LaborRequirement · MD_Worker · HR_HirePlan · HR_Attendance)와
  MD-038 배치도 영역(MD_MapZone, 12-09 추가 — CreatedBy 'TEST-HR', 이미 있는 스테이션 영역은 건드리지 않음)만 건드린다.
  생산 실적·불량·고장·몰드 교체·라인·설비 기준정보는 넣지 않는다(다른 화면 집계에 섞이지 않는다).
· 모든 행은 CreatedBy 'TEST-HR', 작업자 사번 'TEST-xxxx'·이름 'TEST …', 포지션 ID 'TEST-…'·이름 'TEST …'.
· 지우기는 그 표식(CreatedBy 'TEST-HR' · 사번 'TEST-%' · 포지션 'TEST-%')에 걸린 행만 — 실제 인원·포지션·투입은 건드리지 않는다.
  (포지션·필요 인원은 실제 라인 INJ-02~04 에 붙지만 이름이 TEST 라 구분된다. 라인별 필요 인원 합계에는 합쳐져 보인다.)

사용:
  python tools/seed_hr_test_prod.py            > add.sql     # 넣기(다시 돌리면 TEST 행을 지우고 새로 넣음)
  python tools/seed_hr_test_prod.py --zones    > zones.sql   # 배치도 영역만 다시 넣기(인력 TEST 행은 그대로)
  python tools/seed_hr_test_prod.py --clean    > clean.sql   # 지우기만(배치도 영역 포함)
  sqlcmd -S <서버> -U <계정> -d AMES -C -f 65001 -I -b -i add.sql     (비밀번호는 SQLCMDPASSWORD)
두 SQL 모두 처음에 대상 서버·DB 를 출력하고, 마지막에 TEST 행 수를 보여 준다(지운 뒤는 전부 0).
"""
import random
import sys
from datetime import date, datetime, time, timedelta

MARK = "TEST-HR"
START = date(2026, 10, 1)
NOW = datetime.now().replace(second=0, microsecond=0)
TODAY = NOW.date()
PROC = "INJ"
POSNAME = {"OP": ("TEST 사출기 운전", "TEST Press Operator", 1), "TRIM": ("TEST 후가공·트리밍", "TEST Trimming", 2), "PACK": ("TEST 검사·적재", "TEST Inspection & Packing", 3)}

LINES = [
    dict(line="LINE-INJ-02", no="02", station="ST-INJ-02", seed=1, workers=[
        ("TEST-0201", "TEST Olivia Grant", "OP", START, None), ("TEST-0202", "TEST Ethan Wells", "TRIM", START, None),
        ("TEST-0203", "TEST Sophia Lane", "PACK", START, None)]),
    dict(line="LINE-INJ-03", no="03", station="ST-INJ-03", seed=2, workers=[
        ("TEST-0301", "TEST Noah Fisher", "OP", START, None), ("TEST-0302", "TEST Ava Mitchell", "TRIM", START, date(2026, 10, 26)),
        ("TEST-0303", "TEST Liam Ford", "PACK", START, None), ("TEST-0304", "TEST Mia Hayes", "TRIM", date(2026, 11, 2), None)]),
    dict(line="LINE-INJ-04", no="04", station="ST-INJ-04", seed=3, workers=[
        ("TEST-0401", "TEST Lucas Hart", "OP", START, None), ("TEST-0402", "TEST Emma Cruz", "PACK", START, None)]),
]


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


def workdays():
    d = START
    while d <= TODAY:
        if d.weekday() < 5:
            yield d
        d += timedelta(days=1)


DAYS = list(workdays())
CLEAN = "--clean" in sys.argv
ZONES_ONLY = "--zones" in sys.argv

# MD-038 배치도 맵 영역 — seed_hr_labor_demo.py 와 같은 좌표(배치도 eos-layout-10292026, 이미지 대비 %)
W_PX, H_PX = 1849, 1988
def zone(st, label, x0, x1, yc, h):
    return (st, label, round(x0 / W_PX * 100, 4), round((yc - h / 2) / H_PX * 100, 4), round((x1 - x0) / W_PX * 100, 4), round(h / H_PX * 100, 4))
ZONES = [zone(f"ST-INJ-0{i}", f"INJ #{i}", 1290, 1440, yc, h)
         for i, (yc, h) in enumerate([(460, 70), (537, 70), (653, 80), (735, 70), (890, 50), (945, 36), (985, 36), (1022, 36), (1060, 36)], 1)]
ZONES += [zone(f"ST-IMG-0{n}", f"IMG L{n}", 745, 1015, yc, 100) for n, yc in enumerate([547, 655, 772, 903, 1033], 1)]
ZONES += [zone("ST-PNT-01", "3COAT", 570, 1000, 1285, 290), zone("ST-PNT-02", "2COAT", 570, 1000, 1512, 150)]
out = []
w = out.append
w("SET NOCOUNT ON; SET XACT_ABORT ON;")
w("PRINT N'대상: ' + @@SERVERNAME + N' / ' + DB_NAME();")
w("BEGIN TRAN;")
w(f"""DELETE dbo.MD_MapZone WHERE CreatedBy = '{MARK}' AND Layer = 'LABOR' AND TargetType = 'STATION';""")
if ZONES_ONLY:
    pass
else:
  w(f"""DELETE dbo.HR_Attendance WHERE CreatedBy = '{MARK}' OR PositionID LIKE 'TEST-%' OR WorkerID IN (SELECT WorkerID FROM dbo.MD_Worker WHERE CreatedBy = '{MARK}' AND EmployeeNo LIKE 'TEST-%');
DELETE dbo.HR_HirePlan WHERE CreatedBy = '{MARK}' OR PositionID LIKE 'TEST-%';
DELETE dbo.MD_LaborRequirement WHERE CreatedBy = '{MARK}' AND PositionID LIKE 'TEST-%';
DELETE dbo.MD_LaborPosition WHERE CreatedBy = '{MARK}' AND PositionID LIKE 'TEST-%';
DELETE dbo.MD_Worker WHERE CreatedBy = '{MARK}' AND EmployeeNo LIKE 'TEST-%';""")

if not CLEAN and not ZONES_ONLY:
    ts0 = datetime(2026, 9, 20, 9, 0)
    for cfg in LINES:
        LINE, STATION, NO, WORKERS = cfg["line"], cfg["station"], cfg["no"], cfg["workers"]
        rnd = random.Random(cfg["seed"])
        codes = sorted({x[2] for x in WORKERS}, key=lambda c: POSNAME[c][2])
        POS = [(f"TEST-I{NO}-{c}",) + POSNAME[c] for c in codes]
        w("INSERT dbo.MD_LaborPosition (PositionID, ProcessCode, PositionName, PositionNameEn, LineID, StationCode, LeaderFlag, SortOrder, ActiveFlag, CreatedBy, CreatedTS) VALUES")
        w(",\n".join(f"({s(p[0])},'{PROC}',{s(p[1])},{s(p[2])},'{LINE}','{STATION}',0,{900 + int(NO) * 10 + p[3]},1,'{MARK}',{s(ts0)})" for p in POS) + ";")
        w("INSERT dbo.MD_LaborRequirement (PositionID, ShiftCode, EffectiveFrom, ReqHeadcount, Note, CreatedBy, CreatedTS) VALUES")
        w(",\n".join(f"({s(p[0])},'A','2026-10-01',1,N'TEST 샘플',{s(MARK)},{s(ts0)})" for p in POS) + ";")
        w("INSERT dbo.MD_Worker (EmployeeNo, EmployeeName, PinHash, ActiveFlag, HireDate, ProcessCode, DefaultShift, CreatedBy, CreatedTS) VALUES")
        w(",\n".join(f"({s(x[0])},{s(x[1])},NULL,{0 if x[4] else 1},{s(x[3])},'{PROC}','A','{MARK}',{s(datetime.combine(x[3] - timedelta(days=7), time(9)))})" for x in WORKERS) + ";")
        w("INSERT dbo.HR_HirePlan (PlanType, PositionID, ShiftCode, FromShiftCode, PlannedDate, CandidateName, WorkerID, Status, Note, CreatedBy, CreatedTS)")
        w(f"SELECT 'HIRE', v.P, 'A', NULL, v.D, v.C, k.WorkerID, 'FILLED', v.N, '{MARK}', DATEADD(day, -14, CAST(v.D AS datetime2)) FROM (VALUES")
        w(",\n".join(f"({s(f'TEST-I{NO}-{x[2]}')},{s(x[3])},{s(x[1])},{s(x[0])},{s('TEST 샘플 — 신규' if x[3] == START else 'TEST 샘플 — 결원 충원')})" for x in WORKERS if x[4] is None))
        w(") v(P, D, C, No, N) JOIN dbo.MD_Worker k ON k.EmployeeNo = v.No;")
        att = []
        for d in DAYS:
            for x in WORKERS:
                if not (x[3] <= d and (x[4] is None or d <= x[4])):
                    continue
                tin = datetime.combine(d, time(7, 20)) + timedelta(minutes=rnd.randint(0, 12))
                tout = datetime.combine(d, time(16, 30)) + timedelta(minutes=rnd.randint(0, 10))
                if tin > NOW:
                    continue
                att.append((x[0], d, f"TEST-I{NO}-{x[2]}", tin, tout if tout <= NOW else None))
        for i in range(0, len(att), 400):
            w("INSERT dbo.HR_Attendance (WorkerID, WorkDate, ShiftCode, PositionID, InTS, OutTS, BreakMin, Source, AutoCloseFlag, TerminalID, Note, CreatedBy, CreatedTS)")
            w(f"SELECT k.WorkerID, v.WD, 'A', v.P, v.I, v.O, 30, 'BADGE', 0, '{STATION}', NULL, '{MARK}', v.I FROM (VALUES")
            w(",\n".join(f"({s(a[0])},{s(a[1])},{s(a[2])},{s(a[3])},{s(a[4])})" for a in att[i:i + 400]))
            w(") v(No, WD, P, I, O) JOIN dbo.MD_Worker k ON k.EmployeeNo = v.No;")

if not CLEAN:
    w("INSERT dbo.MD_MapZone (Layer, ImageKey, TargetType, TargetKey, Label, X, Y, W, H, CreatedBy, CreatedTS)")
    w(f"SELECT 'LABOR', 'eos-layout-10292026', 'STATION', v.K, v.L, v.X, v.Y, v.W, v.H, '{MARK}', SYSDATETIME() FROM (VALUES")
    w(",\n".join(f"({s(z[0])},{s(z[1])},{z[2]},{z[3]},{z[4]},{z[5]})" for z in ZONES))
    w(") v(K, L, X, Y, W, H) WHERE EXISTS (SELECT 1 FROM dbo.MD_Station t WHERE t.StationCode = v.K)")
    w("  AND NOT EXISTS (SELECT 1 FROM dbo.MD_MapZone z WHERE z.Layer = 'LABOR' AND z.ImageKey = 'eos-layout-10292026' AND z.TargetType = 'STATION' AND z.TargetKey = v.K);")
w("COMMIT;")
w("""SELECT N'TEST 행 수' AS 항목,
 (SELECT COUNT(*) FROM dbo.MD_Worker WHERE CreatedBy = 'TEST-HR') AS 작업자,
 (SELECT COUNT(*) FROM dbo.MD_LaborPosition WHERE CreatedBy = 'TEST-HR') AS 포지션,
 (SELECT COUNT(*) FROM dbo.MD_LaborRequirement WHERE CreatedBy = 'TEST-HR') AS 필요인원,
 (SELECT COUNT(*) FROM dbo.HR_HirePlan WHERE CreatedBy = 'TEST-HR') AS 채용,
 (SELECT COUNT(*) FROM dbo.HR_Attendance WHERE CreatedBy = 'TEST-HR') AS 투입,
 (SELECT COUNT(*) FROM dbo.MD_MapZone WHERE CreatedBy = 'TEST-HR') AS 배치도영역;""")
sys.stdout.reconfigure(encoding="utf-8")
print("\n".join(out))
