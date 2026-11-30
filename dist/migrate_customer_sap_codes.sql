-- ============================================================================
-- migrate_customer_sap_codes.sql (11-30)
-- 고객 ID 를 SAP B1 거래처 코드로 통일한다 — 임시로 만든 AMES 고객(CUS-*)을 SAP 에서 받은 고객으로 바꾸고 옛 고객은 지운다.
--   CUS-SAV → SESV (SEOYON E-HWA MANUFACTURING SAVANNAH, INC)
--   CUS-GEO → SEGA (SEOYON E-HWA INTERIOR SYSTEMS GEORGIA, INC)
--   CUS-AUB → SEAU (SEOYON E-HWA MANUFACTURING AUBURN)   ※ 참조만 옮기고 옛 고객 행은 지우지 않는다(운영엔 없음)
-- 함께 바꾸는 것
--   · 이름에 'Cust' 가 든 문자 컬럼 중 값이 옛 고객 ID 인 것 전부(수주·출하·DCR·팔레트·수요계획·예측·업로드 배치·반품 …)
--   · 공통코드 SW_POSYNC_SOURCE · SW_DPSYNC_SOURCE 의 Attribute1(연동 소스의 고객)
--   · LOT 에 저장된 라벨 고객 코드 PR_ImgLot · PR_PntLot.CustomerCode (SAV→SESV, GEO→SEGA, AUB→SEAU) — 출하 FIFO 고객 매칭용
--   · SYS_Config SAP_IF_CARDCODE_CUS-* 삭제(새 고객은 SAP 고객(SAPFlag=1)이라 고객 ID 그대로 B1 거래처 코드)
-- 새 고객(SESV·SEGA·SEAU)이 MD_Customer 에 있어야 한다(SAP 고객 수신으로 들어온다) — 없으면 아무것도 바꾸지 않고 중단.
-- 재실행 안전: 옛 값이 없으면 아무 일도 하지 않는다. 감사 로그·SAP 송신 이력(JSON)은 당시 기록이라 바꾸지 않는다.
-- 적용: sqlcmd -S <서버> -d <DB> -f 65001 -I -b -i dist/migrate_customer_sap_codes.sql
-- ============================================================================
SET NOCOUNT ON;
SET XACT_ABORT ON;

IF OBJECT_ID('tempdb..#CustMap') IS NOT NULL DROP TABLE #CustMap;
CREATE TABLE #CustMap (OldId varchar(20) COLLATE DATABASE_DEFAULT PRIMARY KEY, NewId varchar(20) COLLATE DATABASE_DEFAULT NOT NULL,
                       OldCode varchar(20) COLLATE DATABASE_DEFAULT NOT NULL, DropOld bit NOT NULL);
INSERT #CustMap VALUES ('CUS-SAV', 'SESV', 'SAV', 1), ('CUS-GEO', 'SEGA', 'GEO', 1), ('CUS-AUB', 'SEAU', 'AUB', 0);

IF EXISTS (SELECT 1 FROM #CustMap m WHERE NOT EXISTS (SELECT 1 FROM dbo.MD_Customer c WHERE c.CustomerID = m.NewId))
    THROW 50201, N'새 고객(SESV·SEGA·SEAU) 중 MD_Customer 에 없는 것이 있다 — SAP 고객 수신을 먼저 돌리세요.', 1;

-- 유일 키 충돌(같은 고객·품번·날짜) 미리 확인 — 있으면 사람이 정리해야 한다
IF EXISTS (SELECT 1 FROM dbo.PP_DemandPlan a JOIN #CustMap m ON m.OldId = a.CustomerID
           JOIN dbo.PP_DemandPlan b ON b.CustomerID = m.NewId AND b.ItemNo = a.ItemNo AND b.PlanDate = a.PlanDate)
    THROW 50202, N'PP_DemandPlan 에 옛·새 고객의 같은 품번·날짜 행이 함께 있다 — 정리 후 다시 실행.', 1;
IF EXISTS (SELECT 1 FROM dbo.PP_Forecast a JOIN #CustMap m ON m.OldId = a.CustomerID
           JOIN dbo.PP_Forecast b ON b.CustomerID = m.NewId AND b.ItemNo = a.ItemNo AND b.WeekStartDate = a.WeekStartDate)
    THROW 50203, N'PP_Forecast 에 옛·새 고객의 같은 품번·주 행이 함께 있다 — 정리 후 다시 실행.', 1;

BEGIN TRAN;

-- 1) 'Cust' 컬럼의 옛 고객 ID → 새 ID (MD_Customer 자신은 제외)
DECLARE @t sysname, @c sysname, @sql nvarchar(max), @n int;
DECLARE cur CURSOR LOCAL FAST_FORWARD FOR
    SELECT c.TABLE_NAME, c.COLUMN_NAME
    FROM   INFORMATION_SCHEMA.COLUMNS c
    JOIN   INFORMATION_SCHEMA.TABLES x ON x.TABLE_SCHEMA = c.TABLE_SCHEMA AND x.TABLE_NAME = c.TABLE_NAME AND x.TABLE_TYPE = 'BASE TABLE'
    WHERE  c.TABLE_SCHEMA = 'dbo' AND c.COLUMN_NAME LIKE '%Cust%'
      AND  c.DATA_TYPE IN ('varchar', 'nvarchar', 'char', 'nchar') AND c.CHARACTER_MAXIMUM_LENGTH BETWEEN 7 AND 200
      AND  NOT (c.TABLE_NAME = 'MD_Customer' AND c.COLUMN_NAME = 'CustomerID');
