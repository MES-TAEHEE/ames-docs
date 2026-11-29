-- Replace Report Center with Dashboard. Keep ScreenID/ScreenCode and all role grants.
-- Only screen metadata changes; dashboard layouts are stored per user in the browser.
SET QUOTED_IDENTIFIER ON;
SET XACT_ABORT ON;
BEGIN TRANSACTION;
DECLARE @Before nvarchar(max)=(SELECT ScreenID,ScreenCode,HRef,ScreenName,ScreenNameEn,LidLabel,SortOrder,IsVisible
 FROM dbo.SYS_Screen WHERE ModuleCode='WEB' AND ProcessCode='RPT' ORDER BY ScreenID FOR JSON PATH,INCLUDE_NULL_VALUES);
IF (SELECT COUNT(*) FROM dbo.SYS_Screen WHERE ModuleCode='WEB' AND HRef IN('rpt/dashboard','rpt/report-center'))>1
 THROW 51828,'More than one report dashboard screen exists. No metadata was changed.',1;
UPDATE dbo.SYS_Screen SET HRef='rpt/dashboard',ScreenName=N'대시보드',ScreenNameEn=N'Dashboard',
 LidLabel='RPT-001',SortOrder=0,IsVisible=1,ModifiedBy='system',ModifiedTS=SYSDATETIME()
WHERE ModuleCode='WEB' AND ProcessCode='RPT' AND HRef IN('rpt/dashboard','rpt/report-center')
 AND (HRef<>'rpt/dashboard' OR ScreenName<>N'대시보드' OR ISNULL(ScreenNameEn,N'')<>N'Dashboard'
 OR ISNULL(LidLabel,'')<>'RPT-001' OR ISNULL(SortOrder,-1)<>0 OR ISNULL(IsVisible,0)<>1);
DECLARE @Reports table(HRef varchar(200),LidLabel varchar(20),SortOrder int);
INSERT @Reports VALUES('rpt/daily-production','RPT-002',1),('rpt/defect-pareto','RPT-003',2),
 ('rpt/daily-shipment','RPT-004',3),('rpt/on-time','RPT-005',4),('rpt/inventory','RPT-006',5),
 ('rpt/equipment-oee','RPT-007',6),('rpt/monthly-kpi','RPT-008',7),('rpt/schedule-adherence','RPT-009',8);
UPDATE S SET LidLabel=R.LidLabel,SortOrder=R.SortOrder,ModifiedBy='system',ModifiedTS=SYSDATETIME()
FROM dbo.SYS_Screen S JOIN @Reports R ON S.HRef=R.HRef
WHERE S.ModuleCode='WEB' AND S.ProcessCode='RPT'
 AND (ISNULL(S.LidLabel,'')<>R.LidLabel OR ISNULL(S.SortOrder,-1)<>R.SortOrder);
UPDATE dbo.SYS_Screen SET IsVisible=0,ModifiedBy='system',ModifiedTS=SYSDATETIME()
WHERE ModuleCode='WEB' AND HRef='rpt/report-builder' AND IsVisible=1;
DECLARE @After nvarchar(max)=(SELECT ScreenID,ScreenCode,HRef,ScreenName,ScreenNameEn,LidLabel,SortOrder,IsVisible
 FROM dbo.SYS_Screen WHERE ModuleCode='WEB' AND ProcessCode='RPT' ORDER BY ScreenID FOR JSON PATH,INCLUDE_NULL_VALUES);
IF @Before<>@After
 INSERT dbo.SYS_AuditLog(EventTS,ActorUserID,ModuleCode,ProcessCode,ScreenCode,ActionType,TargetEntity,
 BeforeValueJSON,AfterValueJSON,Result,Note,CreatedBy,CreatedTS)
 VALUES(SYSDATETIME(),'system','WEB','RPT','RPT-009','UPDATE','SYS_Screen',@Before,@After,'OK',
 N'Reports dashboard navigation; original permission identities preserved.','system',SYSDATETIME());
COMMIT;
