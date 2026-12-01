-- Georgia EOS API 12-01 규격 반영 — PO 조회에 IN_VENDCD, 계획 조회(SIS.EOS_GET_PLAN) 소스 추가
--
-- 1) PO 수집 소스 SW_POSYNC_SOURCE / GEO 설명란에 VEND_PARAM=Y 를 붙인다(없을 때만)
--    → 신 AMES.Api 가 SIS.EOS_GET_PO 본문에 IN_VENDCD 를 넣어 협력사 코드마다 따로 부른다. 그 밖의 값(VENDCD·WINDOW)은 그대로.
-- 2) 일별 구매계획 수집 소스 GEO(고객 SEGA, TYPE=EOS)를 넣는다 — 이미 있으면 설명란·URL 은 건드리지 않는다(MD-26 에서 고친 값 유지)
--      소스  SW_DPSYNC_SOURCE / GEO : SEGA, TYPE=EOS;VENDCD=312598  (협력사 코드 쉼표로 여러 개 가능)
--      URL   SW_DPSYNC_URL    / GEO : http://207.243.80.162/api/data/Query  (인증 없음)
--    응답은 주 단위(WEEK_START_DATE·PLAN_QTY) — 그 주 월요일에 주 계획량을 싣는다(EosPlanMapper).
--
-- 순서: 신 AMES.Api 배포 전에 적용해도 된다 — 구 Api 는 VEND_PARAM 을 무시하고, TYPE=EOS 인 DPSYNC 소스는 CORCD 등이 없어 설정 오류(ERROR)로만 보인다.
-- 재실행 안전. 적용: sqlcmd -C -f 65001 -I -b -d <DB> -i dist\seed_eos_georgia_plan.sql
SET NOCOUNT ON;
SET XACT_ABORT ON;

IF NOT EXISTS (SELECT 1 FROM MD_Customer WHERE CustomerID = 'SEGA')
    THROW 50001, N'고객 SEGA 가 없습니다 — dist/seed_md_customer_seoyon.sql 을 먼저 적용하세요.', 1;
IF NOT EXISTS (SELECT 1 FROM MD_CodeGroup WHERE GroupCode = 'SW_DPSYNC_SOURCE')
    THROW 50002, N'SW_DPSYNC 그룹이 없습니다 — dist/migrate_demand_plan.sql 을 먼저 적용하세요.', 1;

BEGIN TRAN;

-- 1) PO 소스 VEND_PARAM=Y
UPDATE MD_CodeItem
SET    Description = Description + CASE WHEN RIGHT(RTRIM(Description), 1) = ';' THEN '' ELSE ';' END + 'VEND_PARAM=Y',
       ModifiedBy = 'seed', ModifiedTS = SYSDATETIME()
WHERE  GroupCode = 'SW_POSYNC_SOURCE' AND CodeValue = 'GEO'
  AND  Description IS NOT NULL AND Description NOT LIKE '%VEND[_]PARAM=%';

-- 2) 계획 소스 GEO — 없을 때만
MERGE MD_CodeItem AS t
USING (VALUES
    ('SW_DPSYNC_SOURCE_GEO', 'SW_DPSYNC_SOURCE', 'GEO', N'SEOYON E-HWA INTERIOR SYSTEMS GEORGIA, INC', N'SEOYON E-HWA INTERIOR SYSTEMS GEORGIA, INC',
     'SEGA', N'TYPE=EOS;VENDCD=312598'),
    ('SW_DPSYNC_URL_GEO',    'SW_DPSYNC_URL',    'GEO', N'SEOYON E-HWA INTERIOR SYSTEMS GEORGIA, INC PLAN API', N'SEOYON E-HWA INTERIOR SYSTEMS GEORGIA, INC PLAN API',
     NULL, N'http://207.243.80.162/api/data/Query')
) AS s (CodeID, GroupCode, CodeValue, CodeName, CodeNameEn, Attribute1, Description)
ON t.GroupCode = s.GroupCode AND t.CodeValue = s.CodeValue
WHEN NOT MATCHED THEN INSERT (CodeID, GroupCode, CodeValue, CodeName, CodeNameEn, SortOrder, Attribute1, UseFlag, Description, CreatedBy, CreatedTS)
    VALUES (s.CodeID, s.GroupCode, s.CodeValue, s.CodeName, s.CodeNameEn, 2, s.Attribute1, 1, s.Description, 'seed', SYSDATETIME());

COMMIT;

SELECT GroupCode, CodeValue, Attribute1, Description, UseFlag
FROM MD_CodeItem
WHERE (GroupCode = 'SW_POSYNC_SOURCE' AND CodeValue = 'GEO')
   OR (GroupCode IN ('SW_DPSYNC_SOURCE', 'SW_DPSYNC_URL') AND CodeValue = 'GEO')
ORDER BY GroupCode;
