-- Register LOT Tracking and update WH/FG display order without changing existing screen identities or grants.
SET XACT_ABORT ON;
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
BEGIN TRANSACTION;

DECLARE @Screens table(
    ScreenCode varchar(20), ProcessCode varchar(20), HRef varchar(200),
    LidLabel varchar(20), SortOrder int, InventoryHref varchar(200),
    ScreenName nvarchar(120), ScreenNameEn nvarchar(120)
);
INSERT @Screens VALUES
    ('WH-LOT','WH','wh/lot-tracking','WH-02',2,'wh/inventory',N'창고 LOT 추적',N'Warehouse LOT Tracking'),
    ('FG-LOT','FG','fg/lot-tracking','FG-02',2,'fg/inventory',N'완반제품 LOT 추적',N'FG Lot Tracking');

DECLARE @Shifted table(HRef varchar(200), ProcessCode varchar(20), LidLabel varchar(20), SortOrder int);
INSERT @Shifted VALUES
    ('wh/picking-orders','WH','WH-03',3),
    ('wh/log-history','WH','WH-04',4),
    ('fg/shipping-orders','FG','FG-03',3),
    ('fg/shipments','FG','FG-04',4),
    ('fg/customer-returns','FG','FG-05',5);

IF EXISTS (
    SELECT 1 FROM @Shifted V
    WHERE (SELECT COUNT(*) FROM dbo.SYS_Screen S WITH(UPDLOCK,HOLDLOCK)
           WHERE S.ModuleCode='WEB' AND S.ProcessCode=V.ProcessCode AND TRIM('/' FROM S.HRef)=V.HRef)<>1
)
    THROW 51842,'Expected one registered screen per WH/FG menu path. No changes made.',1;

IF EXISTS (
    SELECT 1 FROM @Screens V
    WHERE (SELECT COUNT(*) FROM dbo.SYS_Screen S
           WHERE S.ModuleCode='WEB' AND S.ProcessCode=V.ProcessCode AND TRIM('/' FROM S.HRef)=V.InventoryHref)<>1
)
    THROW 51842,'Register the WH and FG inventory screens before LOT Tracking.',1;

IF EXISTS (
    SELECT 1 FROM dbo.SYS_Screen S WITH(UPDLOCK,HOLDLOCK)
    JOIN @Screens V ON S.ScreenCode=V.ScreenCode OR (S.ModuleCode='WEB' AND TRIM('/' FROM S.HRef)=V.HRef)
    WHERE S.ScreenCode<>V.ScreenCode OR S.ModuleCode<>'WEB' OR S.ProcessCode<>V.ProcessCode
       OR COALESCE(TRIM('/' FROM S.HRef),'')<>V.HRef
)
    THROW 51842,'A LOT Tracking screen code or route is already in use.',1;

DECLARE @Inserted table(ScreenCode varchar(20));
INSERT dbo.SYS_Screen(ScreenCode,ModuleCode,ProcessCode,ScreenName,ScreenNameEn,HRef,LidLabel,PermissionCriteria,SortOrder,IsVisible,CreatedBy)
OUTPUT inserted.ScreenCode INTO @Inserted
SELECT V.ScreenCode,'WEB',V.ProcessCode,V.ScreenName,V.ScreenNameEn,V.HRef,V.LidLabel,'R__',V.SortOrder,1,'lot-tracking'
FROM @Screens V
WHERE NOT EXISTS(SELECT 1 FROM dbo.SYS_Screen S WITH(UPDLOCK,HOLDLOCK) WHERE S.ScreenCode=V.ScreenCode);

INSERT dbo.SYS_RolePermission(RoleID,RoleName,ModuleCode,ProcessCode,ScreenCode,PermissionLevel,IsSystemRole,EffectiveTS,CreatedBy)
SELECT DISTINCT P.RoleID,P.RoleName,'WEB',V.ProcessCode,V.ScreenCode,'RXX',P.IsSystemRole,SYSDATETIME(),'lot-tracking'
FROM @Screens V
JOIN @Inserted I ON I.ScreenCode=V.ScreenCode
JOIN dbo.SYS_Screen S ON S.ModuleCode='WEB' AND S.ProcessCode=V.ProcessCode AND TRIM('/' FROM S.HRef)=V.InventoryHref
JOIN dbo.SYS_RolePermission P ON P.ModuleCode=S.ModuleCode AND P.ScreenCode=S.ScreenCode
WHERE P.PermissionLevel LIKE '%R%';

UPDATE S
SET ScreenName=V.ScreenName,ScreenNameEn=V.ScreenNameEn,LidLabel=V.LidLabel,SortOrder=V.SortOrder,IsVisible=1,
    ModifiedBy='lot-tracking',ModifiedTS=SYSDATETIME()
FROM dbo.SYS_Screen S
JOIN @Screens V ON S.ScreenCode=V.ScreenCode AND S.ModuleCode='WEB'
WHERE EXISTS(SELECT S.ScreenName,S.ScreenNameEn,S.LidLabel,S.SortOrder,S.IsVisible
             EXCEPT SELECT V.ScreenName,V.ScreenNameEn,V.LidLabel,V.SortOrder,CONVERT(bit,1));

UPDATE S
SET LidLabel=V.LidLabel,SortOrder=V.SortOrder,ModifiedBy='lot-tracking',ModifiedTS=SYSDATETIME()
FROM dbo.SYS_Screen S JOIN @Shifted V ON S.ModuleCode='WEB' AND S.ProcessCode=V.ProcessCode AND TRIM('/' FROM S.HRef)=V.HRef
WHERE EXISTS(SELECT S.LidLabel,S.SortOrder EXCEPT SELECT V.LidLabel,V.SortOrder);

UPDATE dbo.SYS_Screen
SET LidLabel=CASE WHEN TRIM('/' FROM HRef)='fg/history' THEN 'FG-HISTORY' ELSE 'FG-03' END,
    SortOrder=99,ModifiedBy='lot-tracking',ModifiedTS=SYSDATETIME()
WHERE ModuleCode='WEB' AND ProcessCode='FG' AND IsVisible=0
  AND TRIM('/' FROM HRef) IN('fg/history','fg/shipment-plan')
  AND EXISTS(SELECT LidLabel,SortOrder
             EXCEPT SELECT CASE WHEN TRIM('/' FROM HRef)='fg/history' THEN 'FG-HISTORY' ELSE 'FG-03' END,99);

COMMIT TRANSACTION;
