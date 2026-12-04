-- ============================================================
-- MD-034 팔레트 「강제 비움」 — 승인(A) 기능을 연다 (2026-12-04)
--  1) SYS_Screen MD-034 기본 권한 '__X' → '___' (승인 기능 있음)
--  2) 시스템 관리자 역할 REX → REA
--  그 밖의 역할은 SYS-004 에서 승인(A)을 따로 준다.
--  재실행 안전. 실행: sqlcmd -f 65001 -I -b
-- ============================================================
SET NOCOUNT ON;

UPDATE dbo.SYS_Screen
SET    PermissionCriteria = '___', ModifiedBy = 'seed', ModifiedTS = SYSDATETIME()
WHERE  ScreenCode = 'MD-034' AND PermissionCriteria <> '___';

UPDATE dbo.SYS_RolePermission
SET    PermissionLevel = 'REA', ModifiedBy = 'seed', ModifiedTS = SYSDATETIME()
WHERE  RoleID = N'ROLE-SYSADMIN' AND ScreenCode = 'MD-034' AND PermissionLevel <> 'REA';

SELECT s.ScreenCode, s.PermissionCriteria, p.RoleName, p.PermissionLevel
FROM   dbo.SYS_Screen s
LEFT JOIN dbo.SYS_RolePermission p ON p.ScreenCode = s.ScreenCode AND p.RoleID = N'ROLE-SYSADMIN'
WHERE  s.ScreenCode = 'MD-034';
GO
