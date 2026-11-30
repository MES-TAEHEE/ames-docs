-- Opt-in only. Stop users/worker writes, deploy the precision-aware API, back up affected rows,
-- then set all readiness, backup and target guards. G -> KG divides mass by 1000 and multiplies price per unit by 1000.
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
SET ANSI_WARNINGS ON;
SET ANSI_PADDING ON;
SET ARITHABORT ON;
SET CONCAT_NULL_YIELDS_NULL ON;
SET NUMERIC_ROUNDABORT OFF;
DECLARE @Apply bit=0;
DECLARE @ApiReady bit=0;
DECLARE @ProductionClientReady bit=0;
DECLARE @BackupVerified bit=0;
DECLARE @ExpectedServer nvarchar(128)=N'';
DECLARE @ExpectedDatabase sysname=N'';
IF OBJECT_ID('tempdb..#Resin') IS NULL
 SELECT ItemNo INTO #Resin FROM dbo.MD_Item WHERE UPPER(LTRIM(RTRIM(ItemCategory)))='RESIN' AND UPPER(LTRIM(RTRIM(DefaultUOM)))='G';
IF OBJECT_ID('tempdb..#ResinPo') IS NULL
 SELECT PoID INTO #ResinPo FROM dbo.WH_PurchaseOrder WHERE ItemNo IN(SELECT ItemNo FROM #Resin) AND UPPER(UnitCode)='G';
IF @Apply=0 BEGIN
 SELECT I.ItemNo,I.ItemName,I.DefaultUOM,N'KG' NewUom FROM dbo.MD_Item I JOIN #Resin R ON R.ItemNo=I.ItemNo;
 SELECT I.ItemNo,I.DefaultUOM FROM dbo.MD_Item I WHERE UPPER(I.ItemCategory)='RESIN' AND UPPER(I.DefaultUOM) NOT IN('G','KG');
 RETURN;
