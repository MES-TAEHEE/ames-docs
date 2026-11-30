-- Preserve mass during g -> kg conversion. Run with the matching Web/API build.
SET XACT_ABORT ON;
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
SET ANSI_PADDING ON;
SET ANSI_WARNINGS ON;
SET CONCAT_NULL_YIELDS_NULL ON;
SET ARITHABORT ON;
SET NUMERIC_ROUNDABORT OFF;
BEGIN TRY
BEGIN TRANSACTION;
DECLARE @Columns TABLE(TableName sysname,ColumnName sysname,PrecisionValue tinyint,ScaleValue tinyint);
INSERT @Columns VALUES (N'MD_Item',N'MinStock',17,7),(N'MD_Item',N'MaxStock',17,7),(N'MD_Item',N'SafetyStock',17,7),(N'MD_Bom',N'QtyPer',15,7),(N'WH_Inventory',N'Qty',21,6),(N'WH_InventoryTransaction',N'QtyBefore',21,6),(N'WH_InventoryTransaction',N'QtyChange',21,6),(N'WH_InventoryTransaction',N'QtyAfter',21,6),(N'WH_PickSlip',N'DemandQty',17,6),(N'WH_PickSlip',N'PickedQty',17,6),(N'WH_PurchaseOrder',N'OrderQty',15,6),(N'WH_PurchaseOrder',N'ReceivedQty',15,6),(N'SCM_DeliveryLine',N'Quantity',15,6),(N'SCM_DeliveryLine',N'ReceivedQty',15,6),(N'SCM_DeliveryLine',N'PackingQty',21,6),(N'SCM_DeliveryBox',N'Quantity',21,6),(N'SCM_DeliveryBox',N'PackingQty',21,6),(N'SCM_ItemVendor',N'PackingQty',21,6),(N'SCM_PurchasePolicy',N'MinimumOrderQty',21,6),(N'MD_Location',N'MinimumQty',21,6),(N'MD_LocationPart',N'MinimumQty',21,6),(N'PP_MRPResult',N'RequiredQty',17,6),(N'PP_MRPResult',N'StockQty',17,6),(N'PP_MRPResult',N'OnOrderQty',17,6),(N'PP_MRPResult',N'ShortageQty',17,6),(N'PP_MRPResultWo',N'RequiredQty',17,6),(N'PP_PurchaseRequest',N'RequiredQty',17,6);
-- Preserve dependent nonclustered indexes across numeric precision changes.
DECLARE @Indexes TABLE(Id int IDENTITY,DropSql nvarchar(max),CreateSql nvarchar(max),Disabled bit);
IF EXISTS(SELECT 1 FROM @Columns X JOIN sys.tables T ON T.schema_id=SCHEMA_ID('dbo') AND T.name=X.TableName
 JOIN sys.columns C ON C.object_id=T.object_id AND C.name=X.ColumnName AND C.scale<X.ScaleValue
 JOIN sys.index_columns IC ON IC.object_id=C.object_id AND IC.column_id=C.column_id
 JOIN sys.indexes I ON I.object_id=IC.object_id AND I.index_id=IC.index_id
 WHERE I.is_primary_key=1 OR I.is_unique_constraint=1 OR I.type<>2 OR EXISTS(SELECT 1 FROM sys.data_spaces D WHERE D.data_space_id=I.data_space_id AND D.type<>'FG'))
 THROW 52021,'A dependent key or non-rowstore index needs a reviewed migration.',1;
