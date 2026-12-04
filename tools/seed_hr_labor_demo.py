"""
인력 투입 관리(MD-036·037·038) 개발 샘플 데이터 생성기 — 로컬 AMES_DEV 전용, 운영 금지.

엑셀 「1125 Staffing Plan for EOS(Master) r3」의 INJ·IMG·PNT 포지션 구성을 바탕으로 2026-09-01 ~ 실행 시각까지
가동 램프업(도장 1교대 → 사출 2교대 → IMG 설치·2교대)을 흉내 낸다. 고정 시드라 몇 번을 돌려도 같은 데이터가 나온다
(오늘 날짜의 열린 투입만 실행 시각에 따라 달라진다).

  MD_LaborPosition    34  포지션(INJ 14 · IMG 12 · PNT 8) — 사출 호기 포지션은 그 라인·스테이션에 연결
  MD_LaborRequirement     포지션 × 교대 × 적용일 필요 인원(램프업 이력 + 12월·1월 예정)
  MD_Worker           W1001~  샘플 작업자(배지만 — PIN 없음)
  HR_HirePlan             채용 FILLED · 교대 전환 · 앞으로의 채용 PLANNED(이름 없는 채용 예정 포함) · 취소
  HR_Attendance           근무일별 체크인·체크아웃(지각·결근·휴가·잔업·토요 특근·플로터 이동·자동 마감·수기 입력)

다시 돌리면 앞서 넣은 샘플(사번 W1xxx·CreatedBy SEED-HR·샘플 포지션)을 지우고 새로 넣는다.
DB 이름이 AMES_DEV 가 아니면 아무것도 하지 않는다.

사용:  python tools/seed_hr_labor_demo.py > out.sql
       sqlcmd -S localhost -U ames_app -d AMES_DEV -C -f 65001 -I -b -i out.sql   (비밀번호는 SQLCMDPASSWORD)
"""
import random
import sys
from datetime import date, datetime, time, timedelta

SEED = 20261130
START = date(2026, 9, 1)
NOW = datetime.now().replace(second=0, microsecond=0)
if len(sys.argv) > 1:
    NOW = datetime.fromisoformat(sys.argv[1])
END = NOW.date()
HOLIDAYS = {date(2026, 9, 7), date(2026, 11, 26), date(2026, 11, 27)}   # SYS_PublicHoliday 사용 중인 날
SAT_OT = {date(2026, 11, 7): ["INJ"], date(2026, 11, 14): ["INJ"], date(2026, 11, 21): ["INJ", "IMG"]}
MARK = "SEED-HR"
SUPERVISOR = "S001"

rnd = random.Random(SEED)

