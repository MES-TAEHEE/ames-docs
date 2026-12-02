-- Savannah EOS 12-02 규격 — 주 계획 조회(SIS.EOS_GET_WEEKLY_PLAN) 소스 SEMS 를 SRM 임시값에서 EOS 로, PO 조회에 IN_VENDCD(VEND_PARAM=Y)
--
--   소스  SW_DPSYNC_SOURCE / SEMS : SESV, TYPE=EOS;VENDCD=312598;SQL=SIS.EOS_GET_WEEKLY_PLAN;DATE_PARAM=IN_STD_DATE
--   URL   SW_DPSYNC_URL    / SEMS : https://exapi.seoyonehsav.com/eos/api/data/Query  (PO 조회와 같은 주소, 인증 없음)
--   본문은 IN_STD_DATE(기준일)·IN_VENDCD·OUT_CURSOR. 협력사 코드 312598 은 Georgia·Savannah 공통(EOS 발주처).
--
-- 아직 TYPE=EOS 가 아닐 때만 고친다(SRM 임시값 CORCD=…·srm.example.invalid) — 이미 EOS 로 고친 값은 건드리지 않는다.
-- 순서: DATE_PARAM 을 읽는 신 AMES.Api(12-02) 와 함께. 구 Api 는 IN_PLAN_DATE 로 보내 빈 응답(0건 OK)이 된다.
-- 재실행 안전. 적용: sqlcmd -C -f 65001 -I -b -d <DB> -i dist\seed_eos_savannah_plan.sql
SET NOCOUNT ON;
SET XACT_ABORT ON;

IF NOT EXISTS (SELECT 1 FROM MD_CodeGroup WHERE GroupCode = 'SW_DPSYNC_SOURCE')
    THROW 50002, N'SW_DPSYNC 그룹이 없습니다 — dist/migrate_demand_plan.sql 을 먼저 적용하세요.', 1;

BEGIN TRAN;

-- PO 수집 소스 SEMS — Savannah SIS.EOS_GET_PO 도 IN_VENDCD 를 받는다(12-02 규격, IN_DATE_FROM·IN_DATE_TO·IN_VENDCD). 없을 때만 VEND_PARAM=Y
UPDATE MD_CodeItem
SET    Description = Description + CASE WHEN RIGHT(RTRIM(Description), 1) = ';' THEN '' ELSE ';' END + 'VEND_PARAM=Y',
       ModifiedBy = 'seed', ModifiedTS = SYSDATETIME()
WHERE  GroupCode = 'SW_POSYNC_SOURCE' AND CodeValue = 'SEMS'
  AND  Description IS NOT NULL AND Description NOT LIKE '%VEND[_]PARAM=%';

UPDATE MD_CodeItem
SET    Description = N'TYPE=EOS;VENDCD=312598;SQL=SIS.EOS_GET_WEEKLY_PLAN;DATE_PARAM=IN_STD_DATE',
       ModifiedBy = 'seed', ModifiedTS = SYSDATETIME()
WHERE  GroupCode = 'SW_DPSYNC_SOURCE' AND CodeValue = 'SEMS'
  AND  ISNULL(Description, '') NOT LIKE '%TYPE=EOS%';

UPDATE MD_CodeItem
SET    Description = N'https://exapi.seoyonehsav.com/eos/api/data/Query',
       ModifiedBy = 'seed', ModifiedTS = SYSDATETIME()
WHERE  GroupCode = 'SW_DPSYNC_URL' AND CodeValue = 'SEMS'
  AND  ISNULL(Description, '') NOT LIKE '%/eos/api/data/Query%';

-- 소스가 아예 없으면 넣는다
MERGE MD_CodeItem AS t
USING (VALUES
    ('SW_DPSYNC_SOURCE_SEMS', 'SW_DPSYNC_SOURCE', 'SEMS', N'SEOYON E-HWA AUTOMOTIVE SAVANNAH', N'SEOYON E-HWA AUTOMOTIVE SAVANNAH',
     'SESV', N'TYPE=EOS;VENDCD=312598;SQL=SIS.EOS_GET_WEEKLY_PLAN;DATE_PARAM=IN_STD_DATE'),
    ('SW_DPSYNC_URL_SEMS',    'SW_DPSYNC_URL',    'SEMS', N'SEOYON E-HWA AUTOMOTIVE SAVANNAH PLAN API', N'SEOYON E-HWA AUTOMOTIVE SAVANNAH PLAN API',
     NULL, N'https://exapi.seoyonehsav.com/eos/api/data/Query')
) AS s (CodeID, GroupCode, CodeValue, CodeName, CodeNameEn, Attribute1, Description)
ON t.GroupCode = s.GroupCode AND t.CodeValue = s.CodeValue
WHEN NOT MATCHED THEN INSERT (CodeID, GroupCode, CodeValue, CodeName, CodeNameEn, SortOrder, Attribute1, UseFlag, Description, CreatedBy, CreatedTS)
    VALUES (s.CodeID, s.GroupCode, s.CodeValue, s.CodeName, s.CodeNameEn, 1, s.Attribute1, 1, s.Description, 'seed', SYSDATETIME());

COMMIT;

SELECT GroupCode, CodeValue, Attribute1, Description, UseFlag
FROM MD_CodeItem
WHERE GroupCode IN ('SW_DPSYNC_SOURCE', 'SW_DPSYNC_URL', 'SW_POSYNC_SOURCE')
ORDER BY CodeValue, GroupCode;
