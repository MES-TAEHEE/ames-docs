-- Optional product quantity override; NULL retains the date-based supply plan.
SET XACT_ABORT ON;
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
BEGIN TRANSACTION;
IF OBJECT_ID('dbo.SCM_PurchasePolicy','U') IS NULL
    THROW 52020,'Apply migrate_scm_purchase_policy.sql first.',1;
IF COL_LENGTH('dbo.SCM_PurchasePolicy','CoverageQuantity') IS NULL
    ALTER TABLE dbo.SCM_PurchasePolicy ADD CoverageQuantity decimal(18,3) NULL
        CONSTRAINT CK_SCM_PurchasePolicy_CoverageQuantity CHECK(CoverageQuantity>=0 AND CoverageQuantity<=999999999.999);
COMMIT TRANSACTION;
