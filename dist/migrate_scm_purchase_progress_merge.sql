SET XACT_ABORT ON;
SET NOCOUNT ON;

-- Keep screen IDs, permission codes and grants. The former progress route redirects to purchase orders.
BEGIN TRANSACTION;
UPDATE dbo.SYS_Screen SET IsVisible=0
WHERE ModuleCode='WEB' AND HRef='scm/order-progress' AND IsVisible<>0;

UPDATE s SET LidLabel=m.Label,SortOrder=m.SortOrder
FROM dbo.SYS_Screen s
JOIN (VALUES ('scm/purchase-orders','SCM-001',1),('scm/delivery-progress','SCM-002',2),
             ('scm/purchase-items','SCM-003',3),('scm/portal-users','SCM-004',4)) m(HRef,Label,SortOrder)
  ON s.HRef=m.HRef
WHERE s.ModuleCode='WEB' AND (ISNULL(s.LidLabel,'')<>m.Label OR ISNULL(s.SortOrder,-1)<>m.SortOrder);
COMMIT;