INSERT @Indexes(DropSql,CreateSql,Disabled)
SELECT N'DROP INDEX '+QUOTENAME(I.name)+N' ON dbo.'+QUOTENAME(T.name)+N';',
 N'CREATE '+CASE WHEN I.is_unique=1 THEN N'UNIQUE ' ELSE N'' END+N'NONCLUSTERED INDEX '+QUOTENAME(I.name)+N' ON dbo.'+QUOTENAME(T.name)+N' ('+
 STUFF((SELECT N','+QUOTENAME(C.name)+CASE WHEN IC.is_descending_key=1 THEN N' DESC' ELSE N' ASC' END
 FROM sys.index_columns IC JOIN sys.columns C ON C.object_id=IC.object_id AND C.column_id=IC.column_id
 WHERE IC.object_id=I.object_id AND IC.index_id=I.index_id AND IC.key_ordinal>0 ORDER BY IC.key_ordinal FOR XML PATH(''),TYPE).value('.','nvarchar(max)'),1,1,N'')+N')'+
 CASE WHEN EXISTS(SELECT 1 FROM sys.index_columns IC WHERE IC.object_id=I.object_id AND IC.index_id=I.index_id AND IC.is_included_column=1)
 THEN N' INCLUDE ('+STUFF((SELECT N','+QUOTENAME(C.name) FROM sys.index_columns IC JOIN sys.columns C ON C.object_id=IC.object_id AND C.column_id=IC.column_id
 WHERE IC.object_id=I.object_id AND IC.index_id=I.index_id AND IC.is_included_column=1 ORDER BY IC.index_column_id FOR XML PATH(''),TYPE).value('.','nvarchar(max)'),1,1,N'')+N')' ELSE N'' END+
 CASE WHEN I.has_filter=1 THEN N' WHERE '+I.filter_definition ELSE N'' END+
 N' WITH ('+CASE WHEN I.fill_factor=0 THEN N'' ELSE N'FILLFACTOR='+CONVERT(varchar(3),I.fill_factor)+N',' END+N'PAD_INDEX='+CASE WHEN I.is_padded=1 THEN N'ON' ELSE N'OFF' END+
 N',IGNORE_DUP_KEY='+CASE WHEN I.ignore_dup_key=1 THEN N'ON' ELSE N'OFF' END+
 N',ALLOW_ROW_LOCKS='+CASE WHEN I.allow_row_locks=1 THEN N'ON' ELSE N'OFF' END+
 N',ALLOW_PAGE_LOCKS='+CASE WHEN I.allow_page_locks=1 THEN N'ON' ELSE N'OFF' END+
 N',STATISTICS_NORECOMPUTE='+COALESCE((SELECT CASE WHEN S.no_recompute=1 THEN N'ON' ELSE N'OFF' END FROM sys.stats S WHERE S.object_id=I.object_id AND S.stats_id=I.index_id),N'OFF')+
 N',OPTIMIZE_FOR_SEQUENTIAL_KEY='+CASE WHEN I.optimize_for_sequential_key=1 THEN N'ON' ELSE N'OFF' END+
 N',DATA_COMPRESSION='+COALESCE((SELECT TOP(1) P.data_compression_desc FROM sys.partitions P WHERE P.object_id=I.object_id AND P.index_id=I.index_id),N'NONE')+N') ON '+QUOTENAME(D.name)+N';',I.is_disabled
FROM sys.indexes I JOIN sys.tables T ON T.object_id=I.object_id JOIN sys.data_spaces D ON D.data_space_id=I.data_space_id
WHERE I.type=2 AND I.is_primary_key=0 AND I.is_unique_constraint=0 AND EXISTS(
 SELECT 1 FROM @Columns X JOIN sys.columns C ON C.object_id=T.object_id AND C.name=X.ColumnName AND C.scale<X.ScaleValue
 JOIN sys.index_columns IC ON IC.object_id=C.object_id AND IC.column_id=C.column_id AND IC.index_id=I.index_id
 WHERE X.TableName=T.name);
IF EXISTS(SELECT 1 FROM @Indexes X WHERE X.Disabled=1)
 THROW 52021,'A dependent disabled index needs a reviewed migration.',1;
DECLARE @IndexSql nvarchar(max);
DECLARE DropIndexes CURSOR LOCAL FAST_FORWARD FOR SELECT DropSql FROM @Indexes;
OPEN DropIndexes;FETCH NEXT FROM DropIndexes INTO @IndexSql;
WHILE @@FETCH_STATUS=0 BEGIN EXEC sp_executesql @IndexSql;FETCH NEXT FROM DropIndexes INTO @IndexSql;END;
CLOSE DropIndexes;DEALLOCATE DropIndexes;
DECLARE @T sysname,@C sysname,@P tinyint,@S tinyint,@Null bit,@Sql nvarchar(max);
DECLARE Fields CURSOR LOCAL FAST_FORWARD FOR
 SELECT X.TableName,X.ColumnName,X.PrecisionValue,X.ScaleValue,C.is_nullable
 FROM @Columns X JOIN sys.tables T ON T.schema_id=SCHEMA_ID('dbo') AND T.name=X.TableName
 JOIN sys.columns C ON C.object_id=T.object_id AND C.name=X.ColumnName
 WHERE C.scale<X.ScaleValue;
