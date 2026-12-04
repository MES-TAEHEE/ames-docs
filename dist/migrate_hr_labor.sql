-- ════════════════════════════════════════════════════════════════════════
--  migrate_hr_labor.sql   (11-30) 로컬 AMES_DEV 만 적용 — 사용자 확인 후 운영 적용 예정, 스키마 파일 미반영(운영 적용 때 재생성)
--  현장 작업자 인력 투입 관리 1단계 (설계: docs/AMES_인력투입관리_설계_초안.md)
--
--  MD_LaborPosition    포지션(공정 내 직무) 마스터 — 엑셀 Process 열
--  MD_LaborRequirement 포지션 × 교대 필요 인원, 적용 시작일별 — 엑셀 G열(호기 증설로 바뀜)
--  HR_HirePlan         채용·교대 전환 계획, 1행 = 1명(채용 예정자는 사번 없음) — 엑셀 NEW HIRE·Transfers
--  HR_Attendance       투입 완료(실투입) — 작업자 본인이 POP 에서 배지로 체크인·아웃(자동), 웹은 권한자 보정
--                      1행 = 한 사람의 한 포지션 연속 구간. 한 사람은 열린 행 1개(필터 유니크 인덱스)
--  MD_Worker           + HireDate · TermDate · ProcessCode · DefaultShift
--
--  범위: 직접 생산(INJ·IMG·PNT). 간접 인원(품질·자재·보전·출하·청소)은 보류 — 컬럼은 막지 않는다.
--  시급·인건비 컬럼 없음(사용자 결정 11-30). 엑셀 F열(M/F/BOTH…)은 담지 않는다(우선 비움).
--  교대 코드 = WORK_SHIFT(A·B·C — 1~3교대 유동, 고정 2교대 가정 없음). 실투입의 교대·근무일은 체크인 시각으로
--  자동 판정(실적과 같은 ProdCalendar 규칙, 근무일 = 전기일 SYS_Config.DAY_CUTOFF_TIME 07:00).
--  규칙: 외래키 없음 · 재실행 안전 · 한글은 nvarchar · 감사 컬럼은 맨 뒤.
--  적용:  sqlcmd -S <서버> -d <DB> -f 65001 -I -b -i dist/migrate_hr_labor.sql
-- ════════════════════════════════════════════════════════════════════════
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
GO

IF OBJECT_ID('dbo.MD_LaborPosition','U') IS NULL
    CREATE TABLE dbo.MD_LaborPosition(
        PositionID     varchar(20)  COLLATE DATABASE_DEFAULT NOT NULL CONSTRAINT PK_MD_LaborPosition PRIMARY KEY,
        ProcessCode    varchar(10)  COLLATE DATABASE_DEFAULT NOT NULL,   -- PROCESS 코드(INJ·IMG·PNT …)
        PositionName   nvarchar(50) COLLATE DATABASE_DEFAULT NOT NULL,
        PositionNameEn nvarchar(50) COLLATE DATABASE_DEFAULT NULL,
        LineID         varchar(20)  COLLATE DATABASE_DEFAULT NULL,       -- POP 고정 위치 연계: 라인(MD_Line)
        StationCode    varchar(20)  COLLATE DATABASE_DEFAULT NULL,       -- POP 고정 위치 연계: 스테이션(MD_Station) — 이 자리에서 찍으면 이 포지션
        LeaderFlag     bit NOT NULL CONSTRAINT DF_MD_LaborPosition_Leader DEFAULT(0),
        SortOrder      int NOT NULL CONSTRAINT DF_MD_LaborPosition_Sort DEFAULT(0),
        ActiveFlag     bit NOT NULL CONSTRAINT DF_MD_LaborPosition_Active DEFAULT(1),
        CreatedBy      varchar(20)  COLLATE DATABASE_DEFAULT NOT NULL,
        CreatedTS      datetime2 NOT NULL CONSTRAINT DF_MD_LaborPosition_Created DEFAULT(SYSDATETIME()),
        ModifiedBy     varchar(20)  COLLATE DATABASE_DEFAULT NULL,
        ModifiedTS     datetime2 NULL
    );
GO

