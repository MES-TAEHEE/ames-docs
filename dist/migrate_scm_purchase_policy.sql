-- Per-item purchase planning horizon and minimum order quantity; no inventory changes.
SET XACT_ABORT ON;
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
BEGIN TRANSACTION;
IF OBJECT_ID('dbo.SCM_PurchasePolicy','U') IS NULL
BEGIN
    CREATE TABLE dbo.SCM_PurchasePolicy(
        ItemNo varchar(20) NOT NULL CONSTRAINT PK_SCM_PurchasePolicy PRIMARY KEY,
        CoverageWeeks int NOT NULL,
        CoverageThrough date NULL,
        CoverageQuantity decimal(18,3) NULL,
        MinimumOrderQty decimal(21,6) NOT NULL CONSTRAINT DF_SCM_PurchasePolicy_Minimum DEFAULT(0),
        RowVersion rowversion NOT NULL,
        CreatedBy varchar(20) NOT NULL,
        CreatedTS datetime2 NOT NULL CONSTRAINT DF_SCM_PurchasePolicy_Created DEFAULT(SYSDATETIME()),
        ModifiedBy varchar(20) NULL,
        ModifiedTS datetime2 NULL,
        CONSTRAINT CK_SCM_PurchasePolicy_Weeks CHECK(CoverageWeeks BETWEEN 1 AND 52),
        CONSTRAINT CK_SCM_PurchasePolicy_Minimum CHECK(MinimumOrderQty>=0 AND MinimumOrderQty<=999999999.999)
    );
END;
COMMIT TRANSACTION;