# ── 포지션(엑셀 블록 순서) ─────────────────────────────────────────────
# (ID, 공정, 한글, 영문, 라인, 스테이션, 리더, 플로터)
POS = [
    ("INJ-TL", "INJ", "팀 리더", "Team Leader", None, None, 1, 0),
    ("INJ-RESIN", "INJ", "수지 교체", "Resin Changeover", None, None, 0, 0),
    ("INJ-MOLDCHG", "INJ", "금형 교체", "Mold Changeover", None, None, 0, 0),
    ("INJ-RACK", "INJ", "사출 랙 관리", "Injection Rack Control", None, None, 0, 0),
    ("INJ-01", "INJ", "1,800T(신규)", "1,800T (New)", "LINE-INJ-01", "ST-INJ-01", 0, 0),
    ("INJ-02", "INJ", "1,800T(서배너)", "1,800T (Savannah)", "LINE-INJ-02", "ST-INJ-02", 0, 0),
    ("INJ-03", "INJ", "1,800T(어번)", "1,800T (Auburn)", "LINE-INJ-03", "ST-INJ-03", 0, 0),
    ("INJ-04", "INJ", "1,400T(서배너)", "1,400T (Savannah)", "LINE-INJ-04", "ST-INJ-04", 0, 0),
    ("INJ-05", "INJ", "850T(서배너)", "850T (Savannah)", "LINE-INJ-05", "ST-INJ-05", 0, 0),
    ("INJ-06", "INJ", "650T(서배너) #1", "650T (Savannah) #1", "LINE-INJ-06", "ST-INJ-06", 0, 0),
    ("INJ-07", "INJ", "650T(서배너) #2", "650T (Savannah) #2", "LINE-INJ-07", "ST-INJ-07", 0, 0),
    ("INJ-08", "INJ", "450T(신규) #1", "450T (New) #1", "LINE-INJ-08", "ST-INJ-08", 0, 0),
    ("INJ-09", "INJ", "450T(신규) #2", "450T (New) #2", "LINE-INJ-09", "ST-INJ-09", 0, 0),
    ("INJ-FLOAT", "INJ", "플로터", "Floater", None, None, 0, 1),
    # IMG — 12-02 사용자 결정 「배치도가 정본: 설비 → POP = 스테이션, 스테이션마다 여러 명」 → 라인 작업은 라인(스테이션)별,
    # 반장·융착·금형·본딩·재단·랙·플로터는 공정 공통(지원)
    ("IMG-TL", "IMG", "팀 리더", "Team Leader", None, None, 1, 0),
    ("IMG-USW", "IMG", "초음파 융착", "Ultrasonic Welding", None, None, 0, 0),
    ("IMG-MOLDCHG", "IMG", "금형 교체", "Mold Changeover", None, None, 0, 0),
    ("IMG-BOND", "IMG", "본딩", "Bonding", None, None, 0, 0),
    ("IMG-CUT", "IMG", "원단 재단", "Material Cutting", None, None, 0, 0),
    ("IMG-RACK", "IMG", "랙 공급", "Rack Feeding", None, None, 0, 0),
    ("IMG-FLOAT", "IMG", "플로터", "Floater", None, None, 0, 1),
] + [
    (f"IMG-L{n}-{k}", "IMG", f"L{n} {ko}", f"L{n} {en}", f"LINE-IMG-0{n}", f"ST-IMG-0{n}", 0, 0)
    for n in range(1, 6)
    for k, ko, en in (("MOLD", "IMG 성형·스킨", "IMG Molding & Skin"), ("WRAP", "래핑", "Wrapping"), ("TRIM", "트리밍", "Trimming"))
] + [
    # 도장 — 라인 1 = 3COAT, 라인 2 = 2COAT(배치도 23·24). 로딩·검사·언로딩은 라인별, 나머지는 공통
    ("PNT-TL", "PNT", "팀 리더", "Team Leader", None, None, 1, 0),
    ("PNT-PRE", "PNT", "전처리", "Pre-treatment", None, None, 0, 0),
    ("PNT-BASE", "PNT", "베이스 도장", "Color Base", None, None, 0, 0),
    ("PNT-MIX", "PNT", "도료 조색", "Paint Mixing", None, None, 0, 0),
    ("PNT-RACK", "PNT", "랙 공급", "Rack Feeding", None, None, 0, 0),
] + [
    (f"PNT-L{n}-{k}", "PNT", f"{line} {ko}", f"{line} {en}", f"LINE-PNT-0{n}", f"ST-PNT-0{n}", 0, 0)
    for n, line in ((1, "3COAT"), (2, "2COAT"))
    for k, ko, en in (("LOAD", "로딩", "Loading"), ("INSP", "검사", "Inspection"), ("UNLOAD", "언로딩", "Unloading"))
]
PROC = {p[0]: p[1] for p in POS}
FLOATER = {p[0] for p in POS if p[7]}
LEADER = {p[0] for p in POS if p[6]}
STATION = {p[0]: p[5] for p in POS}
# 라인 연결이 없는 포지션이 체크인하는 POP(터미널) — 그 공정 POP 중 하나
TERM_POOL = {"INJ": ["ST-INJ-02", "ST-INJ-04", "ST-INJ-06"], "IMG": ["ST-IMG-01", "ST-IMG-02", "ST-IMG-03"],
             "PNT": ["ST-PNT-01", "ST-PNT-02"]}

D = date.fromisoformat

# ── 필요 인원 이력 (포지션, 교대, 적용일, 인원, 비고) ─────────────────────
REQ = []
def req(eff, shift, note, **counts):
    for pid, n in counts.items():
        REQ.append((pid.replace("_", "-"), shift, D(eff), n, note))

req("2026-09-01", "A", "도장 1교대 가동 — 초도 인원",
    PNT_TL=1, PNT_PRE=1, PNT_BASE=1, PNT_MIX=2, PNT_RACK=1, PNT_L1_LOAD=1, PNT_L1_INSP=1, PNT_L1_UNLOAD=1, PNT_L2_LOAD=1)
req("2026-10-05", "A", "도장 양산 물량 — 계획 인원",
    PNT_TL=2, PNT_PRE=2, PNT_L1_LOAD=2, PNT_L2_INSP=1, PNT_L2_UNLOAD=1)
req("2026-09-01", "A", "사출 1교대 가동(서배너·어번 이설 호기)",
    INJ_TL=1, INJ_RESIN=1, INJ_MOLDCHG=1, INJ_RACK=1, INJ_02=2, INJ_03=1, INJ_04=1, INJ_05=1, INJ_06=1, INJ_07=1, INJ_FLOAT=1)
