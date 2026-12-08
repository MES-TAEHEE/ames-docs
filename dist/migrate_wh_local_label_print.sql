SET XACT_ABORT ON;
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
BEGIN TRANSACTION;

IF OBJECT_ID('dbo.WH_LocalLabelNumberSequence','U') IS NULL
    CREATE TABLE dbo.WH_LocalLabelNumberSequence(
        NumberDate date NOT NULL CONSTRAINT PK_WH_LocalLabelNumberSequence PRIMARY KEY,
        LastNumber int NOT NULL CONSTRAINT CK_WH_LocalLabelNumberSequence_LastNumber CHECK (LastNumber > 0)
    );

-- Keep the Korean name identical across sqlcmd input code pages.
DECLARE @ScreenName nvarchar(120) = NCHAR(0xB85C) + NCHAR(0xCEEC) + N' ' + NCHAR(0xB77C) + NCHAR(0xBCA8) + N' ' + NCHAR(0xC778) + NCHAR(0xC1C4);
DECLARE @InventoryScreen varchar(20);
SELECT @InventoryScreen=ScreenCode FROM dbo.SYS_Screen
WHERE ModuleCode='WEB' AND ProcessCode='WH' AND TRIM('/' FROM HRef)='wh/inventory';
IF @InventoryScreen IS NULL
    THROW 51847,'Register Warehouse Inventory before Local Label Print.',1;

IF EXISTS(SELECT 1 FROM dbo.SYS_Screen WITH(UPDLOCK,HOLDLOCK)
    WHERE (ScreenCode='WH-LOCAL-LABEL' OR (ModuleCode='WEB' AND TRIM('/' FROM HRef)='wh/local-label-print'))
    AND (ScreenCode<>'WH-LOCAL-LABEL' OR ModuleCode<>'WEB' OR ProcessCode<>'WH'
         OR COALESCE(TRIM('/' FROM HRef),'')<>'wh/local-label-print'))
    THROW 51847,'Local Label Print screen code or route is already in use.',1;

UPDATE dbo.SYS_Screen
SET LidLabel='WH-06',SortOrder=6
WHERE ModuleCode='WEB' AND ProcessCode='WH' AND TRIM('/' FROM HRef)='wh/log-history'
  AND (ISNULL(LidLabel,'')<>'WH-06' OR ISNULL(SortOrder,-1)<>6);

IF NOT EXISTS(SELECT 1 FROM dbo.SYS_Screen WITH(UPDLOCK,HOLDLOCK) WHERE ScreenCode='WH-LOCAL-LABEL')
BEGIN
    INSERT dbo.SYS_Screen(ScreenCode,ModuleCode,ProcessCode,ScreenName,ScreenNameEn,HRef,LidLabel,PermissionCriteria,SortOrder,IsVisible,CreatedBy)
    VALUES('WH-LOCAL-LABEL','WEB','WH',@ScreenName,N'Local Label Print','wh/local-label-print','WH-05','R__',5,1,'local-label-print');

    INSERT dbo.SYS_RolePermission(RoleID,RoleName,ModuleCode,ProcessCode,ScreenCode,PermissionLevel,IsSystemRole,EffectiveTS,CreatedBy)
    SELECT DISTINCT RoleID,RoleName,'WEB','WH','WH-LOCAL-LABEL','RXX',IsSystemRole,SYSDATETIME(),'local-label-print'
    FROM dbo.SYS_RolePermission
    WHERE ModuleCode='WEB' AND ScreenCode=@InventoryScreen AND PermissionLevel LIKE '%R%';
END;

UPDATE dbo.SYS_Screen SET ScreenName=@ScreenName
WHERE ScreenCode='WH-LOCAL-LABEL' AND ScreenName<>@ScreenName;

COMMIT TRANSACTION;
