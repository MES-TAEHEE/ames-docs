-- PDA FG defect evidence. No inventory or production data is changed by this migration.
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
SET XACT_ABORT ON;

IF COL_LENGTH(N'dbo.PR_DefectDetail',N'QcLocationID') IS NULL
    ALTER TABLE dbo.PR_DefectDetail ADD QcLocationID varchar(20) COLLATE DATABASE_DEFAULT NULL;
IF COL_LENGTH(N'dbo.PR_DefectDetail',N'QcPlacedAt') IS NULL
    ALTER TABLE dbo.PR_DefectDetail ADD QcPlacedAt datetime2(7) NULL;
IF COL_LENGTH(N'dbo.PR_DefectDetail',N'QcReworkRequestedAt') IS NULL
    ALTER TABLE dbo.PR_DefectDetail ADD QcReworkRequestedAt datetime2(7) NULL;
IF OBJECT_ID(N'dbo.FG_DefectPhoto',N'U') IS NULL
BEGIN
    CREATE TABLE dbo.FG_DefectPhoto(
        DefectID int NOT NULL CONSTRAINT PK_FG_DefectPhoto PRIMARY KEY,
        RequestID uniqueidentifier NOT NULL CONSTRAINT UX_FG_DefectPhoto_Request UNIQUE,
        ContentType varchar(20) COLLATE DATABASE_DEFAULT NOT NULL,
        Photo varbinary(max) NOT NULL,
        CreatedBy varchar(20) COLLATE DATABASE_DEFAULT NOT NULL,
        CreatedTS datetime2 NOT NULL CONSTRAINT DF_FG_DefectPhoto_CreatedTS DEFAULT SYSDATETIME(),
        ModifiedBy varchar(20) COLLATE DATABASE_DEFAULT NULL,
        ModifiedTS datetime2 NULL,
        CONSTRAINT CK_FG_DefectPhoto_Type CHECK(ContentType IN('image/jpeg','image/png')),
        CONSTRAINT CK_FG_DefectPhoto_Size CHECK(DATALENGTH(Photo) BETWEEN 20 AND 3145728)
    );
END;

IF OBJECT_ID(N'dbo.FG_DefectPhotoAttachment',N'U') IS NULL
BEGIN
    CREATE TABLE dbo.FG_DefectPhotoAttachment(
        DefectID int NOT NULL,
        PhotoNo tinyint NOT NULL,
        ContentType varchar(20) COLLATE DATABASE_DEFAULT NOT NULL,
        Photo varbinary(max) NOT NULL,
        CreatedBy varchar(20) COLLATE DATABASE_DEFAULT NOT NULL,
        CreatedTS datetime2 NOT NULL CONSTRAINT DF_FG_DefectPhotoAttachment_CreatedTS DEFAULT SYSDATETIME(),
        ModifiedBy varchar(20) COLLATE DATABASE_DEFAULT NULL,
        ModifiedTS datetime2 NULL,
        CONSTRAINT PK_FG_DefectPhotoAttachment PRIMARY KEY(DefectID,PhotoNo),
        CONSTRAINT CK_FG_DefectPhotoAttachment_Number CHECK(PhotoNo BETWEEN 2 AND 5),
        CONSTRAINT CK_FG_DefectPhotoAttachment_Type CHECK(ContentType IN('image/jpeg','image/png')),
        CONSTRAINT CK_FG_DefectPhotoAttachment_Size CHECK(DATALENGTH(Photo) BETWEEN 20 AND 3145728)
    );
END;
GO