req("2026-10-01", "A", "1,800T 신규 설치 완료", INJ_01=2)
req("2026-11-02", "A", "450T 신규 2대 가동", INJ_08=1, INJ_09=1)
req("2026-10-05", "B", "사출 2교대 전환",
    INJ_TL=1, INJ_MOLDCHG=1, INJ_RACK=1, INJ_02=2, INJ_03=1, INJ_04=1, INJ_05=1, INJ_06=1, INJ_07=1, INJ_FLOAT=1)
req("2026-11-02", "B", "1,800T 신규 2교대", INJ_01=2)
req("2026-12-07", "B", "450T 2교대·야간 수지 교체 — 예정", INJ_08=1, INJ_09=1, INJ_RESIN=1)
IMG_LINE = lambda lines, **k: {f"IMG_L{n}_{r}": v for n in lines for r, v in k.items()}
req("2026-10-12", "A", "IMG 설비 설치 — L1~L3 1교대 시작",
    IMG_TL=1, IMG_USW=1, IMG_MOLDCHG=1, IMG_BOND=1, IMG_CUT=2, IMG_RACK=1, IMG_FLOAT=1,
    **IMG_LINE((1, 2, 3), MOLD=1, WRAP=2, TRIM=1))
req("2026-11-02", "A", "IMG L4·L5 가동, 플로터 보강", IMG_FLOAT=2, **IMG_LINE((4, 5), MOLD=1, WRAP=2, TRIM=1))
req("2026-11-16", "B", "NQ5a·NX5a 양산 — IMG L1~L3 2교대",
    IMG_TL=1, IMG_USW=1, IMG_MOLDCHG=1, IMG_BOND=1, IMG_CUT=1, IMG_RACK=1, IMG_FLOAT=1,
    **IMG_LINE((1, 2, 3), MOLD=1, WRAP=2, TRIM=1))
req("2027-01-04", "B", "도장 2교대 — 예정",
    PNT_TL=1, PNT_PRE=1, PNT_BASE=1, PNT_MIX=1, PNT_RACK=1, PNT_L1_LOAD=1, PNT_L1_INSP=1, PNT_L1_UNLOAD=1, PNT_L2_LOAD=1)

# ── 이름 ───────────────────────────────────────────────────────────────
FIRST = ("James Michael Robert David William Joseph Christopher Anthony Marcus Darnell Tyrone Jamal DeShawn Brandon "
         "Justin Kevin Carlos Luis Jose Juan Miguel Jorge Alejandro Terrence Cedric Reginald Travis Cody Dustin "
         "Mary Patricia Jennifer Linda Ashley Jessica Tasha Keisha Latoya Brittany Amanda Maria Ana Rosa Guadalupe "
         "Yesenia Daniela Crystal Monique Tiffany Kimberly Shanice Ebony Destiny Alicia Veronica Leticia Courtney").split()
LAST = ("Smith Johnson Williams Brown Jones Davis Miller Wilson Moore Taylor Jackson White Harris Thomas Robinson "
        "Walker Green Hill Scott Mitchell Garcia Martinez Rodriguez Hernandez Lopez Gonzalez Perez Ramirez Torres "
        "Flores Bryant Grant Holmes Simmons Dixon Pierce Coleman Reyes Morales Ortiz Mendoza Ruiz Brooks Wright").split()
_used = set()
def new_name():
    while True:
        n = f"{rnd.choice(FIRST)} {rnd.choice(LAST)}"
        if n not in _used:
            _used.add(n)
            return n

# ── 작업자와 배치 이력 ─────────────────────────────────────────────────
# worker: no, name, hire, segments [(from, pos, shift)], absent_rate, pto
workers = []
plans = []   # (type, pos, shift, from_shift, date, candidate, worker_no or None, status, note)
_seq = [1000]

def hire(pos, shift, on, n=1, note=None):
    out = []
    for _ in range(n):
        _seq[0] += 1
        w = {"no": f"W{_seq[0]}", "name": new_name(), "hire": D(on), "seg": [(D(on), pos, shift)],
             "absent": 0.12 if rnd.random() < 0.06 else rnd.uniform(0.015, 0.045), "pto": set()}
        workers.append(w)
        plans.append(("HIRE", pos, shift, None, D(on), w["name"], w["no"], "FILLED", note))
        out.append(w)
    return out