OPEN cur; FETCH NEXT FROM cur INTO @t, @c;
WHILE @@FETCH_STATUS = 0
BEGIN
    SET @sql = N'UPDATE x SET ' + QUOTENAME(@c) + N' = m.NewId FROM dbo.' + QUOTENAME(@t) + N' x JOIN #CustMap m ON m.OldId = x.'
             + QUOTENAME(@c) + N' COLLATE DATABASE_DEFAULT; SET @n = @@ROWCOUNT;';
    SET @n = 0;
    EXEC sp_executesql @sql, N'@n int OUTPUT', @n = @n OUTPUT;
    IF @n > 0 PRINT CONCAT(@t, '.', @c, ' : ', @n);
    FETCH NEXT FROM cur INTO @t, @c;
END
CLOSE cur; DEALLOCATE cur;

-- 2) 연동 소스 공통코드의 고객
UPDATE i SET Attribute1 = m.NewId, ModifiedBy = 'MIGRATE', ModifiedTS = SYSDATETIME()
FROM dbo.MD_CodeItem i JOIN #CustMap m ON m.OldId = i.Attribute1 COLLATE DATABASE_DEFAULT
WHERE i.GroupCode IN ('SW_POSYNC_SOURCE', 'SW_DPSYNC_SOURCE');
IF @@ROWCOUNT > 0 PRINT 'MD_CodeItem.Attribute1 (SW_POSYNC/DPSYNC_SOURCE) 갱신';

-- 2-1) 연동 소스 이름(PP-002 「API 가져오기」 소스 선택에 보이는 이름) = 연결된 고객의 이름. URL 행은 같은 키 소스 고객 이름 + PO API / MIP API
UPDATE i SET CodeName = c.CustomerName, CodeNameEn = c.CustomerName, ModifiedBy = 'MIGRATE', ModifiedTS = SYSDATETIME()
FROM dbo.MD_CodeItem i JOIN #CustMap m ON m.NewId = i.Attribute1 COLLATE DATABASE_DEFAULT
JOIN dbo.MD_Customer c ON c.CustomerID = m.NewId
WHERE i.GroupCode IN ('SW_POSYNC_SOURCE', 'SW_DPSYNC_SOURCE') AND ISNULL(i.CodeName, N'') <> c.CustomerName;
PRINT CONCAT('연동 소스 이름 : ', @@ROWCOUNT);
UPDATE u SET CodeName = LEFT(c.CustomerName + CASE u.GroupCode WHEN 'SW_POSYNC_URL' THEN N' PO API' ELSE N' MIP API' END, 80),
             CodeNameEn = LEFT(c.CustomerName + CASE u.GroupCode WHEN 'SW_POSYNC_URL' THEN N' PO API' ELSE N' MIP API' END, 80),
             ModifiedBy = 'MIGRATE', ModifiedTS = SYSDATETIME()
