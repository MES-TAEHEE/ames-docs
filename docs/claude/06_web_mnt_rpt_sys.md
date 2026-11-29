# AMES.Web MNT·RPT·SYS 화면

> `CLAUDE.md` 에서 분리한 상세 문서입니다(원문 그대로, 11-18 토큰 절감 정리). 필요한 주제만 `grep -rn 키워드 docs/claude/` 로 찾아 해당 줄 범위만 읽으세요.

#### MNT (설비보전) — 10화면
`Dashboard` / `EquipmentCard` / `WorkOrder` / `EquipPmSchedule`(MNT-005, PM_CLASS=EQUIP) / `MaintPmSchedule`(MNT-010, PM_CLASS=MAINT — 둘 다 `PmScheduleBoard` 공유, 테이블 `MNT_PMSchedule` 공용) / `Downtime`
`Failure` / `Mold` / `OeeAnalysis` / `SpareParts`

#### RPT (보고서) — 9화면
`Dashboard` / `DailyProduction` / `DefectPareto` / `DailyShipment` / `OnTime`
`Inventory` / `EquipmentOee` / `MonthlyKpi` / `ScheduleAdherence`

`rpt/dashboard`는 기존 보고서 8종의 조회 메서드를 재사용하며, 해당 보고서의 읽기 권한이 있는 위젯만 조회·표시한다. 큰 추이 차트·작은 KPI·세로 분포 목록을 혼합 배치하며, 그래프 또는 오른쪽 화살표로 상세 보고서에 이동한다. 배치 편집 시 카드는 커서를 연속적으로 따라가고 놓을 위치는 12열 격자에 별도로 표시한다. 충돌 밀어내기·최소 크기·키보드 조절·Esc 취소를 지원하며 배치는 현재 브라우저의 계정별 `localStorage`에 저장한다. 작은 화면은 세로 목록으로 표시하며 데스크톱 배치를 덮어쓰지 않는다.

대시보드는 기존 Report Center의 ScreenID·ScreenCode(`RPT-009`)·역할 권한을 유지한다. `migrate_rpt_dashboard.sql`은 경로·이름·메뉴 순서·표시 번호만 변경하고 Report Builder 메뉴를 숨긴다. 화면 표시 번호는 대시보드부터 RPT-001~009이며 권한 식별자와 구분한다. 이전 `report-center`·`report-builder` 주소는 대시보드로 이동한다. 수량 단위가 섞이지 않도록 출하는 건수, 재고 분포는 LOT 수로 요약한다.

#### SYS (시스템) — 8화면
`Users` / `Rbac` / `Audit` / `Health` / `Notifications`
`Config` / `Interfaces` / `Calendar`

**SYS-001 사용자 관리는 탭 3개다**(11-10 사용자 요청): 「웹 사용자」(종전 화면) · 「현장 작업자」(MD-032 `Md/Fd/Workers.razor` 를 `Embedded="true"` 로 그대로 넣음) · 「외부 사용자」(`Scm/PortalUsers.razor`, 같은 방식). 두 탭은 그 화면의 읽기 권한(`md/fd/workers`·`scm/portal-users`)이 있을 때만 보이고 수정·등록도 그 화면의 권한을 따른다. 원래 메뉴(MD-032·외부 사용자 관리)는 그대로 있다 — `Embedded` 는 화면 제목·머리글만 빼고, 외부 사용자 화면은 권한이 없을 때 `/unauthorized` 로 보내지 않는다.

---