IF OBJECT_ID('dbo.MD_LaborRequirement','U') IS NULL
    CREATE TABLE dbo.MD_LaborRequirement(
        RequirementID  int IDENTITY(1,1) NOT NULL CONSTRAINT PK_MD_LaborRequirement PRIMARY KEY,
        PositionID     varchar(20)  COLLATE DATABASE_DEFAULT NOT NULL,
        ShiftCode      varchar(10)  COLLATE DATABASE_DEFAULT NOT NULL,   -- WORK_SHIFT
        EffectiveFrom  date NOT NULL,                                     -- 이 날부터 다음 행 전날까지 유효
        ReqHeadcount   int NOT NULL,
        Note           nvarchar(200) COLLATE DATABASE_DEFAULT NULL,       -- 운영계획(예 N'2호기 LQ2 시작')
        CreatedBy      varchar(20)  COLLATE DATABASE_DEFAULT NOT NULL,
        CreatedTS      datetime2 NOT NULL CONSTRAINT DF_MD_LaborRequirement_Created DEFAULT(SYSDATETIME()),
        ModifiedBy     varchar(20)  COLLATE DATABASE_DEFAULT NULL,
        ModifiedTS     datetime2 NULL,
        CONSTRAINT UQ_MD_LaborRequirement UNIQUE(PositionID, ShiftCode, EffectiveFrom),
        CONSTRAINT CK_MD_LaborRequirement_Hc CHECK(ReqHeadcount BETWEEN 0 AND 999)
    );
GO

IF OBJECT_ID('dbo.HR_HirePlan','U') IS NULL
    CREATE TABLE dbo.HR_HirePlan(
        PlanID          int IDENTITY(1,1) NOT NULL CONSTRAINT PK_HR_HirePlan PRIMARY KEY,
        PlanType        varchar(10)  COLLATE DATABASE_DEFAULT NOT NULL,  -- HIRE(신규) · TRANSFER(교대·포지션 전환)
        PositionID      varchar(20)  COLLATE DATABASE_DEFAULT NOT NULL,
        ShiftCode       varchar(10)  COLLATE DATABASE_DEFAULT NOT NULL,  -- 투입(전환 후) 교대
        FromShiftCode   varchar(10)  COLLATE DATABASE_DEFAULT NULL,      -- TRANSFER 의 전환 전 교대(같은 포지션)
        PlannedDate     date NOT NULL,                                    -- 투입 예정일
        CandidateName   nvarchar(50) COLLATE DATABASE_DEFAULT NULL,       -- 채용 예정자 이름(미정이면 NULL)
        WorkerID        int NULL,                                         -- 채용 확정·전환 대상 작업자
        Status          varchar(10)  COLLATE DATABASE_DEFAULT NOT NULL CONSTRAINT DF_HR_HirePlan_Status DEFAULT('PLANNED'),
        Note            nvarchar(200) COLLATE DATABASE_DEFAULT NULL,
        CreatedBy       varchar(20)  COLLATE DATABASE_DEFAULT NOT NULL,
        CreatedTS       datetime2 NOT NULL CONSTRAINT DF_HR_HirePlan_Created DEFAULT(SYSDATETIME()),
        ModifiedBy      varchar(20)  COLLATE DATABASE_DEFAULT NULL,
        ModifiedTS      datetime2 NULL,
        CONSTRAINT CK_HR_HirePlan_Type   CHECK(PlanType IN ('HIRE','TRANSFER')),
        CONSTRAINT CK_HR_HirePlan_Status CHECK(Status IN ('PLANNED','FILLED','CANCELLED'))
    );
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_HR_HirePlan_Date' AND object_id = OBJECT_ID('dbo.HR_HirePlan'))
    CREATE INDEX IX_HR_HirePlan_Date ON dbo.HR_HirePlan(PlannedDate, PositionID) INCLUDE(ShiftCode, Status);
GO