FROM dbo.MD_CodeItem u
JOIN dbo.MD_CodeItem s ON s.GroupCode = CASE u.GroupCode WHEN 'SW_POSYNC_URL' THEN 'SW_POSYNC_SOURCE' ELSE 'SW_DPSYNC_SOURCE' END AND s.CodeValue = u.CodeValue
JOIN #CustMap m ON m.NewId = s.Attribute1 COLLATE DATABASE_DEFAULT
JOIN dbo.MD_Customer c ON c.CustomerID = m.NewId
WHERE u.GroupCode IN ('SW_POSYNC_URL', 'SW_DPSYNC_URL')
  AND ISNULL(u.CodeName, N'') <> LEFT(c.CustomerName + CASE u.GroupCode WHEN 'SW_POSYNC_URL' THEN N' PO API' ELSE N' MIP API' END, 80);
PRINT CONCAT('연동 URL 이름 : ', @@ROWCOUNT);

-- 3) LOT 의 라벨 고객 코드(옛 고객의 CustomerCode) → 새 고객의 CustomerCode
UPDATE l SET CustomerCode = n.CustomerCode
FROM dbo.PR_ImgLot l JOIN #CustMap m ON m.OldCode = l.CustomerCode COLLATE DATABASE_DEFAULT
JOIN dbo.MD_Customer n ON n.CustomerID = m.NewId;
PRINT CONCAT('PR_ImgLot.CustomerCode : ', @@ROWCOUNT);
IF COL_LENGTH('dbo.PR_PntLot', 'CustomerCode') IS NOT NULL
    EXEC (N'UPDATE l SET CustomerCode = n.CustomerCode FROM dbo.PR_PntLot l JOIN #CustMap m ON m.OldCode = l.CustomerCode COLLATE DATABASE_DEFAULT
            JOIN dbo.MD_Customer n ON n.CustomerID = m.NewId; PRINT CONCAT(''PR_PntLot.CustomerCode : '', @@ROWCOUNT);');

-- 4) 옛 고객용 B1 거래처 매핑 설정은 필요 없다
DELETE dbo.SYS_Config WHERE ConfigKey IN (SELECT 'SAP_IF_CARDCODE_' + OldId FROM #CustMap);

-- 5) 옛 고객 삭제(CUS-SAV·CUS-GEO) — 남은 참조가 있으면 중단
SELECT @n = 0;
DECLARE cur2 CURSOR LOCAL FAST_FORWARD FOR
    SELECT c.TABLE_NAME, c.COLUMN_NAME FROM INFORMATION_SCHEMA.COLUMNS c
    JOIN INFORMATION_SCHEMA.TABLES x ON x.TABLE_SCHEMA = c.TABLE_SCHEMA AND x.TABLE_NAME = c.TABLE_NAME AND x.TABLE_TYPE = 'BASE TABLE'
    WHERE c.TABLE_SCHEMA = 'dbo' AND c.COLUMN_NAME LIKE '%Cust%' AND c.DATA_TYPE IN ('varchar', 'nvarchar', 'char', 'nchar')
      AND c.CHARACTER_MAXIMUM_LENGTH BETWEEN 7 AND 200 AND NOT (c.TABLE_NAME = 'MD_Customer' AND c.COLUMN_NAME = 'CustomerID');
OPEN cur2; FETCH NEXT FROM cur2 INTO @t, @c;
WHILE @@FETCH_STATUS = 0
BEGIN
    DECLARE @k int = 0;
    SET @sql = N'SELECT @k = COUNT(*) FROM dbo.' + QUOTENAME(@t) + N' x JOIN #CustMap m ON m.OldId = x.' + QUOTENAME(@c) + N' COLLATE DATABASE_DEFAULT WHERE m.DropOld = 1;';
    EXEC sp_executesql @sql, N'@k int OUTPUT', @k = @k OUTPUT;
    SET @n += @k;
    FETCH NEXT FROM cur2 INTO @t, @c;
END
CLOSE cur2; DEALLOCATE cur2;
IF @n > 0 OR EXISTS (SELECT 1 FROM dbo.MD_CodeItem i JOIN #CustMap m ON m.OldId = i.Attribute1 COLLATE DATABASE_DEFAULT WHERE m.DropOld = 1)
    THROW 50204, N'옛 고객(CUS-SAV·CUS-GEO)을 아직 참조하는 행이 있다 — 삭제하지 않고 되돌림.', 1;

DELETE c FROM dbo.MD_Customer c JOIN #CustMap m ON m.OldId = c.CustomerID WHERE m.DropOld = 1;
PRINT CONCAT('MD_Customer 옛 고객 삭제 : ', @@ROWCOUNT);

COMMIT;
DROP TABLE #CustMap;