def transfer(w, pos, shift, on, note):
    _, _, from_shift = w["seg"][-1]
    w["seg"].append((D(on), pos, shift))
    plans.append(("TRANSFER", pos, shift, from_shift, D(on), w["name"], w["no"], "FILLED", note))

def plan(kind, pos, shift, on, cand=None, status="PLANNED", note=None, from_shift=None):
    plans.append((kind, pos, shift, from_shift, D(on), cand, None, status, note))

# 도장 — 9/1 초도 10명, 10/5 증원 4명 + 10/12 1명(한 주 늦게)
for pid, n in dict(PNT_TL=1, PNT_PRE=1, PNT_BASE=1, PNT_MIX=2, PNT_RACK=1, PNT_L1_LOAD=1, PNT_L1_INSP=1, PNT_L1_UNLOAD=1,
                   PNT_L2_LOAD=1).items():
    hire(pid.replace("_", "-"), "A", "2026-09-01", n, "도장 초도 채용")
for pid, n in dict(PNT_TL=1, PNT_PRE=1, PNT_L1_LOAD=1, PNT_L2_INSP=1).items():
    hire(pid.replace("_", "-"), "A", "2026-10-05", n, "도장 증원")
hire("PNT-L2-UNLOAD", "A", "2026-10-12", 1, "도장 증원(입사 1주 지연)")

# 사출 A — 9/1 가동, 650T #2 는 9/14 입사(초반 2주 결원)
for pid, n in dict(INJ_TL=1, INJ_RESIN=1, INJ_MOLDCHG=1, INJ_RACK=1, INJ_02=2, INJ_03=1, INJ_04=1, INJ_05=1, INJ_06=1,
                   INJ_FLOAT=1).items():
    hire(pid.replace("_", "-"), "A", "2026-09-01", n, "사출 초도 채용")
hire("INJ-07", "A", "2026-09-14", 1, "650T #2 — 채용 지연")
# 야간 요원을 주간에 2주 교육 후 10/5 B 로 전환
trainees = (hire("INJ-02", "A", "2026-09-21", 2, "야간 요원 — 주간 교육 후 B 전환")
            + hire("INJ-04", "A", "2026-09-21", 1, "야간 요원 — 주간 교육 후 B 전환")
            + hire("INJ-MOLDCHG", "A", "2026-09-21", 1, "야간 요원 — 주간 교육 후 B 전환"))
for w in trainees:
    transfer(w, w["seg"][-1][1], "B", "2026-10-05", "사출 2교대 전환")
hire("INJ-01", "A", "2026-09-28", 2, "1,800T 신규 — 설치 시운전부터")
plan("HIRE", "INJ-TL", "B", "2026-10-05", "Raymond Castillo", "CANCELLED", "입사 포기 — 내부 승격으로 대체")
for pid, n in dict(INJ_TL=1, INJ_RACK=1, INJ_03=1, INJ_05=1, INJ_06=1, INJ_07=1, INJ_FLOAT=1).items():
    hire(pid.replace("_", "-"), "B", "2026-10-05", n, "사출 2교대 채용")
hire("INJ-01", "B", "2026-11-02", 1, "1,800T 신규 2교대")
plan("HIRE", "INJ-01", "B", "2026-12-07", "Andre Fulton", note="1,800T 신규 B 결원 1명 — 오퍼 수락")
hire("INJ-08", "A", "2026-10-26", 1, "450T 신규 — 설치 시운전부터")
hire("INJ-09", "A", "2026-10-26", 1, "450T 신규 — 설치 시운전부터")
plan("HIRE", "INJ-08", "B", "2026-12-07", "Victor Salazar", note="450T 2교대")
plan("HIRE", "INJ-09", "B", "2026-12-07", None, note="450T 2교대 — 채용 진행 중")
plan("HIRE", "INJ-RESIN", "B", "2026-12-07", None, note="야간 수지 교체 — 채용 진행 중")

# IMG A — 10/12 L1~L3 설치·가동. L3 래핑 1명은 입사 포기 → 10/19 대체 입사
for pid, n in dict(IMG_TL=1, IMG_USW=1, IMG_MOLDCHG=1, IMG_BOND=1, IMG_CUT=2, IMG_RACK=1, IMG_FLOAT=1,
                   IMG_L1_MOLD=1, IMG_L1_WRAP=2, IMG_L1_TRIM=1, IMG_L2_MOLD=1, IMG_L2_WRAP=2, IMG_L2_TRIM=1,
                   IMG_L3_MOLD=1, IMG_L3_WRAP=1, IMG_L3_TRIM=1).items():
    hire(pid.replace("_", "-"), "A", "2026-10-12", n, "IMG 초도 채용")
