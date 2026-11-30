-- ════════════════════════════════════════════════════════════════════════
--  migrate_pp_mrp_onorder_breakdown.sql
--  PP-005 MRP 결과 스냅샷에 발주중 내역 컬럼 (11-27)
--
--  PP_MRPResult.OnOrderQty(발주중) = PoOpenQty + PrOpenQty 의 내역을 실행 시점 값으로 남긴다.
--    PoOrderQty    : 발주중으로 센 PO 라인(Open·Partial, 미입고 남음)의 발주 수량 합
--    PoReceivedQty : 같은 라인의 입고 수량 합
--    PoOpenQty     : 미입고 = PoOrderQty − PoReceivedQty
--    PrOpenQty     : SAP PO 번호 없는 Draft·Sent·Approved 구매요청 수량
--  옛 실행 행은 NULL(화면 「—」). 계산식·부족량은 바뀌지 않는다.
--
--  ALTER ADD 라 감사 컬럼 뒤로 가므로 적용 뒤 dist/migrate_audit_columns_last.sql 을 다시 돌린다.
--  순서: 이 마이그레이션 → 신 Web 바이너리(없으면 MRP 화면·실행이 Invalid column name 으로 실패).
--  규칙: 외래키 없음 · 재실행 안전.
--  적용:  sqlcmd -S <서버> -d <DB> -f 65001 -I -b -i dist/migrate_pp_mrp_onorder_breakdown.sql
-- ════════════════════════════════════════════════════════════════════════
SET NOCOUNT ON;
SET XACT_ABORT ON;
GO

IF COL_LENGTH('dbo.PP_MRPResult', 'PoOrderQty') IS NULL
    ALTER TABLE dbo.PP_MRPResult ADD PoOrderQty decimal(14,3) NULL;
GO
IF COL_LENGTH('dbo.PP_MRPResult', 'PoReceivedQty') IS NULL
    ALTER TABLE dbo.PP_MRPResult ADD PoReceivedQty decimal(14,3) NULL;
GO
IF COL_LENGTH('dbo.PP_MRPResult', 'PoOpenQty') IS NULL
    ALTER TABLE dbo.PP_MRPResult ADD PoOpenQty decimal(14,3) NULL;
GO
IF COL_LENGTH('dbo.PP_MRPResult', 'PrOpenQty') IS NULL
    ALTER TABLE dbo.PP_MRPResult ADD PrOpenQty decimal(14,3) NULL;
GO
PRINT 'PP_MRPResult on-order breakdown columns ready — run migrate_audit_columns_last.sql next';
GO
