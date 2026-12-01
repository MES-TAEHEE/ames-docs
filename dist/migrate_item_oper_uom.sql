-- ════════════════════════════════════════════════════════════════════════
-- migrate_item_oper_uom.sql  (11-30)
-- MD_Item.OperUOM — 운영용 UOM. 저장·SAP 송수신 단위는 기본 UOM(DefaultUOM = SAP 품목 단위) 그대로이고,
-- 화면(우선 SCM 발주 계획)이 이 단위로 환산해 보여 주고 입력받는다. 비어 있으면 기본 UOM 을 쓴다.
-- 기본 UOM 과 호환되는 단위만(MD_Uom 의 같은 기준 단위 — 예: G ↔ KG) — 코드(MasterDataRepository.NormalizeOperUom)가 검사한다.
-- WH_PurchaseOrder.UnitPrice 는 decimal(18,8) 로 넓힌다(G 단가).
-- 레진 중 기본 UOM 이 G 인 품목은 운영용 UOM 을 KG 로 채운다(비어 있을 때만).
-- 재실행 안전. 적용: sqlcmd -f 65001 -I -b -i dist\migrate_item_oper_uom.sql → 끝에 migrate_audit_columns_last.sql
-- 신 바이너리(Web)보다 먼저 적용 — 없으면 품목 조회가 Invalid column name 'OperUOM' 으로 실패한다.
-- ════════════════════════════════════════════════════════════════════════
SET NOCOUNT ON;
SET XACT_ABORT ON;
GO
IF COL_LENGTH('dbo.MD_Item', 'OperUOM') IS NULL
    ALTER TABLE dbo.MD_Item ADD OperUOM varchar(10) COLLATE DATABASE_DEFAULT NULL;
GO
-- PO 단가를 운영 단위에서 기본 단위로 바꿔 저장할 때(예: 3.25/KG → 0.00325/G) 소수 4자리로는 금액이 틀어진다 — 8자리로 넓힌다(NULL 여부 유지).
DECLARE @scale int = (SELECT scale FROM sys.columns WHERE object_id = OBJECT_ID('dbo.WH_PurchaseOrder') AND name = 'UnitPrice');
IF @scale IS NOT NULL AND @scale < 8
BEGIN
    DECLARE @nullable bit = (SELECT is_nullable FROM sys.columns WHERE object_id = OBJECT_ID('dbo.WH_PurchaseOrder') AND name = 'UnitPrice');
    DECLARE @sql nvarchar(200) = N'ALTER TABLE dbo.WH_PurchaseOrder ALTER COLUMN UnitPrice decimal(18,8) ' + CASE WHEN @nullable = 1 THEN N'NULL' ELSE N'NOT NULL' END + N';';
    EXEC (@sql);
END;
GO
UPDATE dbo.MD_Item SET OperUOM = 'KG'
 WHERE OperUOM IS NULL AND UPPER(LTRIM(RTRIM(ItemCategory))) = 'RESIN' AND UPPER(LTRIM(RTRIM(DefaultUOM))) = 'G'
   AND EXISTS (SELECT 1 FROM dbo.MD_Uom WHERE UOMCode = 'KG' AND BaseUOM = 'G');
SELECT ItemNo, DefaultUOM, OperUOM FROM dbo.MD_Item WHERE OperUOM IS NOT NULL ORDER BY ItemNo;
GO