plan("HIRE", "IMG-L3-WRAP", "A", "2026-10-12", "Shayla Norris", "CANCELLED", "입사일 미출근")
hire("IMG-L3-WRAP", "A", "2026-10-19", 1, "L3 래핑 대체 채용")
# 11/2 L4·L5 가동 + 플로터 보강
for pid, n in dict(IMG_L4_MOLD=1, IMG_L4_WRAP=2, IMG_L4_TRIM=1, IMG_L5_MOLD=1, IMG_L5_WRAP=2, IMG_L5_TRIM=1, IMG_FLOAT=1).items():
    hire(pid.replace("_", "-"), "A", "2026-11-02", n, "IMG L4·L5 가동")
# IMG B 11/16 — 숙련자 4명 B 로 전환(주간은 11/2 입사자로 채움), 나머지 신규. L2·L3 래핑 1·L3 성형 1 결원
imgA = {}
for w in workers:
    if PROC[w["seg"][0][1]] == "IMG":
        imgA.setdefault(w["seg"][0][1], []).append(w)
movers = [imgA["IMG-L1-WRAP"][0], imgA["IMG-L2-WRAP"][0], imgA["IMG-CUT"][0], imgA["IMG-L1-MOLD"][0]]
for w in movers:
    transfer(w, w["seg"][-1][1], "B", "2026-11-16", "IMG 2교대 — 숙련자 야간 배치")
for pid in ("IMG-L1-WRAP", "IMG-L2-WRAP", "IMG-CUT", "IMG-L1-MOLD"):
    hire(pid, "A", "2026-11-02", 1, "B 전환 대비 주간 충원")
for pid, n in dict(IMG_TL=1, IMG_USW=1, IMG_MOLDCHG=1, IMG_BOND=1, IMG_RACK=1, IMG_FLOAT=1,
                   IMG_L1_TRIM=1, IMG_L1_WRAP=1, IMG_L2_MOLD=1, IMG_L2_TRIM=1, IMG_L3_TRIM=1, IMG_L3_WRAP=1).items():
    hire(pid.replace("_", "-"), "B", "2026-11-16", n, "IMG 2교대 채용")
plan("HIRE", "IMG-L2-WRAP", "B", "2026-12-07", "Kiara Bennett", note="L2 래핑 B 결원")
plan("HIRE", "IMG-L3-WRAP", "B", "2026-12-07", None, note="L3 래핑 B 결원 — 채용 진행 중")
plan("HIRE", "IMG-L3-MOLD", "B", "2026-12-07", "Hector Vargas", note="L3 성형 B 결원")

# 도장 B 2027-01-04 — 12월 채용(이름 없는 채용 예정 포함), 조색 1명은 A → B 전환하고 A 는 충원
for pid, n, cand in [("PNT-TL", 1, "Gregory Lane"), ("PNT-PRE", 1, None), ("PNT-L1-LOAD", 1, None), ("PNT-L2-LOAD", 1, None),
                     ("PNT-BASE", 1, "Danielle Price"), ("PNT-L1-INSP", 1, None), ("PNT-L1-UNLOAD", 1, None), ("PNT-RACK", 1, None)]:
    for i in range(n):
        plan("HIRE", pid, "B", "2026-12-14", cand if i == 0 else None, note="도장 2교대 준비 — 한 주 주간 교육")
plan("TRANSFER", "PNT-MIX", "B", "2027-01-04", next(w["name"] for w in workers if w["seg"][0][1] == "PNT-MIX"),
     note="숙련 조색원 야간 배치", from_shift="A")
plan("HIRE", "PNT-MIX", "A", "2026-12-21", None, note="조색 B 전환 충원")

# 휴가 블록 — 일부 작업자 1~3일 연속(10~11월)
for w in workers:
    if rnd.random() < 0.18:
        d0 = date(2026, 10, 1) + timedelta(days=rnd.randrange(0, 55))
        for k in range(rnd.randint(1, 3)):
            w["pto"].add(d0 + timedelta(days=k))

def assignment(w, d):
    cur = None
    for f, pos, sh in w["seg"]:
        if d >= f:
            cur = (pos, sh)
    return cur

def at(d, hh, mm):
    return datetime.combine(d, time(0)) + timedelta(hours=hh, minutes=mm)