IF OBJECT_ID('dbo.HR_Attendance','U') IS NULL
    CREATE TABLE dbo.HR_Attendance(
        AttendanceID   int IDENTITY(1,1) NOT NULL CONSTRAINT PK_HR_Attendance PRIMARY KEY,
        WorkerID       int NOT NULL,
        WorkDate       date NOT NULL,                                     -- 전기일(07:00 경계) — InTS 로 자동 판정
        ShiftCode      varchar(10)  COLLATE DATABASE_DEFAULT NOT NULL,   -- WORK_SHIFT — InTS 로 자동 판정
        PositionID     varchar(20)  COLLATE DATABASE_DEFAULT NOT NULL,   -- 실제 투입 포지션(대체 투입 포함)
        InTS           datetime2 NOT NULL,
        OutTS          datetime2 NULL,                                    -- NULL = 작업 중
        BreakMin       int NULL,                                          -- NULL = 교대 기본 휴게
        Source         varchar(10)  COLLATE DATABASE_DEFAULT NOT NULL,   -- BADGE(POP 배지) · LOGIN(POP 로그인 자동 투입, 12-02) · WEB(보정)
        AutoCloseFlag  bit NOT NULL CONSTRAINT DF_HR_Attendance_AutoClose DEFAULT(0), -- 체크아웃 없이 교대 종료로 닫힘
        TerminalID     varchar(20)  COLLATE DATABASE_DEFAULT NULL,
        Note           nvarchar(200) COLLATE DATABASE_DEFAULT NULL,
        CreatedBy      varchar(20)  COLLATE DATABASE_DEFAULT NOT NULL,   -- 체크인한 본인 사번(웹 보정은 ModifiedBy)
        CreatedTS      datetime2 NOT NULL CONSTRAINT DF_HR_Attendance_Created DEFAULT(SYSDATETIME()),
        ModifiedBy     varchar(20)  COLLATE DATABASE_DEFAULT NULL,
        ModifiedTS     datetime2 NULL,
        CONSTRAINT CK_HR_Attendance_Source CHECK(Source IN ('BADGE','LOGIN','WEB')),
        CONSTRAINT CK_HR_Attendance_Range  CHECK(OutTS IS NULL OR OutTS > InTS)
    );
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_HR_Attendance_Date' AND object_id = OBJECT_ID('dbo.HR_Attendance'))
    CREATE INDEX IX_HR_Attendance_Date ON dbo.HR_Attendance(WorkDate, PositionID) INCLUDE(WorkerID, ShiftCode, InTS, OutTS, BreakMin);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_HR_Attendance_Worker' AND object_id = OBJECT_ID('dbo.HR_Attendance'))
    CREATE INDEX IX_HR_Attendance_Worker ON dbo.HR_Attendance(WorkerID, WorkDate) INCLUDE(InTS, OutTS);
-- 한 사람은 동시에 한 곳에만 투입 — 여러 명이 같은 단말에서 잇달아 찍어도 사람별로 독립, 같은 사람 중복 체크인만 막는다
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_HR_Attendance_Open' AND object_id = OBJECT_ID('dbo.HR_Attendance'))
    CREATE UNIQUE INDEX UX_HR_Attendance_Open ON dbo.HR_Attendance(WorkerID) WHERE OutTS IS NULL;
GO
-- 12-02 POP 로그인 = 자동 투입(Source LOGIN) — 11-30 판으로 만든 DB 는 검사 조건을 넓힌다(재실행 안전)
IF EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = 'CK_HR_Attendance_Source' AND definition NOT LIKE '%LOGIN%')
BEGIN
    ALTER TABLE dbo.HR_Attendance DROP CONSTRAINT CK_HR_Attendance_Source;
    ALTER TABLE dbo.HR_Attendance ADD CONSTRAINT CK_HR_Attendance_Source CHECK(Source IN ('BADGE','LOGIN','WEB'));
END
GO