END;
IF NOT EXISTS(SELECT 1 FROM #Resin) BEGIN SELECT 0 ConvertedItems;RETURN;END;
IF @ApiReady<>1 OR @ProductionClientReady<>1 OR @BackupVerified<>1 OR @ExpectedServer<>CONVERT(nvarchar(128),@@SERVERNAME) OR @ExpectedDatabase<>DB_NAME()
 THROW 52022,'Verify API readiness and the exact database target before applying.',1;
IF NOT EXISTS(SELECT 1 FROM dbo.MD_Uom WHERE UOMCode='KG' AND ActiveFlag=1)
 THROW 52022,'An active KG unit is required.',1;
IF COL_LENGTH('dbo.WH_Inventory','Qty') IS NULL OR EXISTS(SELECT 1 FROM sys.columns WHERE object_id=OBJECT_ID('dbo.WH_Inventory') AND name='Qty' AND scale<6)
 THROW 52022,'Apply migrate_resin_kg_precision.sql first.',1;
IF EXISTS(SELECT 1 FROM dbo.MD_Bom WHERE ParentItemNo IN(SELECT ItemNo FROM #Resin))
 THROW 52022,'Resin used as a BOM parent requires a separate conversion review.',1;
IF EXISTS(SELECT 1 FROM dbo.MD_Item WHERE ItemNo IN(SELECT ItemNo FROM #Resin) AND (COALESCE(PalletQty,0)<>0 OR COALESCE(MaxPalletQty,0)<>0))
 THROW 52022,'A resin pallet quantity requires a separate conversion review.',1;
IF EXISTS(SELECT 1 FROM dbo.WH_PurchaseOrder WHERE ItemNo IN(SELECT ItemNo FROM #Resin) AND COALESCE(UPPER(UnitCode),'') NOT IN('G','KG'))
 OR EXISTS(SELECT 1 FROM dbo.SCM_DeliveryBox WHERE ItemNo IN(SELECT ItemNo FROM #Resin) AND COALESCE(UPPER(UnitCode),'') NOT IN('G','KG'))
 OR EXISTS(SELECT 1 FROM dbo.SCM_ItemVendor WHERE ItemNo IN(SELECT ItemNo FROM #Resin) AND NULLIF(LTRIM(RTRIM(PackingUnitCode)),'') IS NOT NULL AND UPPER(PackingUnitCode) NOT IN('G','KG'))
 THROW 52022,'A resin document has an incompatible unit; review it before converting.',1;
-- Reject previously unseen references instead of leaving quantities in mixed units.
DECLARE @Allowed TABLE(TableName nvarchar(128) COLLATE DATABASE_DEFAULT,ColumnName nvarchar(128) COLLATE DATABASE_DEFAULT);
INSERT @Allowed VALUES (N'MD_Item',N'ItemNo'),(N'MD_Bom',N'CompItemNo'),(N'WH_Inventory',N'PartNo'),(N'WH_InventoryTransaction',N'PartNo'),(N'WH_PickSlip',N'ItemNo'),(N'WH_PurchaseOrder',N'ItemNo'),(N'SCM_DeliveryBox',N'ItemNo'),(N'SCM_ItemVendor',N'ItemNo'),(N'SCM_PurchasePolicy',N'ItemNo'),(N'MD_Location',N'PartNo'),(N'MD_LocationPart',N'PartNo'),(N'PP_MRPResult',N'ItemNo'),(N'PP_MRPResultWo',N'ItemNo'),(N'PP_PurchaseRequest',N'ItemNo');
DECLARE @RefTable sysname,@RefColumn sysname,@Count bigint,@Probe nvarchar(max);
DECLARE ReferencesToCheck CURSOR LOCAL FAST_FORWARD FOR
 SELECT T.name,C.name FROM sys.tables T JOIN sys.columns C ON C.object_id=T.object_id
 WHERE T.schema_id=SCHEMA_ID('dbo') AND C.name IN('ItemNo','PartNo','CompItemNo','MaterialItemNo','MaterialNo','ItemID','ComponentItemNo','ParentItemNo')
 AND NOT EXISTS(SELECT 1 FROM @Allowed A WHERE A.TableName=T.name AND A.ColumnName=C.name);
OPEN ReferencesToCheck;FETCH NEXT FROM ReferencesToCheck INTO @RefTable,@RefColumn;
WHILE @@FETCH_STATUS=0 BEGIN
 SET @Probe=N'SELECT @N=COUNT_BIG(*) FROM dbo.'+QUOTENAME(@RefTable)+N' T WHERE T.'+QUOTENAME(@RefColumn)+N' COLLATE DATABASE_DEFAULT IN(SELECT ItemNo FROM #Resin);';
 EXEC sp_executesql @Probe,N'@N bigint OUTPUT',@N=@Count OUTPUT;
 IF @Count>0 BEGIN CLOSE ReferencesToCheck;DEALLOCATE ReferencesToCheck;THROW 52022,'Unmapped resin data needs a conversion review.',1;END;
 FETCH NEXT FROM ReferencesToCheck INTO @RefTable,@RefColumn;
END;
CLOSE ReferencesToCheck;DEALLOCATE ReferencesToCheck;
-- Verify every numeric conversion fits its actual destination column exactly.
DECLARE @Checks TABLE(TableName sysname,ColumnName sysname,PredicateSql nvarchar(max),Divide bit);
INSERT @Checks VALUES (N'MD_Item',N'PoMinStock',N'T.[ItemNo] IN(SELECT ItemNo FROM #Resin)',1),(N'MD_Item',N'MinStock',N'T.[ItemNo] IN(SELECT ItemNo FROM #Resin)',1),(N'MD_Item',N'MaxStock',N'T.[ItemNo] IN(SELECT ItemNo FROM #Resin)',1),(N'MD_Item',N'SafetyStock',N'T.[ItemNo] IN(SELECT ItemNo FROM #Resin)',1),(N'MD_Item',N'UnitCost',N'T.[ItemNo] IN(SELECT ItemNo FROM #Resin)',0),(N'MD_Bom',N'QtyPer',N'T.[CompItemNo] IN(SELECT ItemNo FROM #Resin)',1),(N'WH_Inventory',N'Qty',N'T.[PartNo] IN(SELECT ItemNo FROM #Resin)',1),(N'WH_InventoryTransaction',N'QtyBefore',N'T.[PartNo] IN(SELECT ItemNo FROM #Resin)',1),(N'WH_InventoryTransaction',N'QtyChange',N'T.[PartNo] IN(SELECT ItemNo FROM #Resin)',1),(N'WH_InventoryTransaction',N'QtyAfter',N'T.[PartNo] IN(SELECT ItemNo FROM #Resin)',1),(N'WH_PickSlip',N'DemandQty',N'T.[ItemNo] IN(SELECT ItemNo FROM #Resin)',1),(N'WH_PickSlip',N'PickedQty',N'T.[ItemNo] IN(SELECT ItemNo FROM #Resin)',1),(N'WH_PurchaseOrder',N'OrderQty',N'T.[ItemNo] IN(SELECT ItemNo FROM #Resin) AND UPPER(T.UnitCode)=''G''',1),(N'WH_PurchaseOrder',N'ReceivedQty',N'T.[ItemNo] IN(SELECT ItemNo FROM #Resin) AND UPPER(T.UnitCode)=''G''',1),(N'WH_PurchaseOrder',N'UnitPrice',N'T.[ItemNo] IN(SELECT ItemNo FROM #Resin) AND UPPER(T.UnitCode)=''G''',0),(N'SCM_DeliveryLine',N'Quantity',N'T.PoID IN(SELECT PoID FROM #ResinPo)',1),(N'SCM_DeliveryLine',N'ReceivedQty',N'T.PoID IN(SELECT PoID FROM #ResinPo)',1),(N'SCM_DeliveryLine',N'PackingQty',N'T.PoID IN(SELECT PoID FROM #ResinPo)',1),(N'SCM_DeliveryBox',N'Quantity',N'T.[ItemNo] IN(SELECT ItemNo FROM #Resin) AND UPPER(T.UnitCode)=''G''',1),(N'SCM_DeliveryBox',N'PackingQty',N'T.[ItemNo] IN(SELECT ItemNo FROM #Resin) AND UPPER(T.UnitCode)=''G''',1),(N'SCM_ItemVendor',N'PackingQty',N'T.[ItemNo] IN(SELECT ItemNo FROM #Resin) AND (NULLIF(LTRIM(RTRIM(T.PackingUnitCode)),'''') IS NULL OR UPPER(T.PackingUnitCode)=''G'')',1),(N'SCM_PurchasePolicy',N'MinimumOrderQty',N'T.[ItemNo] IN(SELECT ItemNo FROM #Resin)',1),(N'MD_Location',N'MinimumQty',N'T.[PartNo] IN(SELECT ItemNo FROM #Resin)',1),(N'MD_LocationPart',N'MinimumQty',N'T.[PartNo] IN(SELECT ItemNo FROM #Resin)',1),(N'PP_MRPResult',N'RequiredQty',N'T.[ItemNo] IN(SELECT ItemNo FROM #Resin)',1),(N'PP_MRPResult',N'StockQty',N'T.[ItemNo] IN(SELECT ItemNo FROM #Resin)',1),(N'PP_MRPResult',N'OnOrderQty',N'T.[ItemNo] IN(SELECT ItemNo FROM #Resin)',1),(N'PP_MRPResult',N'ShortageQty',N'T.[ItemNo] IN(SELECT ItemNo FROM #Resin)',1),(N'PP_MRPResultWo',N'RequiredQty',N'T.[ItemNo] IN(SELECT ItemNo FROM #Resin)',1),(N'PP_PurchaseRequest',N'RequiredQty',N'T.[ItemNo] IN(SELECT ItemNo FROM #Resin)',1);
DECLARE @Field sysname,@Predicate nvarchar(max),@Divide bit,@Type nvarchar(40),@Expr nvarchar(max);
DECLARE QuantitiesToCheck CURSOR LOCAL FAST_FORWARD FOR
 SELECT X.TableName,X.ColumnName,X.PredicateSql,X.Divide,N'decimal('+CONVERT(varchar(3),C.precision)+N','+CONVERT(varchar(3),C.scale)+N')'
 FROM @Checks X JOIN sys.tables T ON T.schema_id=SCHEMA_ID('dbo') AND T.name=X.TableName
 JOIN sys.columns C ON C.object_id=T.object_id AND C.name=X.ColumnName;
OPEN QuantitiesToCheck;FETCH NEXT FROM QuantitiesToCheck INTO @RefTable,@Field,@Predicate,@Divide,@Type;
WHILE @@FETCH_STATUS=0 BEGIN
 SET @Expr=N'TRY_CONVERT('+@Type+N',T.'+QUOTENAME(@Field)+CASE WHEN @Divide=1 THEN N'/1000.0)' ELSE N'*1000.0)' END;
 SET @Probe=N'SELECT @N=COUNT_BIG(*) FROM dbo.'+QUOTENAME(@RefTable)+N' T WHERE '+@Predicate+N' AND T.'+QUOTENAME(@Field)+N' IS NOT NULL AND ('+@Expr+N' IS NULL OR '+@Expr+CASE WHEN @Divide=1 THEN N'*1000.0' ELSE N'/1000.0' END+N'<>T.'+QUOTENAME(@Field)+N');';
 EXEC sp_executesql @Probe,N'@N bigint OUTPUT',@N=@Count OUTPUT;
 IF @Count>0 BEGIN CLOSE QuantitiesToCheck;DEALLOCATE QuantitiesToCheck;THROW 52022,'Conversion would lose precision or overflow; no quantities were changed.',1;END;
 FETCH NEXT FROM QuantitiesToCheck INTO @RefTable,@Field,@Predicate,@Divide,@Type;
END;
CLOSE QuantitiesToCheck;DEALLOCATE QuantitiesToCheck;
BEGIN TRY
BEGIN TRANSACTION;
IF OBJECT_ID('dbo.MD_Item','U') IS NOT NULL
 UPDATE T SET [MinStock]=T.[MinStock]/1000.0,[MaxStock]=T.[MaxStock]/1000.0,[SafetyStock]=T.[SafetyStock]/1000.0,[UnitCost]=T.[UnitCost]*1000.0,[DefaultUOM]='KG' FROM dbo.[MD_Item] T WHERE T.[ItemNo] IN(SELECT ItemNo FROM #Resin);
IF COL_LENGTH('dbo.MD_Item','PoMinStock') IS NOT NULL
 EXEC(N'UPDATE dbo.MD_Item SET PoMinStock=PoMinStock/1000.0 WHERE ItemNo IN(SELECT ItemNo FROM #Resin);');
IF OBJECT_ID('dbo.MD_Bom','U') IS NOT NULL
 UPDATE T SET [QtyPer]=T.[QtyPer]/1000.0,[UOM]='KG' FROM dbo.[MD_Bom] T WHERE T.[CompItemNo] IN(SELECT ItemNo FROM #Resin);
IF OBJECT_ID('dbo.WH_Inventory','U') IS NOT NULL
 UPDATE T SET [Qty]=T.[Qty]/1000.0 FROM dbo.[WH_Inventory] T WHERE T.[PartNo] IN(SELECT ItemNo FROM #Resin);
IF OBJECT_ID('dbo.WH_InventoryTransaction','U') IS NOT NULL
 UPDATE T SET [QtyBefore]=T.[QtyBefore]/1000.0,[QtyChange]=T.[QtyChange]/1000.0,[QtyAfter]=T.[QtyAfter]/1000.0 FROM dbo.[WH_InventoryTransaction] T WHERE T.[PartNo] IN(SELECT ItemNo FROM #Resin);
IF OBJECT_ID('dbo.WH_PickSlip','U') IS NOT NULL
 UPDATE T SET [DemandQty]=T.[DemandQty]/1000.0,[PickedQty]=T.[PickedQty]/1000.0 FROM dbo.[WH_PickSlip] T WHERE T.[ItemNo] IN(SELECT ItemNo FROM #Resin);
IF OBJECT_ID('dbo.WH_PurchaseOrder','U') IS NOT NULL
 UPDATE T SET [OrderQty]=T.[OrderQty]/1000.0,[ReceivedQty]=T.[ReceivedQty]/1000.0,[UnitPrice]=T.[UnitPrice]*1000.0,[UnitCode]='KG' FROM dbo.[WH_PurchaseOrder] T WHERE T.[ItemNo] IN(SELECT ItemNo FROM #Resin) AND UPPER(T.UnitCode)='G';
IF OBJECT_ID('dbo.SCM_DeliveryLine','U') IS NOT NULL
 UPDATE T SET [Quantity]=T.[Quantity]/1000.0,[ReceivedQty]=T.[ReceivedQty]/1000.0,[PackingQty]=T.[PackingQty]/1000.0 FROM dbo.[SCM_DeliveryLine] T WHERE T.PoID IN(SELECT PoID FROM #ResinPo);
IF OBJECT_ID('dbo.SCM_DeliveryBox','U') IS NOT NULL
 UPDATE T SET [Quantity]=T.[Quantity]/1000.0,[PackingQty]=T.[PackingQty]/1000.0,[UnitCode]='KG' FROM dbo.[SCM_DeliveryBox] T WHERE T.[ItemNo] IN(SELECT ItemNo FROM #Resin) AND UPPER(T.UnitCode)='G';
IF OBJECT_ID('dbo.SCM_ItemVendor','U') IS NOT NULL
 UPDATE T SET [PackingQty]=T.[PackingQty]/1000.0,[PackingUnitCode]='KG' FROM dbo.[SCM_ItemVendor] T WHERE T.[ItemNo] IN(SELECT ItemNo FROM #Resin) AND (NULLIF(LTRIM(RTRIM(T.PackingUnitCode)),'') IS NULL OR UPPER(T.PackingUnitCode)='G');
IF OBJECT_ID('dbo.SCM_PurchasePolicy','U') IS NOT NULL
 UPDATE T SET [MinimumOrderQty]=T.[MinimumOrderQty]/1000.0 FROM dbo.[SCM_PurchasePolicy] T WHERE T.[ItemNo] IN(SELECT ItemNo FROM #Resin);
IF OBJECT_ID('dbo.MD_Location','U') IS NOT NULL
 UPDATE T SET [MinimumQty]=T.[MinimumQty]/1000.0 FROM dbo.[MD_Location] T WHERE T.[PartNo] IN(SELECT ItemNo FROM #Resin);
IF OBJECT_ID('dbo.MD_LocationPart','U') IS NOT NULL
 UPDATE T SET [MinimumQty]=T.[MinimumQty]/1000.0 FROM dbo.[MD_LocationPart] T WHERE T.[PartNo] IN(SELECT ItemNo FROM #Resin);
IF OBJECT_ID('dbo.PP_MRPResult','U') IS NOT NULL
 UPDATE T SET [RequiredQty]=T.[RequiredQty]/1000.0,[StockQty]=T.[StockQty]/1000.0,[OnOrderQty]=T.[OnOrderQty]/1000.0,[ShortageQty]=T.[ShortageQty]/1000.0 FROM dbo.[PP_MRPResult] T WHERE T.[ItemNo] IN(SELECT ItemNo FROM #Resin);
IF OBJECT_ID('dbo.PP_MRPResultWo','U') IS NOT NULL
 UPDATE T SET [RequiredQty]=T.[RequiredQty]/1000.0 FROM dbo.[PP_MRPResultWo] T WHERE T.[ItemNo] IN(SELECT ItemNo FROM #Resin);
IF OBJECT_ID('dbo.PP_PurchaseRequest','U') IS NOT NULL
 UPDATE T SET [RequiredQty]=T.[RequiredQty]/1000.0 FROM dbo.[PP_PurchaseRequest] T WHERE T.[ItemNo] IN(SELECT ItemNo FROM #Resin);

INSERT dbo.SYS_AuditLog(EventTS,ActorUserID,ModuleCode,ScreenCode,ActionType,TargetEntity,TargetID,AfterValueJSON,Result,Note,CreatedBy,CreatedTS)
VALUES(SYSDATETIME(),N'SYSTEM','MD','MD-003','UPDATE','MD_Item','RESIN-G-KG',
 (SELECT ItemNo FROM #Resin FOR JSON PATH),'OK',N'Authorized resin g to kg conversion; exact quantities preserved; per-unit prices scaled by 1000.','SYSTEM',SYSDATETIME());
COMMIT TRANSACTION;
END TRY
BEGIN CATCH
 IF @@TRANCOUNT>0 ROLLBACK TRANSACTION;
 THROW;
END CATCH;
SELECT COUNT(*) ConvertedItems FROM #Resin;