# ── 투입 기록 ────────────────────────────────────────────────────────────
ATT = []   # dict rows
def add(w, pos, shift, wd, tin, tout, source="BADGE", created_by=None, created_ts=None, note=None,
        auto=False, mod_by=None, mod_ts=None, brk=0):
    pid = pos
    term = STATION[pid] or rnd.choice(TERM_POOL[PROC[pid]])
    ATT.append(dict(no=w["no"], wd=wd, shift=shift, pos=pid, tin=tin, tout=tout, brk=brk, src=source,
                    auto=auto, term=term if source == "BADGE" else None, note=note,
                    cby=created_by or w["no"], cts=created_ts or tin, mby=mod_by, mts=mod_ts))

d = START
while d <= END:
    sat = d.weekday() == 5
    workday = d.weekday() < 5 and d not in HOLIDAYS
    if workday or d in SAT_OT:
        crews = {}
        for w in workers:
            a = assignment(w, d)
            if not a:
                continue
            pos, sh = a
            if sat and (sh != "A" or PROC[pos] not in SAT_OT[d]):
                continue
            first_week = (d - w["hire"]).days < 7
            if d in w["pto"] or (not first_week and rnd.random() < w["absent"]):
                continue
            if sat and pos not in LEADER and rnd.random() < 0.4:   # 특근은 자원자만
                continue
            crews.setdefault((PROC[pos], sh), []).append((w, pos))
        # 결근 자리 — 같은 공정·교대에서 오늘 빈 포지션
        for (proc, sh), crew in crews.items():
            need = {}
            for w in workers:
                a = assignment(w, d)
                if a and a[1] == sh and PROC[a[0]] == proc and a[0] not in FLOATER and a[0] not in LEADER:
                    need[a[0]] = need.get(a[0], 0) + 1
            for _, pos in crew:
                if pos in need:
                    need[pos] -= 1
            holes = [p for p, n in need.items() for _ in range(max(n, 0))]
            for w, pos in crew:
                if sh == "A":
                    base_in = at(d, 7, 30)
                    tin = base_in - timedelta(minutes=rnd.randint(4, 25)) if rnd.random() > 0.05 else base_in + timedelta(minutes=rnd.randint(2, 22))
                    if sat:
                        end = at(d, 15, 30)
                    elif proc in ("INJ", "IMG") and d >= date(2026, 11, 2) and rnd.random() < 0.18:
                        end = at(d, 16, 30) + timedelta(minutes=rnd.choice([60, 90, 120]))   # 잔업
                    else:
                        end = at(d, 16, 30)
                    shift_end = at(d, 16, 30)
                else:
                    tin = at(d, 16, 30) - timedelta(minutes=rnd.randint(2, 22)) if rnd.random() > 0.05 else at(d, 16, 32) + timedelta(minutes=rnd.randint(0, 15))   # B 판정 창 1600-0200(로컬)
                    end = at(d, 25, 30)
                    shift_end = end
                tout = end + timedelta(minutes=rnd.randint(0, 12))
                if rnd.random() < 0.015:   # 조퇴
                    tout = at(d, 11 if sh == "A" else 21, 0) + timedelta(minutes=rnd.randint(0, 150))
                if tin > NOW:
                    continue
                open_now = tout > NOW
                segs = [(pos, tin, None if open_now else tout)]
                # 플로터 — 결원 자리로 이동(아침), 없으면 가끔 지원
                target = None
                if pos in FLOATER and holes:
                    target, mv = holes.pop(0), tin + timedelta(minutes=rnd.randint(25, 90))
                elif pos in FLOATER and rnd.random() < 0.25:
                    target = rnd.choice([p for p in PROC if PROC[p] == proc and p not in LEADER and p not in FLOATER])
                    mv = tin + timedelta(minutes=rnd.randint(150, 360))
                if target and mv < (segs[0][2] or NOW) and mv < NOW:
                    segs = [(pos, tin, mv), (target, mv, segs[0][2])]
                for i, (p, a_in, a_out) in enumerate(segs):
                    last = i == len(segs) - 1
                    r = rnd.random()
                    if last and a_out is not None and r < (0.04 if d >= date(2026, 11, 23) else 0.015):
                        # 체크아웃 누락 → 교대 끝 자동 마감. 지난주 것은 반장이 실제 시각으로 고쳤다
                        auto_out = max(shift_end, a_in + timedelta(minutes=1))
                        if d < date(2026, 11, 23):
                            fix_ts = at(d + timedelta(days=1), 8, rnd.randint(5, 50))
                            add(w, p, sh, d, a_in, a_out, mod_by=SUPERVISOR, mod_ts=fix_ts,
                                note="체크아웃 누락 — 반장 확인 후 수정")
                        else:
                            add(w, p, sh, d, a_in, auto_out, auto=True, mod_by="AUTO-CLOSE", mod_ts=auto_out)
                    elif i == 0 and a_out is not None and r > 0.993 and at(d + timedelta(days=1), 8, 0) < NOW:
                        # 배지 미지참 — 반장이 다음 날 아침 수기 입력
                        add(w, p, sh, d, a_in, a_out, source="WEB", created_by=SUPERVISOR,
                            created_ts=at(d + timedelta(days=1), 7, rnd.randint(40, 59)),
                            note="배지 미지참 — 반장 수기 입력", brk=30 if sh == "A" else 0)
                    else:
                        add(w, p, sh, d, a_in, a_out)
    d += timedelta(days=1)

