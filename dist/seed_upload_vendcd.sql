-- Excel upload vendor code (UPLOAD_VENDCD) - 2026-12-04. Re-runnable.
-- PP-001/PP-002 upload check uses UPLOAD_VENDCD when present, otherwise VENDCD. API collection keeps using VENDCD (EOS = 312598).
-- Savannah(SEMS) 310471, Georgia(GEO) 309224. Run again after seed_eos_*_plan.sql (those rewrite Description).
SET NOCOUNT ON;
UPDATE dbo.MD_CodeItem
SET    Description = CONCAT(Description, N';UPLOAD_VENDCD=', CASE CodeValue WHEN 'SEMS' THEN N'310471' ELSE N'309224' END),
       ModifiedBy = 'seed', ModifiedTS = SYSDATETIME()
WHERE  GroupCode IN ('SW_POSYNC_SOURCE', 'SW_DPSYNC_SOURCE')
  AND  CodeValue IN ('SEMS', 'GEO')
  AND  Description NOT LIKE N'%UPLOAD_VENDCD=%';
PRINT CONCAT('updated=', @@ROWCOUNT);
SELECT GroupCode, CodeValue, Attribute1, Description FROM dbo.MD_CodeItem
WHERE  GroupCode IN ('SW_POSYNC_SOURCE', 'SW_DPSYNC_SOURCE') ORDER BY GroupCode, CodeValue;