-- MD_MapZone(12-02) — 배치도 위 영역(인력 맵: 스테이션 = POP). 좌표는 이미지 대비 %(줌·화면 크기 무관), ImageKey 로 도면 교체 대비.
-- FG-01 재고 맵은 당분간 SYS_Config FG_MAP 그대로(이관은 나중). Layer LABOR · TargetType STATION(TargetKey = MD_Station.StationCode)
IF OBJECT_ID('dbo.MD_MapZone','U') IS NULL
BEGIN
    CREATE TABLE dbo.MD_MapZone(
        ZoneID      int IDENTITY(1,1) NOT NULL CONSTRAINT PK_MD_MapZone PRIMARY KEY,
        Layer       varchar(20)  COLLATE DATABASE_DEFAULT NOT NULL,     -- LABOR
        ImageKey    varchar(80)  COLLATE DATABASE_DEFAULT NOT NULL,     -- 예 eos-layout-10292026
        TargetType  varchar(20)  COLLATE DATABASE_DEFAULT NOT NULL,     -- STATION
        TargetKey   varchar(30)  COLLATE DATABASE_DEFAULT NOT NULL,     -- StationCode
        Label       nvarchar(40) COLLATE DATABASE_DEFAULT NULL,         -- 비우면 스테이션 이름
        X           decimal(7,4) NOT NULL,
        Y           decimal(7,4) NOT NULL,
        W           decimal(7,4) NOT NULL,
        H           decimal(7,4) NOT NULL,
        CreatedBy   varchar(20)  COLLATE DATABASE_DEFAULT NOT NULL,
        CreatedTS   datetime2 NOT NULL CONSTRAINT DF_MD_MapZone_Created DEFAULT(SYSDATETIME()),
        ModifiedBy  varchar(20)  COLLATE DATABASE_DEFAULT NULL,
        ModifiedTS  datetime2 NULL,
        CONSTRAINT CK_MD_MapZone_Rect CHECK(X >= 0 AND Y >= 0 AND W > 0 AND H > 0 AND X + W <= 100 AND Y + H <= 100)
    );
    CREATE UNIQUE INDEX UX_MD_MapZone_Target ON dbo.MD_MapZone(Layer, ImageKey, TargetType, TargetKey);
    PRINT N'✓ MD_MapZone';
END
GO

-- MD_Worker 확장 — ALTER ADD 라 감사 컬럼 뒤로 간다: 적용 뒤 dist/migrate_audit_columns_last.sql 을 다시 돌린다.
IF COL_LENGTH('dbo.MD_Worker','HireDate') IS NULL     ALTER TABLE dbo.MD_Worker ADD HireDate date NULL;
IF COL_LENGTH('dbo.MD_Worker','TermDate') IS NULL     ALTER TABLE dbo.MD_Worker ADD TermDate date NULL;
IF COL_LENGTH('dbo.MD_Worker','ProcessCode') IS NULL  ALTER TABLE dbo.MD_Worker ADD ProcessCode varchar(10) COLLATE DATABASE_DEFAULT NULL;
IF COL_LENGTH('dbo.MD_Worker','DefaultShift') IS NULL ALTER TABLE dbo.MD_Worker ADD DefaultShift varchar(10) COLLATE DATABASE_DEFAULT NULL;
GO

-- ── 화면 등록: MD 아래 새 하위 그룹 「인력」(SUBPROCESS HR) + MD-036·MD-037 ─────────────
IF NOT EXISTS (SELECT 1 FROM dbo.MD_CodeItem WHERE GroupCode = 'SUBPROCESS' AND CodeValue = 'HR')
    INSERT dbo.MD_CodeItem (CodeID, GroupCode, CodeValue, CodeName, CodeNameEn, ParentCodeID, SortOrder, Attribute1, Attribute2, UseFlag, Description, CreatedBy, CreatedTS)
    VALUES ('SUBPROCESS_HR', 'SUBPROCESS', 'HR', N'인력', N'Manpower', NULL, 60, N'MD', NULL, 1, N'현장 인력 포지션·운영계획·투입', 'seed', SYSDATETIME());