# ── SQL ─────────────────────────────────────────────────────────────────
def s(v):
    if v is None:
        return "NULL"
    if isinstance(v, bool):
        return "1" if v else "0"
    if isinstance(v, int):
        return str(v)
    if isinstance(v, datetime):
        return f"'{v:%Y-%m-%dT%H:%M:%S}'"
    if isinstance(v, date):
        return f"'{v:%Y-%m-%d}'"
    t = str(v).replace("'", "''")
    return f"N'{t}'" if any(ord(c) > 127 for c in t) else f"'{t}'"

def batches(rows, n=400):
    for i in range(0, len(rows), n):
        yield rows[i:i + n]

out = []
w = out.append
w("-- 생성: tools/seed_hr_labor_demo.py  (로컬 AMES_DEV 전용 — 운영 금지)")
w("SET NOCOUNT ON;\nSET XACT_ABORT ON;")
w("IF DB_NAME() <> 'AMES_DEV' BEGIN RAISERROR(N'AMES_DEV 에만 넣는 샘플입니다', 16, 1); SET NOEXEC ON; END")
# 12-02 앞 판(공정 단위 IMG·도장 포지션)으로 넣은 로컬 샘플도 같이 지운다
LEGACY_POS = ["IMG-MOLD", "IMG-TRIM", "IMG-AWRAP", "IMG-CWRAP", "IMG-SKIN", "PNT-LOAD", "PNT-INSP", "PNT-UNLOAD"]
pos_ids = ",".join(s(x) for x in [p[0] for p in POS] + LEGACY_POS)
w("BEGIN TRANSACTION;")
w(f"""DELETE a FROM dbo.HR_Attendance a JOIN dbo.MD_Worker k ON k.WorkerID = a.WorkerID WHERE k.CreatedBy = '{MARK}';
DELETE dbo.HR_Attendance WHERE PositionID IN ({pos_ids});
DELETE dbo.HR_HirePlan WHERE CreatedBy = '{MARK}' OR PositionID IN ({pos_ids});
DELETE dbo.MD_LaborRequirement WHERE PositionID IN ({pos_ids});
DELETE dbo.MD_LaborPosition WHERE PositionID IN ({pos_ids});
DELETE dbo.MD_Worker WHERE CreatedBy = '{MARK}';""")

ts0 = datetime(2026, 8, 20, 9, 0)
w("INSERT dbo.MD_LaborPosition (PositionID, ProcessCode, PositionName, PositionNameEn, LineID, StationCode, LeaderFlag, SortOrder, ActiveFlag, CreatedBy, CreatedTS) VALUES")
w(",\n".join(f"({s(p[0])},{s(p[1])},{s(p[2])},{s(p[3])},{s(p[4])},{s(p[5])},{p[6]},{(i + 1) * 10},1,'{MARK}',{s(ts0)})"
             for i, p in enumerate(POS)) + ";")
w("INSERT dbo.MD_LaborRequirement (PositionID, ShiftCode, EffectiveFrom, ReqHeadcount, Note, CreatedBy, CreatedTS) VALUES")
w(",\n".join(f"({s(r[0])},{s(r[1])},{s(r[2])},{r[3]},{s(r[4])},'{MARK}',{s(datetime.combine(min(r[2], date(2026, 11, 20)) - timedelta(days=21), time(10)))})"
             for r in REQ) + ";")
for b in batches(workers):
    w("INSERT dbo.MD_Worker (EmployeeNo, EmployeeName, PinHash, ActiveFlag, HireDate, ProcessCode, DefaultShift, CreatedBy, CreatedTS) VALUES")
    w(",\n".join(f"({s(x['no'])},{s(x['name'])},NULL,1,{s(x['hire'])},{s(PROC[x['seg'][-1][1]])},{s(x['seg'][-1][2])},'{MARK}',{s(datetime.combine(x['hire'] - timedelta(days=7), time(9)))})"
                 for x in b) + ";")
