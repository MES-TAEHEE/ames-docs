-- ══════════════════════════════════════════════════════════════════════
--  migrate_demand_plan_snapshot.sql  (12-02)
--  고객 주 계획(EOS SIS.EOS_GET_PLAN · SIS.EOS_GET_WEEKLY_PLAN) 이력 — PP_DemandPlan 은 받을 때마다 창을 덮어쓰므로
--  기준일·차수(PLAN_SEQ)마다 받은 계획을 그대로 남겨 "같은 주 수량이 기준일마다 어떻게 바뀌었나"를 본다(PP-001 「계획 이력」 탭).
--  1) PP_DemandPlanSnap    — 수집 1회 헤더(소스·기준일·차수 = 유일). 응답 원문 JSON 은 COMPRESS(gzip) 로 RawJson 에
--  2) PP_DemandPlanSnapRow — 품번 × 주 한 행(계획량·고객 기초재고 BASE_QTY). 추가만 하는 이력이라 클러스터형 컬럼스토어
--     (행 저장보다 대략 1/10 — 단, 행 그룹이 약 100만 행 차야 압축되고 그 전에는 델타 저장소(행 저장)에 있다)
--  FK 없음(규칙) — SnapRow.SnapID 정합성은 PpRepository.SaveDemandPlanSnapshot 이 한 트랜잭션으로 지킨다.
--  재실행 안전. 적용: sqlcmd -C -f 65001 -I -b -d <DB> -i dist\migrate_demand_plan_snapshot.sql
-- ══════════════════════════════════════════════════════════════════════
SET NOCOUNT ON;
SET XACT_ABORT ON;
GO

IF OBJECT_ID('dbo.PP_DemandPlanSnap', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.PP_DemandPlanSnap (
        SnapID      int           IDENTITY(1,1) NOT NULL,
        SourceKey   varchar(20)   COLLATE DATABASE_DEFAULT NOT NULL,   -- SW_DPSYNC_SOURCE 코드(GEO·SEMS)
        CustomerID  varchar(20)   COLLATE DATABASE_DEFAULT NOT NULL,
        PlanDate    date          NOT NULL,                             -- 기준일(요청한 IN_PLAN_DATE·IN_STD_DATE)
        PlanSeq     int           NOT NULL,                             -- 그날 계획 차수(PLAN_SEQ 최대값)
        ItemCount   int           NOT NULL,
        [RowCount]  int           NOT NULL,
        RawBytes    int           NULL,                                 -- 원문 글자 수(압축 전)
        RawJson     varbinary(max) NULL,                                -- COMPRESS(nvarchar 원문) — 읽을 때 CAST(DECOMPRESS(..) AS nvarchar(max))
        FetchedAt   datetime2(7)  NOT NULL,
        CreatedBy   varchar(20)   COLLATE DATABASE_DEFAULT NOT NULL,
        CreatedTS   datetime2(7)  NOT NULL CONSTRAINT DF_PP_DemandPlanSnap_CreatedTS DEFAULT (sysdatetime()),
        CONSTRAINT PK_PP_DemandPlanSnap PRIMARY KEY CLUSTERED (SnapID)
    );
    CREATE UNIQUE NONCLUSTERED INDEX UX_PP_DemandPlanSnap_Src_Date_Seq ON dbo.PP_DemandPlanSnap (SourceKey, PlanDate, PlanSeq);
    EXEC sys.sp_addextendedproperty @name = N'MS_Description',
        @value = N'고객 주 계획 이력 헤더(12-02) — 소스·기준일·차수마다 1행, 응답 원문 JSON 은 COMPRESS 로 보관',
        @level0type = N'SCHEMA', @level0name = N'dbo', @level1type = N'TABLE', @level1name = N'PP_DemandPlanSnap';
END
GO

IF OBJECT_ID('dbo.PP_DemandPlanSnapRow', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.PP_DemandPlanSnapRow (
        SnapID      int           NOT NULL,
        PlanDate    date          NOT NULL,                             -- 헤더 기준일(조회용 중복)
        VendorCode  varchar(20)   COLLATE DATABASE_DEFAULT NULL,
        ItemNo      varchar(20)   COLLATE DATABASE_DEFAULT NOT NULL,
        WeekNo      smallint      NOT NULL,                             -- 0 = 이번 주(기준일 ~ 일요일 남은 양)
        WeekStart   date          NOT NULL,                             -- 응답 WEEK_START_DATE(월요일)
        PlanQty     decimal(14,3) NOT NULL,
        BaseQty     decimal(14,3) NULL,                                 -- 응답 BASE_QTY(고객 기초재고)
        Unit        varchar(10)   COLLATE DATABASE_DEFAULT NULL,
        CreatedBy   varchar(20)   COLLATE DATABASE_DEFAULT NOT NULL,
        CreatedTS   datetime2(7)  NOT NULL CONSTRAINT DF_PP_DemandPlanSnapRow_CreatedTS DEFAULT (sysdatetime())
    );
    CREATE CLUSTERED COLUMNSTORE INDEX CCI_PP_DemandPlanSnapRow ON dbo.PP_DemandPlanSnapRow;
    EXEC sys.sp_addextendedproperty @name = N'MS_Description',
        @value = N'고객 주 계획 이력 행(12-02) — 품번 × 주, 추가만 하는 이력이라 클러스터형 컬럼스토어',
        @level0type = N'SCHEMA', @level0name = N'dbo', @level1type = N'TABLE', @level1name = N'PP_DemandPlanSnapRow';
END
GO

SELECT t.name AS TableName, i.type_desc AS IndexType
FROM sys.tables t JOIN sys.indexes i ON i.object_id = t.object_id AND i.index_id <= 1
WHERE t.name IN ('PP_DemandPlanSnap', 'PP_DemandPlanSnapRow');
GO