GO
-- MD 는 SortOrder(모듈 안 순서) 하나로 그룹 순서까지 정한다 — 새 그룹은 MD 맨 뒤
IF NOT EXISTS (SELECT 1 FROM dbo.SYS_Screen WHERE ScreenCode = 'MD-036')
BEGIN
    DECLARE @after int = ISNULL((SELECT MAX(SortOrder) FROM dbo.SYS_Screen WHERE ProcessCode = 'MD'), 0);
    INSERT dbo.SYS_Screen (ScreenCode, ModuleCode, ProcessCode, SubProcessCode, ScreenName, ScreenNameEn, HRef, LidLabel,
                           PermissionCriteria, SortOrder, IsVisible, CreatedBy, CreatedTS)
    VALUES ('MD-036', 'WEB', 'MD', 'HR', N'인력 포지션 관리', N'Labor Position Master', 'md/hr/labor-position', 'MD-036',
            '__X', @after + 1, 1, 'seed', SYSDATETIME()),
           ('MD-037', 'WEB', 'MD', 'HR', N'인력 운영계획', N'Staffing Plan', 'md/hr/staffing-plan', 'MD-037',
            '__X', @after + 2, 1, 'seed', SYSDATETIME());
    PRINT N'✓ SYS_Screen MD-036 (md/hr/labor-position) · MD-037 (md/hr/staffing-plan)';
END
GO
-- MD-038 인력 투입 현황(2단계 — 투입 완료 조회·보정). 이미 MD-036·037 을 넣은 DB 에도 들어가도록 따로 검사한다
IF NOT EXISTS (SELECT 1 FROM dbo.SYS_Screen WHERE ScreenCode = 'MD-038')
BEGIN
    DECLARE @after2 int = ISNULL((SELECT MAX(SortOrder) FROM dbo.SYS_Screen WHERE ProcessCode = 'MD'), 0);
    INSERT dbo.SYS_Screen (ScreenCode, ModuleCode, ProcessCode, SubProcessCode, ScreenName, ScreenNameEn, HRef, LidLabel,
                           PermissionCriteria, SortOrder, IsVisible, CreatedBy, CreatedTS)
    VALUES ('MD-038', 'WEB', 'MD', 'HR', N'인력 투입 현황', N'Labor Attendance', 'md/hr/attendance', 'MD-038',
            '__X', @after2 + 1, 1, 'seed', SYSDATETIME());
    PRINT N'✓ SYS_Screen MD-038 (md/hr/attendance)';
END
GO
-- MD-039 라인 생산성(UPH) 분석(12-03) — 기간별 UPH·투입 인원·이벤트·안정화. 조회 전용 화면
IF NOT EXISTS (SELECT 1 FROM dbo.SYS_Screen WHERE ScreenCode = 'MD-039')
BEGIN
    DECLARE @after3 int = ISNULL((SELECT MAX(SortOrder) FROM dbo.SYS_Screen WHERE ProcessCode = 'MD'), 0);
    INSERT dbo.SYS_Screen (ScreenCode, ModuleCode, ProcessCode, SubProcessCode, ScreenName, ScreenNameEn, HRef, LidLabel,
                           PermissionCriteria, SortOrder, IsVisible, CreatedBy, CreatedTS)
    VALUES ('MD-039', 'WEB', 'MD', 'HR', N'라인 생산성(UPH) 분석', N'Line Productivity (UPH)', 'md/hr/line-uph', 'MD-039',
            '__X', @after3 + 1, 1, 'seed', SYSDATETIME());
    PRINT N'✓ SYS_Screen MD-039 (md/hr/line-uph)';
END
GO
-- Admin = 시스템 역할 고정 ID. 승인 기능이 없는 화면이라 REX. 다른 역할은 SYS-004 에서 부여(수정 = E 권한자만)
DECLARE @AdminRoleName varchar(40) = ISNULL((SELECT Name FROM dbo.AspNetRoles WHERE Id = N'ROLE-SYSADMIN'), 'System Administrator');
INSERT dbo.SYS_RolePermission (RoleID, RoleName, ModuleCode, ScreenCode, PermissionLevel, IsSystemRole, EffectiveTS, CreatedBy, CreatedTS)
SELECT N'ROLE-SYSADMIN', @AdminRoleName, 'WEB', s.ScreenCode, 'REX', 1, SYSDATETIME(), 'seed', SYSDATETIME()
FROM (VALUES ('MD-036'), ('MD-037'), ('MD-038'), ('MD-039')) s (ScreenCode)
WHERE NOT EXISTS (SELECT 1 FROM dbo.SYS_RolePermission p WHERE p.RoleID = N'ROLE-SYSADMIN' AND p.ScreenCode = s.ScreenCode);
GO
PRINT 'HR labor tables ready — run migrate_audit_columns_last.sql next';
GO
