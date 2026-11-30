-- Store an exact inclusive end date; preserve existing week policies and all quantities.
SET XACT_ABORT ON;
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
BEGIN TRANSACTION;
IF OBJECT_ID('dbo.SCM_PurchasePolicy','U') IS NULL
    THROW 52020,'Apply migrate_scm_purchase_policy.sql first.',1;
IF COL_LENGTH('dbo.SCM_PurchasePolicy','CoverageThrough') IS NULL
    ALTER TABLE dbo.SCM_PurchasePolicy ADD CoverageThrough date NULL;
COMMIT TRANSACTION;
