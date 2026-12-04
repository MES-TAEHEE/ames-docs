SET XACT_ABORT ON;
BEGIN TRANSACTION;

IF OBJECT_ID(N'dbo.SYS_PdaBuild', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.SYS_PdaBuild (
        VersionCode int NOT NULL CONSTRAINT PK_SYS_PdaBuild PRIMARY KEY,
        VersionName nvarchar(64) NOT NULL,
        Sha256 char(64) NOT NULL,
        Apk varbinary(max) NOT NULL,
        UploadedBy varchar(20) NOT NULL,
        UploadedAtUtc datetime2(0) NOT NULL CONSTRAINT DF_SYS_PdaBuild_UploadedAt DEFAULT SYSUTCDATETIME(),
        CONSTRAINT CK_SYS_PdaBuild_Version CHECK (VersionCode > 0),
        CONSTRAINT CK_SYS_PdaBuild_ApkSize CHECK (DATALENGTH(Apk) BETWEEN 1 AND 134217728)
    );
END;

UPDATE dbo.SYS_Screen
SET LidLabel = 'SYS-012', SortOrder = 12
WHERE HRef = 'sys/label-printers' AND ModuleCode = 'WEB'
  AND (LidLabel IS NULL OR LidLabel <> 'SYS-012' OR SortOrder IS NULL OR SortOrder <> 12);

IF NOT EXISTS (SELECT 1 FROM dbo.SYS_Screen WHERE ScreenCode = 'SYS-PDA')
BEGIN
    INSERT dbo.SYS_Screen
        (ScreenCode, ModuleCode, ProcessCode, ScreenName, ScreenNameEn, HRef,
         LidLabel, PermissionCriteria, SortOrder, IsVisible, CreatedBy)
    VALUES
        ('SYS-PDA', 'WEB', 'SYS', N'PDA 관리', N'PDA Management', 'sys/pda-management',
         'SYS-011', '__X', 11, 1, 'seed');
END;

INSERT dbo.SYS_RolePermission
    (RoleID, RoleName, ModuleCode, ScreenCode, PermissionLevel, IsSystemRole, EffectiveTS, CreatedBy)
SELECT r.Id, r.Name, 'WEB', 'SYS-PDA', 'RE', 1, SYSDATETIME(), 'seed'
FROM dbo.AspNetRoles r
WHERE r.Id = N'ROLE-SYSADMIN'
  AND NOT EXISTS (SELECT 1 FROM dbo.SYS_RolePermission p WHERE p.RoleID = r.Id AND p.ScreenCode = 'SYS-PDA');

COMMIT;
