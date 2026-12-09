SET XACT_ABORT ON;
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
BEGIN TRANSACTION;

IF OBJECT_ID('dbo.WH_StockCountScan','U') IS NULL
BEGIN
    CREATE TABLE dbo.WH_StockCountScan(
        ScanID bigint IDENTITY PRIMARY KEY,
        LotNo nvarchar(50) COLLATE DATABASE_DEFAULT NOT NULL,
        PartNo varchar(50) COLLATE DATABASE_DEFAULT NOT NULL,
        LocationNo varchar(50) COLLATE DATABASE_DEFAULT NULL,
        Qty decimal(21,6) NOT NULL,
        ScannedAt datetime2(3) NOT NULL CONSTRAINT DF_WH_StockCountScan_Time DEFAULT SYSDATETIME(),
        ScannedBy varchar(50) COLLATE DATABASE_DEFAULT NOT NULL
    );
    CREATE INDEX IX_WH_StockCountScan_Lot ON dbo.WH_StockCountScan(LotNo,ScanID DESC)
        INCLUDE(ScannedAt,ScannedBy);
END;

DECLARE @Screens TABLE(ScreenCode varchar(20),ProcessCode varchar(10),Href varchar(100),
    LidLabel varchar(10),SortOrder int,ScreenName nvarchar(120),ScreenNameEn nvarchar(120));
INSERT @Screens VALUES
    ('WH-COUNT','WH','wh/stock-count','WH-02',2,N'자재 재고 실사',N'Material Stock Count'),
    ('FG-COUNT','FG','fg/stock-count','FG-02',2,N'완반제품 재고 실사',N'FG Stock Count');

IF EXISTS(SELECT 1 FROM dbo.SYS_Screen s WITH(UPDLOCK,HOLDLOCK) JOIN @Screens v
    ON s.ScreenCode=v.ScreenCode OR (s.ModuleCode='WEB' AND TRIM('/' FROM s.HRef)=v.Href)
    WHERE s.ScreenCode<>v.ScreenCode OR s.ProcessCode<>v.ProcessCode OR s.ModuleCode<>'WEB'
        OR ISNULL(TRIM('/' FROM s.HRef),'')<>v.Href)
    THROW 51849,'Stock Count screen code or route is already in use.',1;

DECLARE @Added TABLE(ScreenCode varchar(20) PRIMARY KEY);
INSERT dbo.SYS_Screen(ScreenCode,ModuleCode,ProcessCode,ScreenName,ScreenNameEn,HRef,LidLabel,PermissionCriteria,SortOrder,IsVisible,CreatedBy)
OUTPUT inserted.ScreenCode INTO @Added
SELECT v.ScreenCode,'WEB',v.ProcessCode,v.ScreenName,v.ScreenNameEn,v.Href,v.LidLabel,'REX',v.SortOrder,1,'stock-count'
FROM @Screens v
WHERE NOT EXISTS(SELECT 1 FROM dbo.SYS_Screen s WITH(UPDLOCK,HOLDLOCK) WHERE s.ScreenCode=v.ScreenCode);

INSERT dbo.SYS_RolePermission(RoleID,RoleName,ModuleCode,ProcessCode,ScreenCode,PermissionLevel,IsSystemRole,EffectiveTS,CreatedBy)
SELECT DISTINCT p.RoleID,p.RoleName,'WEB',v.ProcessCode,v.ScreenCode,
    CASE WHEN p.RoleID='ROLE-SYSADMIN' THEN 'REX' ELSE 'RXX' END,
    p.IsSystemRole,SYSDATETIME(),'stock-count'
FROM @Screens v JOIN @Added a ON a.ScreenCode=v.ScreenCode
JOIN dbo.SYS_Screen s ON s.ModuleCode='WEB' AND s.ProcessCode=v.ProcessCode
    AND TRIM('/' FROM s.HRef)=LOWER(v.ProcessCode)+'/inventory'
JOIN dbo.SYS_RolePermission p ON p.ModuleCode='WEB' AND p.ScreenCode=s.ScreenCode AND p.PermissionLevel LIKE '%R%';

UPDATE s SET LidLabel=v.LidLabel,SortOrder=v.SortOrder,IsVisible=1
FROM dbo.SYS_Screen s JOIN @Screens v ON v.ScreenCode=s.ScreenCode
WHERE ISNULL(s.LidLabel,'')<>v.LidLabel OR ISNULL(s.SortOrder,-1)<>v.SortOrder OR ISNULL(s.IsVisible,0)<>1;

UPDATE s SET LidLabel=v.LidLabel, SortOrder=v.SortOrder
FROM dbo.SYS_Screen s
JOIN (VALUES
    ('WH','wh/lot-tracking','WH-03',3),
    ('WH','wh/picking-orders','WH-04',4),
    ('WH','wh/inbound-tracking','WH-05',5),
    ('WH','wh/local-label-print','WH-06',6),
    ('WH','wh/log-history','WH-07',7),
    ('FG','fg/lot-tracking','FG-03',3),
    ('FG','fg/shipping-orders','FG-04',4),
    ('FG','fg/customer-returns','FG-05',5),
    ('FG','fg/history','FG-06',6)
) v(ProcessCode,Href,LidLabel,SortOrder)
    ON s.ProcessCode=v.ProcessCode AND TRIM('/' FROM s.HRef)=v.Href
WHERE s.ModuleCode='WEB' AND (ISNULL(s.LidLabel,'')<>v.LidLabel OR ISNULL(s.SortOrder,-1)<>v.SortOrder);

COMMIT TRANSACTION;