OPEN Fields;FETCH NEXT FROM Fields INTO @T,@C,@P,@S,@Null;
WHILE @@FETCH_STATUS=0 BEGIN
 SET @Sql=N'ALTER TABLE dbo.'+QUOTENAME(@T)+N' ALTER COLUMN '+QUOTENAME(@C)+N' decimal('+CONVERT(varchar(3),@P)+N','+CONVERT(varchar(3),@S)+N') '+CASE WHEN @Null=1 THEN N'NULL' ELSE N'NOT NULL' END+N';';
 EXEC sp_executesql @Sql;
 FETCH NEXT FROM Fields INTO @T,@C,@P,@S,@Null;
END;
CLOSE Fields;DEALLOCATE Fields;
DECLARE RecreateIndexes CURSOR LOCAL FAST_FORWARD FOR SELECT CreateSql FROM @Indexes ORDER BY Id;
OPEN RecreateIndexes;FETCH NEXT FROM RecreateIndexes INTO @IndexSql;
WHILE @@FETCH_STATUS=0 BEGIN EXEC sp_executesql @IndexSql;FETCH NEXT FROM RecreateIndexes INTO @IndexSql;END;
CLOSE RecreateIndexes;DEALLOCATE RecreateIndexes;
COMMIT TRANSACTION;
END TRY
BEGIN CATCH
 IF @@TRANCOUNT>0 ROLLBACK TRANSACTION;
 THROW;
END CATCH;

GO
CREATE OR ALTER PROCEDURE dbo.SP_POP_BACKFLUSH_AdjustLot

    @D DECIMAL(21, 6),

    @L NVARCHAR(50)

AS

BEGIN

    UPDATE dbo.WH_Inventory SET Qty = Qty + @D, UpdatedAt = SYSDATETIME()

    OUTPUT DELETED.Qty AS Before, INSERTED.Qty AS After

    WHERE  LotNo = @L;

END;

GO

GO
CREATE OR ALTER PROCEDURE dbo.SP_POP_BACKFLUSH_EnsurePlaceholder

    @L NVARCHAR(50),

    @P VARCHAR(20),

    @Loc VARCHAR(20),

    @Q DECIMAL(21, 6)

AS

BEGIN

    INSERT dbo.WH_Inventory (LotNo, UnitType, PartNo, PartName, LocationNo, Qty, ReceivedAt, CreatedAt, UpdatedAt)

    SELECT @L, 'PART', @P, (SELECT TOP 1 ItemName FROM dbo.MD_Item WHERE ItemNo = @P), @Loc, @Q,

           SYSDATETIME(), SYSDATETIME(), SYSDATETIME();

END;

GO

GO
CREATE OR ALTER PROCEDURE dbo.SP_POP_BACKFLUSH_WriteTxn

    @T VARCHAR(10),

    @P VARCHAR(20),

    @Loc VARCHAR(20),

    @L NVARCHAR(50),

    @B DECIMAL(21, 6),

    @C DECIMAL(21, 6),

    @A DECIMAL(21, 6),

    @S VARCHAR(30),

    @Src INT,

    @Op VARCHAR(20),

    @N NVARCHAR(500),

    @By VARCHAR(20)

AS

BEGIN

    INSERT dbo.WH_InventoryTransaction

        (TransactionTime, TransactionType, PartNo, LocationNo, LotNo, QtyBefore, QtyChange, QtyAfter,

         SourceType, SourceID, OperatorID, Note, CreatedBy, CreatedTS)

    VALUES

        (SYSDATETIME(), @T, @P, @Loc, @L, @B, @C, @A, @S, @Src, @Op, @N, @By, SYSDATETIME());

END;

GO
