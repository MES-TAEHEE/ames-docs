-- Item Master owns the purchase minimum; migrate existing settings once without replacing later edits.
SET XACT_ABORT ON;
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
BEGIN TRY
BEGIN TRANSACTION;
IF COL_LENGTH('dbo.MD_Item','PoMinStock') IS NULL
BEGIN
    ALTER TABLE dbo.MD_Item ADD PoMinStock decimal(21,6) NOT NULL CONSTRAINT DF_MD_Item_PoMinStock DEFAULT(0) WITH VALUES;
    IF OBJECT_ID('dbo.SCM_PurchasePolicy','U') IS NOT NULL
        EXEC(N'UPDATE I SET PoMinStock=P.MinimumOrderQty FROM dbo.MD_Item I JOIN dbo.SCM_PurchasePolicy P ON P.ItemNo=I.ItemNo;');
END;
IF NOT EXISTS(SELECT 1 FROM sys.check_constraints WHERE parent_object_id=OBJECT_ID('dbo.MD_Item') AND name='CK_MD_Item_PoMinStock')
    EXEC(N'ALTER TABLE dbo.MD_Item WITH CHECK ADD CONSTRAINT CK_MD_Item_PoMinStock CHECK(PoMinStock>=0 AND PoMinStock<=999999999.999);');
COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF @@TRANCOUNT>0 ROLLBACK TRANSACTION;
    THROW;
END CATCH;
