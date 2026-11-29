-- Local test data only. Preview by default; never part of rebuild/automatic seeds.
-- To insert on the same connection: EXEC sys.sp_set_session_context N'AMES_SAMPLE_APPLY',1;
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET QUOTED_IDENTIFIER ON;
IF DB_NAME()<>'AMES_TEST_PDA_20261105'
    THROW 52020,'This sample is restricted to the local PDA clone database.',1;
DECLARE @Today date=CONVERT(date,SYSDATETIME());
DECLARE @From date=DATEADD(day,1,@Today),@Until date=DATEADD(month,1,DATEADD(day,1,@Today));
DECLARE @Prefix varchar(20)=CONCAT('TSCM-',CONVERT(char(6),@Today,12),'-');
DECLARE @Apply bit=COALESCE(TRY_CONVERT(bit,SESSION_CONTEXT(N'AMES_SAMPLE_APPLY')),0);
IF NOT EXISTS(SELECT 1 FROM dbo.MD_Customer WHERE CustomerID='CUS-GEO')
 OR NOT EXISTS(SELECT 1 FROM dbo.MD_Customer WHERE CustomerID='CUS-SAV')
    THROW 52020,'The Georgia and Savannah customer masters are required.',1;
SELECT TOP(20) I.ItemNo,
    ROW_NUMBER() OVER(ORDER BY CASE WHEN I.ItemNo='M0211-P1010WK' THEN 0 ELSE 1 END,I.ItemNo) ProductNo
INTO #Products
FROM dbo.MD_Item I
WHERE I.ItemType='ASSY' AND ISNULL(I.ActiveFlag,1)=1
  AND EXISTS(SELECT 1 FROM dbo.MD_BomVersion V JOIN dbo.MD_Bom B ON B.VersionID=V.VersionID
      WHERE V.RootItemNo=I.ItemNo AND V.Status='APPROVED' AND ISNULL(B.ActiveFlag,1)=1
        AND (V.EffFrom IS NULL OR V.EffFrom<=@Today) AND (V.EffTo IS NULL OR V.EffTo>=@Today))
ORDER BY CASE WHEN I.ItemNo='M0211-P1010WK' THEN 0 ELSE 1 END,I.ItemNo;
IF NOT EXISTS(SELECT 1 FROM #Products WHERE ItemNo='M0211-P1010WK')
    THROW 52020,'The example product needs an effective approved BOM.',1;
;WITH Days AS(
    SELECT @From DueDate,1 DayNo
    UNION ALL SELECT DATEADD(day,1,DueDate),DayNo+1 FROM Days WHERE DATEADD(day,1,DueDate)<@Until)
SELECT CONCAT(@Prefix,CASE WHEN P.ProductNo%2=1 THEN 'G' ELSE 'S' END,RIGHT(CONCAT('0',D.DayNo),2)) SoNumber,
    CONVERT(int,P.ProductNo*10) SoLineNo,
    CONVERT(varchar(20),CASE WHEN P.ProductNo%2=1 THEN 'CUS-GEO' ELSE 'CUS-SAV' END) CustomerID,
    P.ItemNo,CONVERT(decimal(18,3),20+(P.ProductNo%7)*5+(D.DayNo%5)*5) OrderQty,D.DueDate
INTO #Plans FROM #Products P CROSS JOIN Days D OPTION(MAXRECURSION 40);
SELECT @Apply ApplyRequested,@From FirstDeliveryDate,DATEADD(day,-1,@Until) LastDeliveryDate,
    (SELECT COUNT(*) FROM #Products) Products,COUNT(*) SampleRows,
    (SELECT COUNT(*) FROM dbo.PP_CustomerOrder WHERE SoNumber LIKE @Prefix+'%' AND CreatedBy='SCM_PLAN_TEST') ExistingSampleRows
FROM #Plans;
IF @Apply=1
BEGIN
    BEGIN TRANSACTION;
    INSERT dbo.PP_CustomerOrder(SoNumber,SoLineNo,CustomerID,ItemNo,OrderQty,ShippedQty,OrderDate,
        RequestedDeliveryDate,PromisedDate,Status,CreatedBy,CreatedTS,ModifiedBy,ModifiedTS)
    SELECT P.SoNumber,P.SoLineNo,P.CustomerID,P.ItemNo,P.OrderQty,0,@Today,
        P.DueDate,NULL,'Open','SCM_PLAN_TEST',SYSDATETIME(),NULL,NULL
    FROM #Plans P
    WHERE NOT EXISTS(SELECT 1 FROM dbo.PP_CustomerOrder S WITH(UPDLOCK,HOLDLOCK)
        WHERE S.SoNumber=P.SoNumber AND S.SoLineNo=P.SoLineNo);
    DECLARE @Inserted int=@@ROWCOUNT;
    COMMIT TRANSACTION;
    SELECT @Inserted InsertedRows,@Prefix BatchPrefix;
END;
DROP TABLE #Plans;
DROP TABLE #Products;