w("INSERT dbo.HR_HirePlan (PlanType, PositionID, ShiftCode, FromShiftCode, PlannedDate, CandidateName, WorkerID, Status, Note, CreatedBy, CreatedTS)")
w("SELECT v.T, v.P, v.S, v.F, v.D, v.C, k.WorkerID, v.St, v.N, '" + MARK + "', DATEADD(day, -21, CAST(v.D AS datetime2)) FROM (VALUES")
w(",\n".join(f"({s(p[0])},{s(p[1])},{s(p[2])},{s(p[3])},{s(p[4])},{s(p[5])},{s(p[6])},{s(p[7])},{s(p[8])})" for p in plans))
w(") v(T, P, S, F, D, C, No, St, N) LEFT JOIN dbo.MD_Worker k ON k.EmployeeNo = v.No;")
for b in batches(ATT):
    w("INSERT dbo.HR_Attendance (WorkerID, WorkDate, ShiftCode, PositionID, InTS, OutTS, BreakMin, Source, AutoCloseFlag, TerminalID, Note, CreatedBy, CreatedTS, ModifiedBy, ModifiedTS)")
    w("SELECT k.WorkerID, v.WD, v.S, v.P, v.I, v.O, v.B, v.Src, v.A, v.T, v.N, v.CB, v.CT, v.MB, v.MT FROM (VALUES")
    w(",\n".join(f"({s(r['no'])},{s(r['wd'])},{s(r['shift'])},{s(r['pos'])},{s(r['tin'])},{s(r['tout'])},{r['brk']},{s(r['src'])},{s(r['auto'])},{s(r['term'])},{s(r['note'])},{s(r['cby'])},{s(r['cts'])},{s(r['mby'])},{s(r['mts'])})"
                 for r in b))
    w(") v(No, WD, S, P, I, O, B, Src, A, T, N, CB, CT, MB, MT) JOIN dbo.MD_Worker k ON k.EmployeeNo = v.No;")
# 12-02 MD-038 배치도 맵 — 배치도(eos-layout-10292026, 4800×5159) 의 POP 위치에 맞춘 스테이션 영역(이미지 대비 %).
# 사용자가 그린 영역이 있으면 건드리지 않는다(없을 때만 넣음). 배치도 사출 #10~#12 는 마스터에 스테이션이 없어 넣지 않는다.
W_PX, H_PX = 1849, 1988   # 화면 표시 크기 기준으로 잰 값
def zone(st, label, x0, x1, yc, h):
    return (st, label, round(x0 / W_PX * 100, 4), round((yc - h / 2) / H_PX * 100, 4), round((x1 - x0) / W_PX * 100, 4), round(h / H_PX * 100, 4))
ZONES = [zone(f"ST-INJ-0{i}", f"INJ #{i}", 1290, 1440, yc, h)
         for i, (yc, h) in enumerate([(460, 70), (537, 70), (653, 80), (735, 70), (890, 50), (945, 36), (985, 36), (1022, 36), (1060, 36)], 1)]
ZONES += [zone(f"ST-IMG-0{n}", f"IMG L{n}", 745, 1015, yc, 100) for n, yc in enumerate([547, 655, 772, 903, 1033], 1)]
ZONES += [zone("ST-PNT-01", "3COAT", 570, 1000, 1285, 290), zone("ST-PNT-02", "2COAT", 570, 1000, 1512, 150)]
w("IF OBJECT_ID('dbo.MD_MapZone','U') IS NOT NULL")
w("INSERT dbo.MD_MapZone (Layer, ImageKey, TargetType, TargetKey, Label, X, Y, W, H, CreatedBy, CreatedTS)")
w("SELECT 'LABOR', 'eos-layout-10292026', 'STATION', v.K, v.L, v.X, v.Y, v.W, v.H, '" + MARK + "', SYSDATETIME() FROM (VALUES")
w(",\n".join(f"({s(z[0])},{s(z[1])},{z[2]},{z[3]},{z[4]},{z[5]})" for z in ZONES))
w(") v(K, L, X, Y, W, H) WHERE EXISTS (SELECT 1 FROM dbo.MD_Station t WHERE t.StationCode = v.K)")
w("  AND NOT EXISTS (SELECT 1 FROM dbo.MD_MapZone z WHERE z.Layer = 'LABOR' AND z.ImageKey = 'eos-layout-10292026' AND z.TargetType = 'STATION' AND z.TargetKey = v.K);")
w("COMMIT;")
w(f"PRINT 'positions {len(POS)}, requirements {len(REQ)}, workers {len(workers)}, plans {len(plans)}, attendance {len(ATT)}';")
sys.stdout.reconfigure(encoding="utf-8")
print("\n".join(out))
