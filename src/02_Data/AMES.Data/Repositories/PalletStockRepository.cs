using AMES.Data.Connection;
using AMES.Data.Services;
using Microsoft.Data.SqlClient;

namespace AMES.Data.Repositories;

/// <summary>
/// POP INJ/IMG 확정 때 OK 제품(1 LOT = 1 EA)을 스캔한 팔레트에 싣는다(2026-10-21 사용자 결정).
/// WH_Inventory 의 팔레트 묶음 규칙(SCM 케이스·PDA 출고와 같음)을 따른다 — 머리 행(LotNo = 팔레트 번호, UnitType PALLET, Qty 0)
/// 아래 제품 행(ParentLotNo = PalletNo = 팔레트 번호, UnitType PART, Qty 1, LocationNo NULL = 미배정 — PDA FG 입고가 위치를 준다).
/// 적재 판정은 확정 트랜잭션 안에서 MD_Pallet 행을 잠그고 하므로 두 터미널이 같은 팔레트에 동시에 실어도 적입수량을 넘지 않는다.
/// 실린 수 = 그 팔레트 자식 행 중 Qty &gt; 0 인 것을 품번별로 센 것 — 출고(OUT)되면 0 이 되고 회수 뒤 다시 쓸 수 있다.
/// 형제 품번(같은 활성 금형·색상의 MD_MoldItem 품번)은 함께 실릴 수 있고 적입수량은 품번마다 따로 센다(<see cref="PalletLoadRules"/>).
/// </summary>
public sealed class PalletStockRepository
{
    public const string ConfirmSourceType = "PROD_CONFIRM";
    public const string ReworkSourceType = "PROD_REWORK";
    public const string CoreUseSourceType = "IMG_CORE";
    public const string CoreVoidSourceType = "IMG_VOID";
    /// <summary>라인 불량 팝업 등록이 팔레트에서 뺀 LOT 의 OUT 거래 SourceType(SourceID = 그 LotID).</summary>
    public const string DefectSourceType  = "POP_DEFECT";
    /// <summary>재작업 스테이션 폐기가 팔레트에서 뺀 LOT 의 OUT 거래 SourceType — 불량 등록이 이미 뺐으면 아무것도 쓰지 않는 안전망.</summary>
    public const string ScrapSourceType   = "POP_SCRAP";

    /// <summary>
    /// <see cref="Unload"/> 결과 — <paramref name="Removed"/> 면 재고 행이 있어서 지웠고, <paramref name="LocationNo"/> 가 있으면
    /// 그 행이 이미 PDA FG 입고로 위치를 받은 뒤였다(창고 재고에서 빠졌으니 화면이 경고한다).
    /// </summary>
    public sealed record PalletUnloadResult(bool Removed, string? PalletNo, string? LocationNo)
    {
        public static readonly PalletUnloadResult None = new(false, null, null);
        public bool WasLocated => Removed && !string.IsNullOrEmpty(LocationNo);
    }

    readonly AmesConnectionFactory _factory;
    public PalletStockRepository(AmesConnectionFactory factory) => _factory = factory;

    /// <param name="ItemNo">판정 기준 품번(화면이 고른 품번) — 적입수량·칩 문구가 이 품번 기준. 없으면 null.</param>
    /// <param name="PalletQty">그 품번의 적입수량(MD_Item.PalletQty) — 품번을 안 넘겼거나 없으면 null.</param>
    /// <param name="Inputs">이 팔레트에 실린 품번 중 ItemNo 의 투입품(BOM 직접 자식) — 있으면 「꺼내 쓰는 팔레트」(12-02, IMG·PNT 가 INJ 팔레트에서 꺼내 쓴다).</param>
    public sealed record PalletStatus(string PalletNo, PalletLoadRules.PalletState State, string? ItemNo, int? PalletQty, PalletLoadOutcome Outcome,
                                      IReadOnlyList<string>? Inputs = null)
    {
        public bool IsFull => PalletLoadRules.IsFull(ItemNo is null ? State.TotalCount : State.CountOf(ItemNo), PalletQty);
        public string CapacityText => PalletLoadRules.CapacityText(State, ItemNo ?? string.Empty, PalletQty);
        public IReadOnlyList<string> InputParts => Inputs ?? Array.Empty<string>();
        public bool IsSource => InputParts.Count > 0;
        /// <summary>남은 투입품 수(꺼내 쓰는 팔레트 칩).</summary>
        public int InputCount => InputParts.Sum(State.CountOf);
    }

    /// <summary>화면 칩·팔레트 스캔용 조회(잠금 없음). itemNo 가 있으면 그 품번 기준 적재 가능 여부까지 낸다.</summary>
    public PalletStatus Inspect(string palletNo, string? itemNo)
    {
        var no = PalletLoadRules.NormalizePalletNo(palletNo) ?? string.Empty;
        using var conn = _factory.OpenConnection();
        var state = ReadState(conn, null, no);
        if (string.IsNullOrEmpty(itemNo))
        {
            // 고른 품번이 없으면 실린 첫 품번 기준으로 보여 준다(칩 전용 — 적재 판정은 LOT 품번으로 다시 한다)
            var first = state.Loaded.Where(kv => kv.Value > 0).OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                                    .Select(kv => kv.Key).FirstOrDefault();
            var q0 = first is null ? null : ReadPalletQty(conn, null, first);
            var o0 = PalletLoadRules.Check(state, first ?? string.Empty, q0, first is null ? EmptySet : ReadSiblings(conn, null, first));
            return new PalletStatus(no, state, first, q0, o0);
        }
        var qty = ReadPalletQty(conn, null, itemNo);
        var inputs = ReadInputs(conn, null, itemNo);
        var outcome = PalletLoadRules.Check(state, itemNo, qty, Allowed(ReadSiblings(conn, null, itemNo), inputs));
        return new PalletStatus(no, state, itemNo, qty, outcome, LoadedInputs(state, inputs));
    }

