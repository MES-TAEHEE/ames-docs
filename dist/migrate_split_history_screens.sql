-- Restore the existing FG history route with its original permission identity.
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
BEGIN TRANSACTION;

DECLARE @ScreenId int;
IF (
    SELECT COUNT(*) FROM dbo.SYS_Screen WITH(UPDLOCK,HOLDLOCK)
    WHERE ModuleCode='WEB' AND ProcessCode='FG' AND TRIM('/' FROM HRef)='fg/history'
) <> 1
    THROW 51846,'Expected the existing WEB FG History screen.',1;

SELECT @ScreenId=ScreenID
FROM dbo.SYS_Screen
WHERE ModuleCode='WEB' AND ProcessCode='FG' AND TRIM('/' FROM HRef)='fg/history';

UPDATE dbo.SYS_Screen
SET LidLabel='FG-06',SortOrder=6,IsVisible=1,ModifiedBy='history-split',ModifiedTS=SYSDATETIME()
WHERE ScreenID=@ScreenId AND EXISTS(SELECT LidLabel,SortOrder,IsVisible EXCEPT SELECT 'FG-06',6,CONVERT(bit,1));

COMMIT TRANSACTION;
