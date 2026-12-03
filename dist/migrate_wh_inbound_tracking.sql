SET XACT_ABORT ON;
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
BEGIN TRANSACTION;

IF COL_LENGTH('dbo.SCM_DeliveryNote','ArrivedAt') IS NULL
    ALTER TABLE dbo.SCM_DeliveryNote ADD ArrivedAt datetime2(7) NULL;
IF COL_LENGTH('dbo.SCM_DeliveryNote','ArrivedBy') IS NULL
    ALTER TABLE dbo.SCM_DeliveryNote ADD ArrivedBy varchar(20) COLLATE DATABASE_DEFAULT NULL;
IF COL_LENGTH('dbo.SCM_DeliveryNote','ReceiptConfirmedAt') IS NULL
    ALTER TABLE dbo.SCM_DeliveryNote ADD ReceiptConfirmedAt datetime2(7) NULL;
IF COL_LENGTH('dbo.SCM_DeliveryNote','ReceiptConfirmedBy') IS NULL
    ALTER TABLE dbo.SCM_DeliveryNote ADD ReceiptConfirmedBy varchar(20) COLLATE DATABASE_DEFAULT NULL;
IF COL_LENGTH('dbo.SCM_DeliveryNote','ConfirmedReceiptVersion') IS NULL
    ALTER TABLE dbo.SCM_DeliveryNote ADD ConfirmedReceiptVersion bigint NULL;

DECLARE @SourceScreen varchar(20);
SELECT @SourceScreen=ScreenCode FROM dbo.SYS_Screen
WHERE ModuleCode='WEB' AND ProcessCode='WH' AND TRIM('/' FROM HRef)='wh/picking-orders';
IF @SourceScreen IS NULL
    THROW 51846,'Register the Warehouse Picking Orders screen before Inbound Tracking.',1;

IF EXISTS(SELECT 1 FROM dbo.SYS_Screen WITH(UPDLOCK,HOLDLOCK)
    WHERE (ScreenCode='WH-RECEIPT' OR (ModuleCode='WEB' AND TRIM('/' FROM HRef)='wh/inbound-tracking'))
    AND (ScreenCode<>'WH-RECEIPT' OR ModuleCode<>'WEB' OR ProcessCode<>'WH' OR COALESCE(TRIM('/' FROM HRef),'')<>'wh/inbound-tracking'))
    THROW 51846,'Inbound Tracking screen code or route is already in use.',1;

IF NOT EXISTS(SELECT 1 FROM dbo.SYS_Screen WITH(UPDLOCK,HOLDLOCK) WHERE ScreenCode='WH-RECEIPT')
BEGIN
    INSERT dbo.SYS_Screen(ScreenCode,ModuleCode,ProcessCode,ScreenName,ScreenNameEn,HRef,LidLabel,PermissionCriteria,SortOrder,IsVisible,CreatedBy)
    VALUES('WH-RECEIPT','WEB','WH',N'입고 추적',N'Inbound Tracking','wh/inbound-tracking','WH-04','REX',4,1,'inbound-tracking');

    INSERT dbo.SYS_RolePermission(RoleID,RoleName,ModuleCode,ProcessCode,ScreenCode,PermissionLevel,IsSystemRole,EffectiveTS,CreatedBy)
    SELECT DISTINCT RoleID,RoleName,'WEB','WH','WH-RECEIPT',
        CASE WHEN PermissionLevel LIKE '%E%' THEN 'REX' ELSE 'R_X' END,
        IsSystemRole,SYSDATETIME(),'inbound-tracking'
    FROM dbo.SYS_RolePermission
    WHERE ModuleCode='WEB' AND ScreenCode=@SourceScreen AND PermissionLevel LIKE '%R%';
END;

UPDATE dbo.SYS_Screen
SET LidLabel='WH-04',SortOrder=4
WHERE ModuleCode='WEB' AND ProcessCode='WH' AND ScreenCode='WH-RECEIPT'
    AND (ISNULL(LidLabel,'')<>'WH-04' OR ISNULL(SortOrder,-1)<>4);

UPDATE dbo.SYS_Screen
SET LidLabel='WH-05',SortOrder=5
WHERE ModuleCode='WEB' AND ProcessCode='WH' AND TRIM('/' FROM HRef)='wh/log-history'
    AND (ISNULL(LidLabel,'')<>'WH-05' OR ISNULL(SortOrder,-1)<>5);

COMMIT TRANSACTION;
