-- 레진 KG → G 원상복구(11-30) — convert_resin_g_to_kg.sql(11-30 12:57 운영 적용)의 정확한 역연산.
-- 대상은 그 전환이 SYS_AuditLog(TargetID='RESIN-G-KG')에 남긴 14개 품목 중 지금 DefaultUOM 이 KG 인 것만 — 다시 돌려도 안전(이미 G 면 아무것도 안 함).
-- 수량 ×1000, 단위당 가격 ÷1000, 단위 코드 KG → G. SAP(B1) 품목 단위가 G 라 MES 도 G 로 맞춘다.
-- 실행: sqlcmd -f 65001 -I -b -i revert_resin_kg_to_g.sql
SET NOCOUNT ON;
SET XACT_ABORT ON;

IF OBJECT_ID('tempdb..#Resin') IS NOT NULL DROP TABLE #Resin;
SELECT DISTINCT j.ItemNo COLLATE DATABASE_DEFAULT AS ItemNo INTO #Resin
  FROM dbo.SYS_AuditLog a CROSS APPLY OPENJSON(a.AfterValueJSON) WITH (ItemNo varchar(40)) j
 WHERE a.TargetID = 'RESIN-G-KG';
DELETE FROM #Resin WHERE ItemNo NOT IN (SELECT ItemNo FROM dbo.MD_Item WHERE UPPER(DefaultUOM) = 'KG');

IF NOT EXISTS (SELECT 1 FROM #Resin) BEGIN SELECT 0 AS RevertedItems; RETURN; END;
IF NOT EXISTS (SELECT 1 FROM dbo.MD_Uom WHERE UOMCode = 'G' AND ActiveFlag = 1)
    THROW 52023, 'An active G unit is required.', 1;

IF OBJECT_ID('tempdb..#ResinPo') IS NOT NULL DROP TABLE #ResinPo;
SELECT PoID INTO #ResinPo FROM dbo.WH_PurchaseOrder WHERE ItemNo IN (SELECT ItemNo FROM #Resin) AND UPPER(UnitCode) = 'KG';

BEGIN TRANSACTION;

UPDATE dbo.MD_Item SET MinStock = MinStock * 1000, MaxStock = MaxStock * 1000, SafetyStock = SafetyStock * 1000,
       UnitCost = UnitCost / 1000, DefaultUOM = 'G'
 WHERE ItemNo IN (SELECT ItemNo FROM #Resin);
IF COL_LENGTH('dbo.MD_Item', 'PoMinStock') IS NOT NULL
    EXEC(N'UPDATE dbo.MD_Item SET PoMinStock = PoMinStock * 1000 WHERE ItemNo IN (SELECT ItemNo FROM #Resin);');

UPDATE dbo.MD_Bom SET QtyPer = QtyPer * 1000, UOM = 'G' WHERE CompItemNo IN (SELECT ItemNo FROM #Resin);
UPDATE dbo.WH_Inventory SET Qty = Qty * 1000 WHERE PartNo IN (SELECT ItemNo FROM #Resin);
UPDATE dbo.WH_InventoryTransaction SET QtyBefore = QtyBefore * 1000, QtyChange = QtyChange * 1000, QtyAfter = QtyAfter * 1000
 WHERE PartNo IN (SELECT ItemNo FROM #Resin);
UPDATE dbo.WH_PickSlip SET DemandQty = DemandQty * 1000, PickedQty = PickedQty * 1000 WHERE ItemNo IN (SELECT ItemNo FROM #Resin);
UPDATE dbo.WH_PurchaseOrder SET OrderQty = OrderQty * 1000, ReceivedQty = ReceivedQty * 1000, UnitPrice = UnitPrice / 1000, UnitCode = 'G'
 WHERE PoID IN (SELECT PoID FROM #ResinPo);
UPDATE dbo.SCM_DeliveryLine SET Quantity = Quantity * 1000, ReceivedQty = ReceivedQty * 1000, PackingQty = PackingQty * 1000
 WHERE PoID IN (SELECT PoID FROM #ResinPo);
UPDATE dbo.SCM_DeliveryBox SET Quantity = Quantity * 1000, PackingQty = PackingQty * 1000, UnitCode = 'G'
 WHERE ItemNo IN (SELECT ItemNo FROM #Resin) AND UPPER(UnitCode) = 'KG';
UPDATE dbo.SCM_ItemVendor SET PackingQty = PackingQty * 1000, PackingUnitCode = 'G'
 WHERE ItemNo IN (SELECT ItemNo FROM #Resin) AND UPPER(PackingUnitCode) = 'KG';
IF OBJECT_ID('dbo.SCM_PurchasePolicy', 'U') IS NOT NULL
    UPDATE dbo.SCM_PurchasePolicy SET MinimumOrderQty = MinimumOrderQty * 1000 WHERE ItemNo IN (SELECT ItemNo FROM #Resin);
UPDATE dbo.MD_Location     SET MinimumQty = MinimumQty * 1000 WHERE PartNo IN (SELECT ItemNo FROM #Resin);
UPDATE dbo.MD_LocationPart SET MinimumQty = MinimumQty * 1000 WHERE PartNo IN (SELECT ItemNo FROM #Resin);
UPDATE dbo.PP_MRPResult SET RequiredQty = RequiredQty * 1000, StockQty = StockQty * 1000, OnOrderQty = OnOrderQty * 1000, ShortageQty = ShortageQty * 1000
 WHERE ItemNo IN (SELECT ItemNo FROM #Resin);
UPDATE dbo.PP_MRPResultWo SET RequiredQty = RequiredQty * 1000 WHERE ItemNo IN (SELECT ItemNo FROM #Resin);
UPDATE dbo.PP_PurchaseRequest SET RequiredQty = RequiredQty * 1000 WHERE ItemNo IN (SELECT ItemNo FROM #Resin);

INSERT dbo.SYS_AuditLog(EventTS, ActorUserID, ModuleCode, ScreenCode, ActionType, TargetEntity, TargetID, AfterValueJSON, Result, Note, CreatedBy, CreatedTS)
VALUES (SYSDATETIME(), N'SYSTEM', 'MD', 'MD-003', 'UPDATE', 'MD_Item', 'RESIN-KG-G',
        (SELECT ItemNo FROM #Resin FOR JSON PATH), 'OK',
        N'Reverted resin kg to g (SAP item master unit is G): quantities x1000, per-unit prices /1000.', 'SYSTEM', SYSDATETIME());

COMMIT TRANSACTION;
SELECT COUNT(*) AS RevertedItems FROM #Resin;