    /// <summary>오프라인 사본용 팔레트 한 줄 — 사용 중이고 출고되지 않은 팔레트와 품번별 실린 수.</summary>
    public sealed record OfflinePalletRow(string PalletNo, bool Active, bool Shipped, Dictionary<string, int> Loaded);

    /// <summary>오프라인 사본용 품번 규칙 — 적입수량과 함께 실릴 수 있는 형제 품번(자기 자신 포함), 투입품(BOM 직접 자식, 12-02).</summary>
    public sealed record OfflineItemRule(int? PalletQty, string[] Siblings, string[]? Inputs = null);

    /// <summary>
    /// 오프라인 사본용: 사용 중(ActiveFlag 1)이고 출고되지 않은(ShippedFlag 0) 팔레트 전부와 품번별 실린 수.
    /// 오프라인에서 새로 발행된 팔레트는 여기에 없다 — 화면은 모르는 팔레트를 받아들이고 복구 뒤 서버가 검증한다.
    /// </summary>
    public List<OfflinePalletRow> ListForOffline()
    {
        using var conn = _factory.OpenConnection();
        var rows = new Dictionary<string, OfflinePalletRow>(StringComparer.OrdinalIgnoreCase);
        using (var cmd = new SqlCommand("""
            SELECT p.PalletNo, p.ActiveFlag, p.ShippedFlag
            FROM   dbo.MD_Pallet p
            WHERE  p.ActiveFlag = 1 AND p.ShippedFlag = 0;
            """, conn) { CommandTimeout = 120 })
        {
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var no = (string)r["PalletNo"];
                rows[no] = new OfflinePalletRow(no, (bool)r["ActiveFlag"], (bool)r["ShippedFlag"],
                                                new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase));
            }
        }
        using (var cmd = new SqlCommand("""
            SELECT c.ParentLotNo, ISNULL(c.PartNo, '') AS PartNo, COUNT(*) AS Loaded
            FROM   dbo.WH_Inventory c
            WHERE  c.ParentLotNo IS NOT NULL AND c.Qty > 0
              AND  c.ParentLotNo IN (SELECT PalletNo FROM dbo.MD_Pallet WHERE ActiveFlag = 1 AND ShippedFlag = 0)
            GROUP  BY c.ParentLotNo, c.PartNo;
            """, conn) { CommandTimeout = 120 })
        {
            using var r = cmd.ExecuteReader();
            while (r.Read())
                if (rows.TryGetValue((string)r["ParentLotNo"], out var row))
                    row.Loaded[(string)r["PartNo"]] = Convert.ToInt32(r["Loaded"]);
        }
        return rows.Values.ToList();
    }

    /// <summary>오프라인 사본용: 품번마다 적입수량·형제 품번을 읽는다(<see cref="Load"/> 판정에 쓰는 것과 같은 값).</summary>
    public Dictionary<string, OfflineItemRule> ReadItemRules(IEnumerable<string> itemNos)
    {
        var map = new Dictionary<string, OfflineItemRule>(StringComparer.OrdinalIgnoreCase);
        using var conn = _factory.OpenConnection();
        foreach (var item in itemNos.Where(i => !string.IsNullOrEmpty(i)).Distinct(StringComparer.OrdinalIgnoreCase))
            map[item] = new OfflineItemRule(ReadPalletQty(conn, null, item), ReadSiblings(conn, null, item).ToArray(), ReadInputs(conn, null, item).ToArray());
        return map;
    }

    /// <summary>
    /// 확정 트랜잭션 안에서: 팔레트를 잠그고 판정 → Ok 면 머리 행(없을 때)·제품 행·IN 거래를 쓴다.
    /// Ok 가 아니면 아무것도 쓰지 않는다 — 호출자가 트랜잭션을 되돌려 확정도 취소한다.
    /// </summary>
    internal static PalletLoadOutcome Load(SqlConnection conn, SqlTransaction tx, int lotId, string lotCode, string itemNo,
                                           string palletNo, string operatorId, string employeeNo, string stage = "")
    {
        var no = PalletLoadRules.NormalizePalletNo(palletNo) ?? string.Empty;
        var state   = ReadState(conn, tx, no);
        var outcome = PalletLoadRules.Check(state, itemNo, ReadPalletQty(conn, tx, itemNo),
                                            Allowed(ReadSiblings(conn, tx, itemNo), ReadInputs(conn, tx, itemNo)));
        if (outcome != PalletLoadOutcome.Ok) return outcome;

        using (var cmd = new SqlCommand("""
            IF NOT EXISTS (SELECT 1 FROM dbo.WH_Inventory WITH (UPDLOCK, HOLDLOCK) WHERE LotNo = @P)
                INSERT dbo.WH_Inventory (LotNo, UnitType, PalletNo, Qty, ReceivedAt, CreatedAt, UpdatedAt)
                VALUES (@P, 'PALLET', @P, 0, SYSDATETIME(), SYSDATETIME(), SYSDATETIME());
            INSERT dbo.WH_Inventory (LotNo, UnitType, ParentLotNo, PartNo, PartName, PalletNo, LocationNo, Qty, ReceivedAt, CreatedAt, UpdatedAt)
            SELECT @L, 'PART', @P, @I, (SELECT TOP 1 ItemName FROM dbo.MD_Item WHERE ItemNo = @I), @P, NULL, 1,
                   SYSDATETIME(), SYSDATETIME(), SYSDATETIME();
            """, conn, tx))
        {
            ColumnParams.Add(cmd, "@P", "WH_Inventory.PalletNo", no);
            ColumnParams.Add(cmd, "@L", "WH_Inventory.LotNo",    lotCode);
            ColumnParams.Add(cmd, "@I", "WH_Inventory.PartNo",   itemNo);
            cmd.ExecuteNonQuery();
        }
        // LOT↔팔레트 매핑 이력(공정 단계별) — PR_LotPallet 이 아직 없는 DB 에서도 확정이 실패하지 않게 테이블이 있을 때만 쓴다
        if (stage.Length > 0)
        {
            using var map = new SqlCommand("""
                IF OBJECT_ID(N'dbo.PR_LotPallet', N'U') IS NOT NULL
                BEGIN
                    -- 조건을 한 줄에 묶으면 테이블이 없을 때 컴파일 단계에서 실패한다 — 안쪽 IF 는 실행될 때 해석된다
                    IF NOT EXISTS (SELECT 1 FROM dbo.PR_LotPallet WHERE LotCode = @L AND Stage = @S AND PalletNo = @P AND ReleasedTS IS NULL)
                        INSERT dbo.PR_LotPallet (LotCode, PalletNo, Stage, CreatedBy) VALUES (@L, @P, @S, @By);
                END
                """, conn, tx);
            map.Parameters.Add("@L", System.Data.SqlDbType.VarChar, 50).Value = lotCode;
            map.Parameters.Add("@P", System.Data.SqlDbType.VarChar, 50).Value = no;
            map.Parameters.Add("@S", System.Data.SqlDbType.VarChar, 10).Value = stage;
            map.Parameters.Add("@By", System.Data.SqlDbType.VarChar, 20).Value = employeeNo.Length > 20 ? employeeNo[..20] : employeeNo;
            map.ExecuteNonQuery();
        }
        WriteTxn(conn, tx, "IN", ConfirmSourceType, lotId, lotCode, itemNo, 0m, 1m, 1m,
                 $"{lotCode} {itemNo} → {no}", operatorId, employeeNo);
        return PalletLoadOutcome.Ok;
    }

    internal const string RestoreReworkedAssySql = """
        SET QUOTED_IDENTIFIER ON;
        SET ANSI_NULLS ON;
        SET NOCOUNT ON;
        IF NOT EXISTS(SELECT 1 FROM dbo.MD_Item WHERE ItemNo=@I AND ISNULL(ActiveFlag,1)=1
            AND (ItemType='ASSY' OR (ItemType='SUB' AND (@RestoreSub=1 OR EXISTS(
                SELECT 1 FROM dbo.WH_InventoryTransaction
                WHERE LotNo=@L AND SourceType='FG_DEFECT_REG' AND QtyChange<0)))))
        BEGIN SELECT 0; RETURN; END;
        DECLARE @Before decimal(18,3),@Part varchar(20),@Unit varchar(10);
        SELECT @Before=Qty,@Part=PartNo,@Unit=UnitType
        FROM dbo.WH_Inventory WITH(UPDLOCK,HOLDLOCK) WHERE LotNo=@L;
        IF @Before IS NOT NULL AND (ISNULL(@Part,'')<>@I OR ISNULL(@Unit,'')<>'PART' OR @Before<0 OR @Before>1)
            THROW 52730,'Reworked inventory does not match this LOT. Review its stock before completing rework.',1;
        IF @Before>0 BEGIN SELECT 0; RETURN; END;
        IF @Before IS NULL
            INSERT dbo.WH_Inventory(LotNo,UnitType,PartNo,PartName,Qty,ReceivedAt,CreatedAt,UpdatedAt)
            SELECT @L,'PART',@I,ItemName,1,SYSDATETIME(),SYSDATETIME(),SYSDATETIME()
            FROM dbo.MD_Item WHERE ItemNo=@I;
        ELSE
            UPDATE dbo.WH_Inventory
            SET ParentLotNo=NULL,PalletNo=NULL,LocationNo=NULL,Qty=1,
                ReceivedAt=SYSDATETIME(),UpdatedAt=SYSDATETIME()
            WHERE LotNo=@L;
        SELECT 1;
        """;

    internal static void RestoreReworkedAssy(SqlConnection conn, SqlTransaction tx, int lotId, string lotCode,
        string itemNo, string operatorId, string employeeNo, bool restoreSemiFinished = false, bool passedInspection = false)
    {
        using var cmd = new SqlCommand(RestoreReworkedAssySql, conn, tx);
        cmd.Parameters.Add("@RestoreSub", System.Data.SqlDbType.Bit).Value = restoreSemiFinished;
        ColumnParams.Add(cmd, "@L", "WH_Inventory.LotNo", lotCode);
        ColumnParams.Add(cmd, "@I", "WH_Inventory.PartNo", itemNo);
        if (Convert.ToInt32(cmd.ExecuteScalar()) == 0) return;
        WriteTxn(conn, tx, "IN", passedInspection ? "PROD_QC_PASS" : ReworkSourceType, lotId, lotCode, itemNo, 0m, 1m, 1m,
            $"{lotCode} {itemNo} {(passedInspection ? "PASSED" : "REWORKED")}", operatorId, employeeNo);
    }

    /// <summary>
    /// IMG 가 코어를 스캔해 완제품 LOT 을 만드는 순간 그 코어는 팔레트에서 나와 제품의 일부가 된다 — 코어 재고 행을 **지우고** OUT 거래만 남긴다
    /// (2026-10-22 사용자 결정: 0 으로 남기지 않는다. 이력은 WH_InventoryTransaction 이 가진다).
    /// 재고 행이 없으면(팔레트 없이 확정된 옛 코어·배포 전 코어) 아무것도 하지 않고, 수량 0 으로 남아 있던 옛 행은 거래 없이 지운다. SourceID = 완제품 LotID.
    /// </summary>
    internal static void ConsumeCore(SqlConnection conn, SqlTransaction tx, int finishedLotId, string coreLotCode, string coreItemNo,
                                     string operatorId)
    {
        decimal before; string? locationNo;
        using (var cmd = new SqlCommand("""
            DELETE dbo.WH_Inventory
            OUTPUT DELETED.Qty, DELETED.LocationNo
            WHERE  LotNo = @L;
            """, conn, tx))
        {
            ColumnParams.AddFilter(cmd, "@L", "WH_Inventory.LotNo", coreLotCode);
            using var r = cmd.ExecuteReader();
            if (!r.Read() || r["Qty"] is not decimal q || q <= 0m) return;
            before = q; locationNo = r["LocationNo"] as string;
        }
        WriteTxn(conn, tx, "OUT", CoreUseSourceType, finishedLotId, coreLotCode, coreItemNo, before, -before, 0m,
                 $"{coreLotCode} {coreItemNo} → IMG", operatorId, operatorId, locationNo);
    }

    /// <summary>
    /// IMG 발행 취소 트랜잭션 안에서: <see cref="ConsumeCore"/> 가 지운 코어 재고를 낱개 행(팔레트 없음, 위치 = 소모 때 위치 — 대개 NULL)으로 되살리고
    /// IN 거래(<see cref="CoreVoidSourceType"/>)를 남긴다(10-27). 코어는 이미 팔레트에서 빼 감싸기 공정에 있으므로 팔레트로 되돌리지 않는다 —
    /// 다시 스캔하면 다른 완제품으로 쓸 수 있다. 소모 거래가 없거나(옛 코어) 재고 행이 이미 있으면 아무것도 하지 않는다.
    /// </summary>
    internal static void RestoreCore(SqlConnection conn, SqlTransaction tx, int finishedLotId, string finishedLotCode,
                                     string coreLotCode, string coreItemNo, string operatorId, string employeeNo)
    {
        decimal qty; string? locationNo;
        using (var cmd = new SqlCommand("""
            SELECT TOP 1 -t.QtyChange AS Qty, t.LocationNo
            FROM   dbo.WH_InventoryTransaction t
            WHERE  t.SourceType = @S AND t.SourceID = @Src AND t.LotNo = @L AND t.TransactionType = 'OUT'
            ORDER  BY t.TransactionID DESC;
            """, conn, tx))
        {
            ColumnParams.AddFilter(cmd, "@S",   "WH_InventoryTransaction.SourceType", CoreUseSourceType);
            ColumnParams.AddFilter(cmd, "@Src", "WH_InventoryTransaction.SourceID",   finishedLotId);
            ColumnParams.AddFilter(cmd, "@L",   "WH_InventoryTransaction.LotNo",      coreLotCode);
            using var r = cmd.ExecuteReader();
            if (!r.Read() || r["Qty"] is not decimal q || q <= 0m) return;
            qty = q; locationNo = r["LocationNo"] as string;
        }
        using (var cmd = new SqlCommand("""
            IF NOT EXISTS (SELECT 1 FROM dbo.WH_Inventory WITH (UPDLOCK, HOLDLOCK) WHERE LotNo = @L)
            BEGIN
                INSERT dbo.WH_Inventory (LotNo, UnitType, ParentLotNo, PartNo, PartName, PalletNo, LocationNo, Qty, ReceivedAt, CreatedAt, UpdatedAt)
                SELECT @L, 'PART', NULL, @I, (SELECT TOP 1 ItemName FROM dbo.MD_Item WHERE ItemNo = @I), NULL, @Loc, @Q,
                       SYSDATETIME(), SYSDATETIME(), SYSDATETIME();
                SELECT 1;
            END
            ELSE SELECT 0;
            """, conn, tx))
        {
            ColumnParams.Add(cmd, "@L",   "WH_Inventory.LotNo",      coreLotCode);
            ColumnParams.Add(cmd, "@I",   "WH_Inventory.PartNo",     coreItemNo);
            ColumnParams.Add(cmd, "@Loc", "WH_Inventory.LocationNo", (object?)locationNo ?? DBNull.Value);
            ColumnParams.Add(cmd, "@Q",   "WH_Inventory.Qty",        qty);
            if (Convert.ToInt32(cmd.ExecuteScalar()) == 0) return;
        }
        WriteTxn(conn, tx, "IN", CoreVoidSourceType, finishedLotId, coreLotCode, coreItemNo, 0m, qty, qty,
                 $"{coreLotCode} {coreItemNo} ← VOID {finishedLotCode}", operatorId, employeeNo, locationNo);
    }

    /// <summary>
    /// 불량 등록·폐기 트랜잭션 안에서: 그 LOT 의 재고 행(팔레트 아래 제품 행 — 1 LOT = 1 EA)을 **지우고** OUT 거래만 남긴다
    /// (<see cref="ConsumeCore"/> 와 같은 10-22 규칙 — 0 으로 남기지 않는다). 불량품은 팔레트에서 빠져 재작업으로 가므로
    /// 팔레트 적재 수·APS 가용재고·FG 출고 대상에서 사라져야 한다. 재고 행이 없으면(RAW·NG_BLOCKED 등 실린 적 없는 LOT,
    /// 팔레트 없이 확정된 옛 LOT, 이미 뺀 LOT) 아무것도 하지 않고, 수량 0 으로 남아 있던 행은 거래 없이 지운다.
    /// 팔레트 머리 행(UnitType PALLET)은 LotNo 가 팔레트 번호라 이 조건에 걸리지 않는다.
    /// 이미 위치를 받은 행(PDA FG 입고 뒤)도 지운다 — 물건이 라인으로 돌아왔으니 창고 재고에서도 빠져야 한다; 결과의 LocationNo 로 화면이 경고한다.
    /// </summary>
    internal static PalletUnloadResult Unload(SqlConnection conn, SqlTransaction tx, int lotId, string lotCode, string itemNo,
                                              string sourceType, string reason, string operatorId, string employeeNo,
                                              string transactionType = "OUT")
    {
        using (var rel = new SqlCommand("""
            IF OBJECT_ID(N'dbo.PR_LotPallet', N'U') IS NOT NULL
                UPDATE dbo.PR_LotPallet SET ReleasedTS = SYSDATETIME() WHERE LotCode = @L AND ReleasedTS IS NULL;
            """, conn, tx))
        {
            rel.Parameters.Add("@L", System.Data.SqlDbType.VarChar, 50).Value = lotCode;
            rel.ExecuteNonQuery();
        }
        decimal before; string? palletNo, locationNo;
        using (var cmd = new SqlCommand("""
            DELETE dbo.WH_Inventory
            OUTPUT DELETED.Qty, DELETED.PalletNo, DELETED.LocationNo
            WHERE  LotNo = @L AND ISNULL(UnitType, '') <> 'PALLET';
            """, conn, tx))
        {
            ColumnParams.AddFilter(cmd, "@L", "WH_Inventory.LotNo", lotCode);
            using var r = cmd.ExecuteReader();
            if (!r.Read()) return PalletUnloadResult.None;
            before     = r["Qty"] is decimal q ? q : 0m;
            palletNo   = r["PalletNo"] as string;
            locationNo = r["LocationNo"] as string;
        }
        if (before > 0m)
            WriteTxn(conn, tx, transactionType, sourceType, lotId, lotCode, itemNo, before, -before, 0m,
                     $"{lotCode} {itemNo} {reason}{(palletNo is null ? "" : $" ← {palletNo}")}", operatorId, employeeNo, locationNo);
        return new PalletUnloadResult(true, palletNo, locationNo);
    }

    /// <summary>강제 비움 방식.</summary>
    public enum ForceEmptyMode
    {
        /// <summary>실린 재고 행을 지우고 수량만큼 조정(ADJ −) 거래를 남긴다 — 실물이 없는데 전산에만 남은 경우.</summary>
        Delete,
        /// <summary>재고는 남기고 팔레트 연결만 끊는다(ADJ 0 거래) — 제품은 있고 팔레트만 다시 쓰는 경우.</summary>
        Detach,
    }

    public enum ForceEmptyOutcome
    {
        Ok,
        NotFound,
        /// <summary>출고된 팔레트 — 회수 처리를 쓴다.</summary>
        Shipped,
        /// <summary>DCR 에 실려(출하 전) 있다 — PDA 에서 먼저 내려야 한다.</summary>
        OnDelivery,
        /// <summary>실린 것이 없다.</summary>
        Empty,
        /// <summary>화면을 연 뒤 실린 수량이 바뀌었다 — 다시 확인해야 한다.</summary>
        Changed,
        /// <summary>팔레트 안에 케이스·박스처럼 하위 묶음이 있다 — 창고 화면에서 처리한다.</summary>
        Nested,
    }

    /// <summary>비운(분리한) 재고 한 줄 — 감사 로그용.</summary>
    public sealed record ForceEmptiedLot(string LotNo, string ItemNo, decimal Qty, string? LocationNo);

    public sealed record ForceEmptyResult(ForceEmptyOutcome Outcome, IReadOnlyList<ForceEmptiedLot> Lots)
    {
        public decimal TotalQty => Lots.Sum(l => l.Qty);
        internal static ForceEmptyResult Fail(ForceEmptyOutcome outcome) => new(outcome, []);
    }

    public const string ForceEmptySourceType = "PALLET_EMPTY";

    /// <summary>
    /// MD-034 「강제 비움」(12-04) — 팔레트에 실린(Qty &gt; 0) 재고를 지우거나 분리한다. LOT(tbl_Lot)·생산 실적은 건드리지 않는다.
    /// POP 적재와 같은 순서로 MD_Pallet 행을 먼저 잠근다. Ok 가 아니면 아무것도 쓰지 않는다.
    /// </summary>
    /// <param name="expectedQty">화면이 보여 준 실린 수량 합 — 다르면 <see cref="ForceEmptyOutcome.Changed"/>.</param>
    /// <param name="actor">처리한 사람의 사번.</param>
    public ForceEmptyResult ForceEmpty(string palletNo, ForceEmptyMode mode, decimal expectedQty, string reason, string actor)
    {
        using var conn = _factory.OpenConnection();
        using var tx = conn.BeginTransaction(System.Data.IsolationLevel.Serializable);
        var result = ForceEmpty(conn, tx, palletNo, mode, expectedQty, reason, actor);
        if (result.Outcome == ForceEmptyOutcome.Ok) tx.Commit();
        return result;
    }

    internal static ForceEmptyResult ForceEmpty(SqlConnection conn, SqlTransaction tx, string palletNo, ForceEmptyMode mode,
                                                decimal expectedQty, string reason, string actor)
    {
        if (string.IsNullOrWhiteSpace(reason)) throw new ArgumentException("A reason is required.", nameof(reason));
        if (string.IsNullOrWhiteSpace(actor)) throw new ArgumentException("An actor is required.", nameof(actor));
        var no = PalletLoadRules.NormalizePalletNo(palletNo) ?? string.Empty;
        var by = actor.Length > 20 ? actor[..20] : actor;

        var state = ReadState(conn, tx, no);
        if (!state.Exists) return ForceEmptyResult.Fail(ForceEmptyOutcome.NotFound);
        if (state.Shipped) return ForceEmptyResult.Fail(ForceEmptyOutcome.Shipped);

        var lots = new List<ForceEmptiedLot>();
        var nested = false;
        using (var cmd = new SqlCommand("""
            SELECT c.LotNo, ISNULL(c.PartNo, '') AS PartNo, c.Qty, c.LocationNo,
                   CASE WHEN EXISTS (SELECT 1 FROM dbo.WH_Inventory g WHERE g.ParentLotNo = c.LotNo) THEN 1 ELSE 0 END AS HasChild
            FROM   dbo.WH_Inventory c WITH (UPDLOCK, HOLDLOCK)
            WHERE  c.ParentLotNo = @P
            ORDER  BY c.LotNo;
            """, conn, tx))
        {
            ColumnParams.AddFilter(cmd, "@P", "WH_Inventory.ParentLotNo", no);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                if (Convert.ToInt32(r["HasChild"]) == 1) nested = true;
                if (r["Qty"] is decimal q && q > 0m)
                    lots.Add(new ForceEmptiedLot((string)r["LotNo"], (string)r["PartNo"], q, r["LocationNo"] as string));
            }
        }
        if (nested) return ForceEmptyResult.Fail(ForceEmptyOutcome.Nested);
        if (lots.Count == 0) return ForceEmptyResult.Fail(ForceEmptyOutcome.Empty);

        using (var cmd = new SqlCommand("""
            SELECT COUNT(*) FROM dbo.FG_DeliveryLoad d WITH (UPDLOCK, HOLDLOCK)
            WHERE  d.ShipmentID IS NULL
              AND (d.RootLotNo = @P OR d.LotNo IN (SELECT LotNo FROM dbo.WH_Inventory WHERE ParentLotNo = @P AND Qty > 0));
            """, conn, tx))
        {
            ColumnParams.AddFilter(cmd, "@P", "WH_Inventory.ParentLotNo", no);
            if (Convert.ToInt32(cmd.ExecuteScalar()) > 0) return ForceEmptyResult.Fail(ForceEmptyOutcome.OnDelivery);
        }
        if (lots.Sum(l => l.Qty) != expectedQty) return ForceEmptyResult.Fail(ForceEmptyOutcome.Changed);

        var delete = mode == ForceEmptyMode.Delete;
        var note = $"{(delete ? "DELETE" : "DETACH")} ← {no}: {reason.Trim()}";
        if (note.Length > 500) note = note[..500];
        foreach (var lot in lots)
        {
            using var cmd = new SqlCommand($"""
                {(delete
                    ? "DELETE dbo.WH_Inventory WHERE LotNo = @L AND ParentLotNo = @P;"
                    : "UPDATE dbo.WH_Inventory SET ParentLotNo = NULL, PalletNo = NULL, UpdatedAt = SYSDATETIME() WHERE LotNo = @L AND ParentLotNo = @P;")}
                IF OBJECT_ID(N'dbo.PR_LotPallet', N'U') IS NOT NULL
                    UPDATE dbo.PR_LotPallet SET ReleasedTS = SYSDATETIME(), ModifiedBy = @By, ModifiedTS = SYSDATETIME()
                    WHERE  LotCode = @L AND PalletNo = @P AND ReleasedTS IS NULL;
                INSERT dbo.WH_InventoryTransaction
                    (TransactionTime, TransactionType, PartNo, LocationNo, LotNo, QtyBefore, QtyChange, QtyAfter,
                     ReasonCode, SourceType, OperatorID, Note, CreatedBy, CreatedTS)
                VALUES
                    (SYSDATETIME(), 'ADJ', @I, @Loc, @L, @B, @C, @A, @S, @S, @By, @N, @By, SYSDATETIME());
                """, conn, tx);
            ColumnParams.Add(cmd, "@L",   "WH_Inventory.LotNo",                  lot.LotNo);
            ColumnParams.Add(cmd, "@P",   "WH_Inventory.ParentLotNo",            no);
            ColumnParams.Add(cmd, "@I",   "WH_InventoryTransaction.PartNo",      lot.ItemNo);
            ColumnParams.Add(cmd, "@Loc", "WH_InventoryTransaction.LocationNo",  (object?)lot.LocationNo ?? DBNull.Value);
            ColumnParams.Add(cmd, "@B",   "WH_InventoryTransaction.QtyBefore",   lot.Qty);
            ColumnParams.Add(cmd, "@C",   "WH_InventoryTransaction.QtyChange",   delete ? -lot.Qty : 0m);
            ColumnParams.Add(cmd, "@A",   "WH_InventoryTransaction.QtyAfter",    delete ? 0m : lot.Qty);
            ColumnParams.Add(cmd, "@S",   "WH_InventoryTransaction.SourceType",  ForceEmptySourceType);
            ColumnParams.Add(cmd, "@N",   "WH_InventoryTransaction.Note",        note);
            ColumnParams.Add(cmd, "@By",  "WH_InventoryTransaction.CreatedBy",   by);
            cmd.ExecuteNonQuery();
        }

        // 팔레트 머리 행 — 달린 행이 하나도 없으면 지우고(다음 적재 때 다시 만든다), 수량 0 이력 행이 남았으면 위치만 비운다
        using (var head = new SqlCommand("""
            IF EXISTS (SELECT 1 FROM dbo.WH_Inventory WHERE ParentLotNo = @P)
                UPDATE dbo.WH_Inventory SET LocationNo = NULL, UpdatedAt = SYSDATETIME() WHERE LotNo = @P AND UnitType = 'PALLET';
            ELSE
                DELETE dbo.WH_Inventory WHERE LotNo = @P AND UnitType = 'PALLET' AND ISNULL(Qty, 0) = 0;
            """, conn, tx))
        {
            ColumnParams.AddFilter(head, "@P", "WH_Inventory.LotNo", no);
            head.ExecuteNonQuery();
        }
        return new ForceEmptyResult(ForceEmptyOutcome.Ok, lots);
    }

    static readonly IReadOnlySet<string> EmptySet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>팔레트 상태 — tx 가 있으면 MD_Pallet 행을 UPDLOCK·HOLDLOCK 으로 잡아 동시 적재를 줄 세운다. 실린 수는 품번별.</summary>
    static PalletLoadRules.PalletState ReadState(SqlConnection conn, SqlTransaction? tx, string palletNo)
    {
        var hint = tx is null ? "" : "WITH (UPDLOCK, HOLDLOCK)";
        bool active, shipped;
        using (var cmd = new SqlCommand($"SELECT p.ActiveFlag, p.ShippedFlag FROM dbo.MD_Pallet p {hint} WHERE p.PalletNo = @P;", conn, tx))
        {
            ColumnParams.AddFilter(cmd, "@P", "MD_Pallet.PalletNo", palletNo);
            using var r = cmd.ExecuteReader();
            if (!r.Read()) return PalletLoadRules.PalletState.Missing;
            active = (bool)r["ActiveFlag"]; shipped = (bool)r["ShippedFlag"];
        }
        var loaded = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        using (var cmd = new SqlCommand("""
            SELECT ISNULL(c.PartNo, '') AS PartNo, COUNT(*) AS Loaded
            FROM   dbo.WH_Inventory c
            WHERE  c.ParentLotNo = @P AND c.Qty > 0
            GROUP  BY c.PartNo;
            """, conn, tx))
        {
            ColumnParams.AddFilter(cmd, "@P", "WH_Inventory.ParentLotNo", palletNo);
            using var r = cmd.ExecuteReader();
            while (r.Read()) loaded[(string)r["PartNo"]] = Convert.ToInt32(r["Loaded"]);
        }
        return new PalletLoadRules.PalletState(true, active, shipped, loaded);
    }

    static int? ReadPalletQty(SqlConnection conn, SqlTransaction? tx, string itemNo)
    {
        using var cmd = new SqlCommand("SELECT PalletQty FROM dbo.MD_Item WHERE ItemNo = @I;", conn, tx);
        ColumnParams.AddFilter(cmd, "@I", "MD_Item.ItemNo", itemNo);
        return cmd.ExecuteScalar() as int?;
    }

    /// <summary>itemNo 와 같은 활성 금형·색상에 묶인 품번(형제) — APS 가 형제를 묶는 기준(금형 × 색상)과 같다. itemNo 자신도 들어 있다.</summary>
    static IReadOnlySet<string> ReadSiblings(SqlConnection conn, SqlTransaction? tx, string itemNo)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var cmd = new SqlCommand("""
            SELECT DISTINCT s.ItemNo
            FROM   dbo.MD_MoldItem m
            JOIN   dbo.MD_MoldItem s ON s.MoldID = m.MoldID
                                    AND ISNULL(s.Color, '') = ISNULL(m.Color, '')
                                    AND s.ActiveFlag = 1
            WHERE  m.ItemNo = @I AND m.ActiveFlag = 1;
            """, conn, tx);
        ColumnParams.AddFilter(cmd, "@I", "MD_MoldItem.ItemNo", itemNo);
        using var r = cmd.ExecuteReader();
        while (r.Read()) set.Add((string)r["ItemNo"]);
        return set;
    }

    /// <summary>
    /// itemNo 의 투입품 — 자동 차감이 쓰는 유효 BOM(SP_POP_BACKFLUSH_ReadBomRows)의 사용 중인 직접 자식(12-02).
    /// IMG·PNT 가 INJ 팔레트를 그대로 다시 쓰면 남은 코어 위에 완제품을 싣게 되므로, 투입품은 혼적으로 보지 않는다.
    /// </summary>
    static IReadOnlySet<string> ReadInputs(SqlConnection conn, SqlTransaction? tx, string itemNo)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var cmd = new SqlCommand("dbo.SP_POP_BACKFLUSH_ReadBomRows", conn, tx) { CommandType = System.Data.CommandType.StoredProcedure };
        ColumnParams.AddFilter(cmd, "@Item", "MD_Bom.ParentItemNo", itemNo);
        using var r = cmd.ExecuteReader();
        while (r.Read())
            if (Convert.ToBoolean(r["Active"]) && r["CompItemNo"] is string c && !string.Equals(c, itemNo, StringComparison.OrdinalIgnoreCase)) set.Add(c);
        return set;
    }

    /// <summary>함께 실릴 수 있는 품번 = 형제 + 투입품.</summary>
    public static IReadOnlySet<string> Allowed(IEnumerable<string> siblings, IEnumerable<string>? inputs)
        => new HashSet<string>(siblings.Concat(inputs ?? []), StringComparer.OrdinalIgnoreCase);

    /// <summary>팔레트에 실제로 실린(수량 &gt; 0) 투입품 품번 — 품번순.</summary>
    public static IReadOnlyList<string> LoadedInputs(PalletLoadRules.PalletState state, IEnumerable<string>? inputs)
        => (inputs ?? []).Where(i => state.CountOf(i) > 0).OrderBy(i => i, StringComparer.OrdinalIgnoreCase).ToList();

    static void WriteTxn(SqlConnection conn, SqlTransaction tx, string type, string sourceType, int sourceId, string lotNo,
                         string partNo, decimal before, decimal change, decimal after, string note, string operatorId, string createdBy,
                         string? locationNo = null)
    {
        using var cmd = new SqlCommand("""
            INSERT dbo.WH_InventoryTransaction
                (TransactionTime, TransactionType, PartNo, LocationNo, LotNo, QtyBefore, QtyChange, QtyAfter,
                 SourceType, SourceID, OperatorID, Note, CreatedBy, CreatedTS)
            VALUES
                (SYSDATETIME(), @T, @P, @Loc, @L, @B, @C, @A, @S, @Src, @Op, @N, @By, SYSDATETIME());
            """, conn, tx);
        ColumnParams.Add(cmd, "@Loc", "WH_InventoryTransaction.LocationNo",      (object?)locationNo ?? DBNull.Value);
        ColumnParams.Add(cmd, "@T",   "WH_InventoryTransaction.TransactionType", type);
        ColumnParams.Add(cmd, "@P",   "WH_InventoryTransaction.PartNo",          partNo);
        ColumnParams.Add(cmd, "@L",   "WH_InventoryTransaction.LotNo",           lotNo);
        ColumnParams.Add(cmd, "@B",   "WH_InventoryTransaction.QtyBefore",       before);
        ColumnParams.Add(cmd, "@C",   "WH_InventoryTransaction.QtyChange",       change);
        ColumnParams.Add(cmd, "@A",   "WH_InventoryTransaction.QtyAfter",        after);
        ColumnParams.Add(cmd, "@S",   "WH_InventoryTransaction.SourceType",      sourceType);
        ColumnParams.Add(cmd, "@Src", "WH_InventoryTransaction.SourceID",        sourceId);
        ColumnParams.Add(cmd, "@Op",  "WH_InventoryTransaction.OperatorID",      operatorId.Length > 20 ? operatorId[..20] : operatorId);
        ColumnParams.Add(cmd, "@N",   "WH_InventoryTransaction.Note",            note);
        ColumnParams.Add(cmd, "@By",  "WH_InventoryTransaction.CreatedBy",       createdBy.Length > 20 ? createdBy[..20] : createdBy);
        cmd.ExecuteNonQuery();
    }
}
