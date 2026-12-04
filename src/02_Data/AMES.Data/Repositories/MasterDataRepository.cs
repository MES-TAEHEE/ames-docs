using System.Data;
using AMES.Data.Connection;
using AMES.Data.Services;
using Microsoft.Data.SqlClient;

namespace AMES.Data.Repositories;

public sealed class MasterDataRepository
{
    private readonly AmesConnectionFactory _factory;
    public MasterDataRepository(AmesConnectionFactory f) => _factory = f;

    // ── Pop lookup helpers ───────────────────────────────────────────────
    public string? GetLineName(string lineId)
    {
        using var conn = _factory.OpenConnection();
        using var cmd  = new SqlCommand(
            "SELECT TOP 1 LineName FROM dbo.MD_Line WHERE LineID = @L;", conn);
        cmd.Parameters.Add("@L", SqlDbType.VarChar, 20).Value = lineId;
        return cmd.ExecuteScalar() as string;
    }

    public int? GetRecipeCycleTime(string recipeId)
    {
        using var conn = _factory.OpenConnection();
        using var cmd  = new SqlCommand(
            "SELECT TOP 1 CycleTime FROM dbo.MD_Recipe WHERE RecipeID = @R;", conn);
        cmd.Parameters.Add("@R", SqlDbType.VarChar, 20).Value = recipeId;
        var v = cmd.ExecuteScalar();
        return v is int i ? i : null;
    }

    /// <summary>
    /// 지금(서버 시각) 어느 교대인지 — 공통코드 WORK_SHIFT 창 기준. 어느 창에도 안 걸리면 null.
    /// POP 로그인 세션의 ShiftCode 를 정할 때 쓴다.
    /// </summary>
    public string? CurrentShiftCode()
    {
        using var conn = _factory.OpenConnection();
        return ProdCalendar.ResolveNow(conn, null).ShiftCode;
    }

    // ── MD-01 CodeGroup ──────────────────────────────────────────────────
    public List<CodeGroupRow> ListCodeGroups()
        => Query("""
            SELECT GroupCode, GroupName, GroupNameEn, Description,
                   ISNULL(UseFlag,1) AS UseFlag,
                   CreatedBy, CreatedTS, ModifiedBy, ModifiedTS
            FROM   dbo.MD_CodeGroup
            ORDER  BY GroupCode
            """, r => new CodeGroupRow(
                r.GetString("GroupCode"),
                r["GroupName"]   as string,
                r["GroupNameEn"] as string,
                r["Description"] as string,
                (bool)r["UseFlag"],
                r["CreatedBy"]   as string,
                r["CreatedTS"]   is DateTime ct  ? ct  : null,
                r["ModifiedBy"]  as string,
                r["ModifiedTS"]  is DateTime mt  ? mt  : null));

    public bool CodeGroupExists(string groupCode)
    {
        using var conn = _factory.OpenConnection();
        using var cmd  = new SqlCommand(
            "SELECT COUNT(1) FROM dbo.MD_CodeGroup WHERE GroupCode=@G", conn);
        ColumnParams.AddFilter(cmd, "@G", "MD_CodeGroup.GroupCode", groupCode);
        return (int)cmd.ExecuteScalar()! > 0;
    }

    public bool CodeGroupIsActive(string groupCode)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(
            "SELECT COUNT(1) FROM dbo.MD_CodeGroup WHERE GroupCode=@G AND ISNULL(UseFlag,1)=1", conn);
        ColumnParams.AddFilter(cmd, "@G", "MD_CodeGroup.GroupCode", groupCode);
        return (int)cmd.ExecuteScalar()! > 0;
    }

    public void InsertCodeGroup(string groupCode, string? groupName, string? groupNameEn,
        string? description, bool useFlag, string createdBy)
    {
        MdValueRules.Throw(MdValueRules.GroupCode(groupCode));
        Exec("""
            INSERT INTO dbo.MD_CodeGroup
                   (GroupCode,GroupName,GroupNameEn,Description,UseFlag,CreatedBy,CreatedTS)
            VALUES (@Code,@Name,@NameEn,@Desc,@UseFlag,@By,SYSDATETIME())
            """,
            ("@Code", "MD_CodeGroup.GroupCode", groupCode),
            ("@Name", "MD_CodeGroup.GroupName", groupName),
            ("@NameEn", "MD_CodeGroup.GroupNameEn", groupNameEn),
            ("@Desc", "MD_CodeGroup.Description", description),
            ("@UseFlag", "MD_CodeGroup.UseFlag", useFlag),
            ("@By", "MD_CodeGroup.CreatedBy", createdBy));
    }

    public void UpdateCodeGroup(string groupCode, string? groupName, string? groupNameEn,
        string? description, bool useFlag, string modifiedBy)
        => Exec("""
            UPDATE dbo.MD_CodeGroup
            SET    GroupName=@Name, GroupNameEn=@NameEn, Description=@Desc,
                   UseFlag=@UseFlag, ModifiedBy=@By, ModifiedTS=SYSDATETIME()
            WHERE  GroupCode=@Code
            """,
            ("@Code", "MD_CodeGroup.GroupCode", groupCode),
            ("@Name", "MD_CodeGroup.GroupName", groupName),
            ("@NameEn", "MD_CodeGroup.GroupNameEn", groupNameEn),
            ("@Desc", "MD_CodeGroup.Description", description),
            ("@UseFlag", "MD_CodeGroup.UseFlag", useFlag),
            ("@By", "MD_CodeGroup.ModifiedBy", modifiedBy));

    /// <summary>
    /// 그룹과 그 항목 전부를 한 트랜잭션으로 지우고 지운 항목을 돌려준다(감사 기록용). 화면에 읽어 둔 목록이 아니라 DB 기준이라
    /// 화면을 연 사이 추가된 항목도 같이 지우고, 중간에 실패하면 아무것도 지우지 않는다(10-12 — 전에는 항목을 하나씩 따로 지웠다).
    /// </summary>
    public List<CodeItemRow> DeleteCodeGroup(string groupCode)
    {
        // 프로그램이 이름으로 읽는 그룹은 지우지 않는다(CodeGroupsUsedByCode) — 지우면 콤보·판정이 오류 없이 비어 버린다
        if (CodeGroupsUsedByCode.IsUsedByCode(groupCode))
            throw new InvalidOperationException($"Code group {groupCode} is read by the program and cannot be deleted.");
        using var conn = _factory.OpenConnection();
        using var tx   = conn.BeginTransaction();
        var items = new List<CodeItemRow>();
        using (var cmd = new SqlCommand($"""
            SELECT 1 FROM dbo.MD_CodeGroup WITH (UPDLOCK, HOLDLOCK) WHERE GroupCode = @G;
            SELECT {CodeItemColumns} FROM dbo.MD_CodeItem WITH (UPDLOCK, HOLDLOCK) WHERE GroupCode = @G ORDER BY ISNULL(SortOrder,0), CodeValue;
            """, conn, tx))
        {
            cmd.Parameters.Add("@G", SqlDbType.VarChar, 20).Value = groupCode;
            using var r = cmd.ExecuteReader();
            r.NextResult();
            while (r.Read()) items.Add(MapCodeItem(r));
        }
        using (var cmd = new SqlCommand("DELETE dbo.MD_CodeItem WHERE GroupCode = @G; DELETE dbo.MD_CodeGroup WHERE GroupCode = @G;", conn, tx))
        {
            cmd.Parameters.Add("@G", SqlDbType.VarChar, 20).Value = groupCode;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
        return items;
    }

    // ── MD-01 CodeItem ───────────────────────────────────────────────────
    /// <summary>MD-025 사유 유형 공통코드 그룹(DOWNTIME·DEFECT·SCRAP).</summary>
    public const string ReasonTypeGroup = "REASON_TYPE";

    public List<CodeItemRow> ListCodeItems(string groupCode)
        => Query("""
            SELECT CodeID, GroupCode, CodeValue, CodeName, CodeNameEn,
                   ParentCodeID, ISNULL(SortOrder,0) AS SortOrder,
                   Attribute1, Attribute2, ISNULL(UseFlag,1) AS UseFlag, Description,
                   CreatedBy, CreatedTS, ModifiedBy, ModifiedTS
            FROM   dbo.MD_CodeItem
            WHERE  GroupCode=@G
            ORDER  BY ISNULL(SortOrder,0), CodeValue
            """, MapCodeItem, ("@G", "MD_CodeItem.GroupCode", groupCode));

    const string CodeItemColumns = """
        CodeID, GroupCode, CodeValue, CodeName, CodeNameEn,
        ParentCodeID, ISNULL(SortOrder,0) AS SortOrder,
        Attribute1, Attribute2, ISNULL(UseFlag,1) AS UseFlag, Description,
        CreatedBy, CreatedTS, ModifiedBy, ModifiedTS
        """;

    static CodeItemRow MapCodeItem(SqlDataReader r) => new(
        r.GetString("CodeID"),
        r["GroupCode"]    as string,
        r["CodeValue"]    as string,
        r["CodeName"]     as string,
        r["CodeNameEn"]   as string,
        r["ParentCodeID"] as string,
        r["SortOrder"] is int so ? so : (int?)null,
        r["Attribute1"]   as string,
        (bool)r["UseFlag"],
        r["Description"]  as string,
        r["CreatedBy"]    as string,
        r["CreatedTS"]    is DateTime ct ? ct : null,
        r["ModifiedBy"]   as string,
        r["ModifiedTS"]   is DateTime mt ? mt : null,
        r["Attribute2"]   as string);

    public CodeItemRow? FindActiveCodeItem(string groupCode, string codeValue)
        => !CodeGroupIsActive(groupCode) ? null : ListCodeItems(groupCode).FirstOrDefault(x =>
            x.UseFlag && string.Equals(x.CodeValue, codeValue, StringComparison.OrdinalIgnoreCase));

    public bool CodeItemExists(string codeId)
    {
        using var conn = _factory.OpenConnection();
        using var cmd  = new SqlCommand(
            "SELECT COUNT(1) FROM dbo.MD_CodeItem WHERE CodeID=@I", conn);
        ColumnParams.AddFilter(cmd, "@I", "MD_CodeItem.CodeID", codeId);
        return (int)cmd.ExecuteScalar()! > 0;
    }

    public record CommonCodeKpiRow(int TotalCodes, int ActiveCodes);

    // 상단 KPI 집계 (전체 MD_CodeItem 기준) — 전체 코드 수 · 활성 코드 수
    public CommonCodeKpiRow CommonCodeKpi() => Query("""
        SELECT COUNT(*)                                                AS TotalCodes,
               SUM(CASE WHEN ISNULL(UseFlag,1)=1 THEN 1 ELSE 0 END)    AS ActiveCodes
        FROM   dbo.MD_CodeItem
        """, r => new CommonCodeKpiRow(
            r["TotalCodes"]  is int t ? t : 0,
            r["ActiveCodes"] is int a ? a : 0))
        .FirstOrDefault() ?? new CommonCodeKpiRow(0, 0);

    /// <summary>같은 그룹에 같은 코드값이 이미 있어 등록·수정을 거부했다(대소문자 무시 — DB 콜레이션).</summary>
    /// <summary>같은 고객 코드가 이미 있어 등록·수정을 거부했다(대소문자 무시 — DB 콜레이션).</summary>
    public sealed class DuplicateCustomerCodeException(string customerCode)
        : InvalidOperationException($"Customer code '{customerCode}' already exists.")
    {
        public string CustomerCode { get; } = customerCode;
    }

    public sealed class DuplicateCodeValueException(string groupCode, string codeValue)
        : InvalidOperationException($"Code value '{codeValue}' already exists in group '{groupCode}'.")
    {
        public string GroupCode { get; } = groupCode;
        public string CodeValue { get; } = codeValue;
    }

    // 같은 그룹 안 코드값은 하나뿐이어야 한다 — 화면·Worker 가 (그룹, 코드값)으로 행을 찾으므로 둘이 되면 어느 쪽을 읽을지 갈리거나
    // (SW_POSYNC_AUTH 의 AMES_SERVICE_KEY 처럼) 중복 자체를 오류로 보고 기능이 닫힌다(10-10). 그룹 행 범위를 잠그고 확인한 뒤 쓴다.
    const string CodeValueTaken = """
        EXISTS (SELECT 1 FROM dbo.MD_CodeItem WITH (UPDLOCK, HOLDLOCK)
                WHERE GroupCode = @Group AND CodeValue = @Val AND CodeID <> @ID)
        """;

    public void InsertCodeItem(string codeId, string groupCode, string? codeValue,
        string? codeName, string? codeNameEn, int sortOrder,
        string? attribute1, bool useFlag, string? description, string createdBy,
        string? parentCodeId = null, string? attribute2 = null)
        => WriteCodeItem($"""
            IF {CodeValueTaken} BEGIN ROLLBACK; SELECT 0; RETURN; END
            INSERT INTO dbo.MD_CodeItem
                   (CodeID,GroupCode,CodeValue,CodeName,CodeNameEn,
                    SortOrder,Attribute1,Attribute2,UseFlag,Description,ParentCodeID,CreatedBy,CreatedTS)
            VALUES (@ID,@Group,@Val,@Name,@NameEn,
                    @Sort,@Attr,@Attr2,@UseFlag,@Desc,@ParentID,@By,SYSDATETIME());
            """,
            codeId, groupCode, codeValue, codeName, codeNameEn, sortOrder, attribute1, attribute2, useFlag, description, parentCodeId, createdBy);

    /// <remarks>코드값은 바꿀 수 있지만(PP-APS 구간 하한) 같은 그룹의 다른 행과 겹치면 <see cref="DuplicateCodeValueException"/>.
    /// MD-030 은 코드값을 키로 보고 수정 창에서 바꾸지 않는다.</remarks>
    public void UpdateCodeItem(string codeId, string? codeValue, string? codeName,
        string? codeNameEn, int sortOrder, string? attribute1,
        bool useFlag, string? description, string modifiedBy,
        string? parentCodeId = null, string? attribute2 = null)
        => WriteCodeItem($"""
            SELECT @Group = GroupCode FROM dbo.MD_CodeItem WITH (UPDLOCK, HOLDLOCK) WHERE CodeID = @ID;
            IF {CodeValueTaken} BEGIN ROLLBACK; SELECT 0; RETURN; END
            UPDATE dbo.MD_CodeItem
            SET    CodeValue=@Val, CodeName=@Name, CodeNameEn=@NameEn,
                   SortOrder=@Sort, Attribute1=@Attr, Attribute2=@Attr2, UseFlag=@UseFlag,
                   Description=@Desc, ParentCodeID=@ParentID,
                   ModifiedBy=@By, ModifiedTS=SYSDATETIME()
            WHERE  CodeID=@ID;
            """,
            codeId, null, codeValue, codeName, codeNameEn, sortOrder, attribute1, attribute2, useFlag, description, parentCodeId, modifiedBy);

    // 확인과 쓰기를 한 트랜잭션으로. 형식·길이는 MD_CodeItem 컬럼 그대로
    void WriteCodeItem(string body, string codeId, string? groupCode, string? codeValue,
        string? codeName, string? codeNameEn, int sortOrder, string? attribute1, string? attribute2,
        bool useFlag, string? description, string? parentCodeId, string actor)
    {
        using var conn = _factory.OpenConnection();
        using var cmd  = new SqlCommand($"""
            SET NOCOUNT ON; SET XACT_ABORT ON;
            BEGIN TRAN;
            {body}
            COMMIT;
            SELECT 1;
            """, conn);
        cmd.Parameters.Add("@ID",       SqlDbType.VarChar, 41).Value    = codeId;
        var g = cmd.Parameters.Add("@Group", SqlDbType.VarChar, 20);
        g.Value = (object?)groupCode ?? DBNull.Value;
        cmd.Parameters.Add("@Val",      SqlDbType.VarChar, 20).Value    = (object?)codeValue    ?? DBNull.Value;
        cmd.Parameters.Add("@Name",     SqlDbType.NVarChar, 60).Value   = (object?)codeName     ?? DBNull.Value;
        cmd.Parameters.Add("@NameEn",   SqlDbType.NVarChar, 60).Value   = (object?)codeNameEn   ?? DBNull.Value;
        cmd.Parameters.Add("@Sort",     SqlDbType.Int).Value            = sortOrder;
        cmd.Parameters.Add("@Attr",     SqlDbType.NVarChar, 200).Value  = (object?)attribute1   ?? DBNull.Value;
        cmd.Parameters.Add("@Attr2",    SqlDbType.NVarChar, 200).Value  = (object?)attribute2   ?? DBNull.Value;
        cmd.Parameters.Add("@UseFlag",  SqlDbType.Bit).Value            = useFlag;
        cmd.Parameters.Add("@Desc",     SqlDbType.NVarChar, 500).Value  = (object?)description  ?? DBNull.Value;
        cmd.Parameters.Add("@ParentID", SqlDbType.VarChar, 41).Value    = (object?)parentCodeId ?? DBNull.Value;
        cmd.Parameters.Add("@By",       SqlDbType.VarChar, 20).Value    = actor;
        if (Convert.ToInt32(cmd.ExecuteScalar()) != 1)
            throw new DuplicateCodeValueException(groupCode ?? GroupOf(codeId) ?? "", codeValue ?? "");
    }

    string? GroupOf(string codeId)
    {
        using var conn = _factory.OpenConnection();
        using var cmd  = new SqlCommand("SELECT GroupCode FROM dbo.MD_CodeItem WHERE CodeID = @ID", conn);
        cmd.Parameters.Add("@ID", SqlDbType.VarChar, 41).Value = codeId;
        return cmd.ExecuteScalar() as string;
    }

    /// <summary>
    /// 코드값은 여러 테이블에 FK 없이 저장돼 사용처를 다 찾을 수 없다 — 프로그램이 이름으로 읽는 그룹(CodeGroupsUsedByCode)의 항목은
    /// 지우지 않고 사용 안 함으로만 끄게 하고(10-28 사용자 결정), 그 밖의 그룹 항목은 화면이 경고를 보인 뒤 지운다.
    /// 그 그룹을 전용으로 편집하는 화면(PP-APS 설정의 커버 구간)은 <paramref name="ownerEditor"/> 로 이 제한을 건너뛴다.
    /// </summary>
    public void DeleteCodeItem(string codeId, bool ownerEditor = false)
    {
        if (!ownerEditor && CodeGroupsUsedByCode.IsUsedByCode(GroupOf(codeId)))
            throw new InvalidOperationException($"Code item {codeId} belongs to a group the program reads; turn it off instead of deleting it.");
        Exec("DELETE dbo.MD_CodeItem WHERE CodeID=@I", ("@I", "MD_CodeItem.CodeID", codeId));
    }

    // ── MD-02 Item ───────────────────────────────────────────────────────
    public List<ItemRow> ListItems(string? search = null, string? itemType = null)
    {
        var sql = """
            SELECT ItemNo, ItemName, ItemType, ItemCategory, InjFlag, CarType, DefaultUOM,
                   RoutingType, MinStock, MaxStock, SafetyStock, UnitCost,
                   PGN, ALC, DrawingNo, PalletQty, MaxPalletQty, ToteFlag, ScanRequired,
                   ISNULL(ActiveFlag,1) AS ActiveFlag, IssueAddPct, MrpAllowPct, ProcureType, SAPFlag,
                   CreatedBy, CreatedTS, ModifiedBy, ModifiedTS, PoMinStock, OperUOM
            FROM   dbo.MD_Item
            """ + " WHERE 1=1" + (string.IsNullOrWhiteSpace(search) ? "" :
            " AND (ItemNo LIKE @S OR ItemName LIKE @S OR ItemCategory LIKE @S OR CarType LIKE @S OR PGN LIKE @S OR ALC LIKE @S)") +
            (string.IsNullOrWhiteSpace(itemType) ? "" : " AND ItemType = @ItemType") +
            " ORDER BY ItemNo";
        var parameters = new List<(string, string?, object?)>();
        if (!string.IsNullOrWhiteSpace(search)) parameters.Add(("@S", "MD_Item.ItemName", "%" + search.Trim() + "%"));
        if (!string.IsNullOrWhiteSpace(itemType)) parameters.Add(("@ItemType", "MD_Item.ItemType", itemType));
        var p = parameters.ToArray();
        return Query(sql, r => new ItemRow(
            r.GetString("ItemNo"),
            r.GetString("ItemName"),
            r["ItemType"]      as string,
            r["ItemCategory"]  as string,
            (bool)r["InjFlag"],
            r["CarType"]       as string,
            r["DefaultUOM"]    as string,
            r["RoutingType"]   as string,
            r["MinStock"]      is decimal mn  ? mn  : null,
            r["MaxStock"]      is decimal mx  ? mx  : null,
            r["SafetyStock"]   is decimal ss  ? ss  : null,
            r["UnitCost"]      is decimal uc  ? uc  : null,
            r["PGN"]           as string,
            r["ALC"]           as string,
            r["DrawingNo"]     as string,
            r["PalletQty"]     as int?,
            r["MaxPalletQty"]  as int?,
            (bool)r["ToteFlag"],
            (bool)r["ActiveFlag"],
            r["CreatedBy"]     as string,
            r["CreatedTS"]     is DateTime ct ? ct : null,
            r["ModifiedBy"]    as string,
            r["ModifiedTS"]    is DateTime mt ? mt : null,
            (bool)r["ScanRequired"],
            (bool)r["SAPFlag"],
            r["ProcureType"]   as string,
            r["IssueAddPct"]   is decimal ia ? ia : null,
            r["MrpAllowPct"]   is decimal ma ? ma : null,
            r["PoMinStock"]    is decimal po ? po : 0,
            r["OperUOM"]       as string), p);
    }

    public bool UpdateMaterialUnitCost(string itemNo, decimal unitCost, decimal? originalCost, string modifiedBy)
    {
        if (unitCost < 0 || unitCost > 999999999999.99m || decimal.Round(unitCost, 2) != unitCost)
            throw new ArgumentOutOfRangeException(nameof(unitCost));
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand("""
            UPDATE dbo.MD_Item SET UnitCost=@Cost, ModifiedBy=@By, ModifiedTS=SYSDATETIME()
            WHERE ItemNo=@No AND ItemType='MATERIAL'
              AND (UnitCost=@Original OR (UnitCost IS NULL AND @Original IS NULL))
            """, conn);
        // 형식·길이 = 컬럼(ColumnParams, 10-12) — @Original 은 읽어 온 값과 그대로 비교하므로 같은 컬럼 형식으로
        ColumnParams.Add(cmd, "@No",       "MD_Item.ItemNo",     itemNo);
        ColumnParams.Add(cmd, "@Cost",     "MD_Item.UnitCost",   unitCost);
        ColumnParams.Add(cmd, "@Original", "MD_Item.UnitCost",   originalCost);
        ColumnParams.Add(cmd, "@By",       "MD_Item.ModifiedBy", modifiedBy);
        return cmd.ExecuteNonQuery() == 1;
    }

    /// <summary>운영용 UOM 이 있는 품목만(품번 → 운영용 UOM, 11-30) — 화면 환산용(UomFormat 이 5분 캐시).</summary>
    public Dictionary<string, string> ListItemOperUoms()
        => Query("SELECT ItemNo, OperUOM FROM dbo.MD_Item WHERE NULLIF(LTRIM(RTRIM(OperUOM)), '') IS NOT NULL",
                 r => (Item: r.GetString(0), Oper: r.GetString(1).Trim()))
           .ToDictionary(x => x.Item, x => x.Oper, StringComparer.OrdinalIgnoreCase);

    public HashSet<string> ListResinItemNos()
        => Query("SELECT ItemNo FROM dbo.MD_Item WHERE UPPER(LTRIM(RTRIM(ItemCategory)))='RESIN'",r=>r.GetString(0))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    public bool ItemExists(string itemNo)
    {
        using var conn = _factory.OpenConnection();
        using var cmd  = new SqlCommand(
            "SELECT COUNT(1) FROM dbo.MD_Item WHERE ItemNo=@N", conn);
        ColumnParams.AddFilter(cmd, "@N", "MD_Item.ItemNo", itemNo);
        return (int)cmd.ExecuteScalar()! > 0;
    }

    // InjFlag(사출품 여부)는 품목 유형 SUB 만 가진다.
    public const string ItemTypeSub = "SUB";

    /// <summary>SUB 가 아닌 품목은 사출품 여부를 끈다 — 저장 직전에 적용.</summary>
    public static bool NormalizeInjFlag(string? itemType, bool injFlag)
        => injFlag && string.Equals(itemType?.Trim(), ItemTypeSub, StringComparison.OrdinalIgnoreCase);

    // 조달형태 공통코드 그룹(10-20) — INHOUSE 내작·PURCHASE 매입·PAID_SUP 유상사급·FREE_SUP 무상사급
    public const string ProcureTypeGroup = "PROCURE_TYPE";

    /// <summary>조달형태 저장값 — 앞뒤 공백을 지운 대문자, 빈 값은 NULL.</summary>
    public static string? NormalizeProcureType(string? procureType)
        => string.IsNullOrWhiteSpace(procureType) ? null : procureType.Trim().ToUpperInvariant();

    // 추가 불출율·MRP 여유율(%, 10-20) — 0~100, 0 은 NULL(= 0%)로 저장한다
    public const decimal AllowancePctMax = 100m;

    /// <summary>비율 저장값 — null·0 은 NULL, 0 미만·100 초과는 거부.</summary>
    public static decimal? NormalizeAllowancePct(decimal? pct, string name)
    {
        if (pct is null || pct == 0) return null;
        if (pct < 0 || pct > AllowancePctMax) throw new ArgumentOutOfRangeException(name, pct, $"{name} must be between 0 and {AllowancePctMax}.");
        return pct;
    }

    public void InsertItem(string itemNo, string itemName,
        string? itemType, string? itemCategory, bool injFlag, string? carType, string? defaultUom,
        string? routingType, decimal? minStock, decimal? maxStock, decimal? safetyStock,
        decimal? unitCost, string? pgn, string? alc, string? drawingNo,
        int? palletQty, int? maxPalletQty, bool toteFlag,
        bool activeFlag, string createdBy, bool scanRequired = false, string? procureType = null,
        decimal? issueAddPct = null, decimal? mrpAllowPct = null, decimal? poMinStock = null, string? operUom = null)
    {
        ValidateQuantityUnit(defaultUom);
        ValidatePoMinStock(poMinStock);
        operUom = NormalizeOperUom(defaultUom, operUom);
        Exec("""
            INSERT INTO dbo.MD_Item
                   (ItemNo,ItemName,ItemType,ItemCategory,InjFlag,CarType,DefaultUOM,
                    RoutingType,MinStock,MaxStock,SafetyStock,UnitCost,
                    PGN,ALC,DrawingNo,PalletQty,MaxPalletQty,ToteFlag,ActiveFlag,CreatedBy,CreatedTS,ScanRequired,IssueAddPct,MrpAllowPct,ProcureType,PoMinStock,OperUOM)
            VALUES (@No,@Name,@Type,@Cat,@Inj,@Car,@Uom,
                    @Route,@Min,@Max,@Safe,@Cost,
                    @PGN,@ALC,@Draw,@Pallet,@MaxPallet,@Tote,@Active,@By,SYSDATETIME(),@BoxScan,@IssuePct,@MrpPct,@Proc,@PoMin,@OperUom)
            """,
            ("@No", "MD_Item.ItemNo", itemNo),   ("@Name", "MD_Item.ItemName", itemName),
            ("@Type", "MD_Item.ItemType", itemType), ("@Cat", "MD_Item.ItemCategory", itemCategory), ("@Car", "MD_Item.CarType", carType),
            ("@Inj", "MD_Item.InjFlag", NormalizeInjFlag(itemType, injFlag)),
            ("@Uom", "MD_Item.DefaultUOM", defaultUom),
            ("@Route", "MD_Item.RoutingType", routingType), ("@Min", "MD_Item.MinStock", minStock),  ("@Max", "MD_Item.MaxStock", maxStock),
            ("@Safe", "MD_Item.SafetyStock", safetyStock), ("@Cost", "MD_Item.UnitCost", unitCost), ("@PGN", "MD_Item.PGN", pgn),
            ("@ALC", "MD_Item.ALC", alc),      ("@Draw", "MD_Item.DrawingNo", drawingNo), ("@Active", "MD_Item.ActiveFlag", activeFlag),
            ("@Pallet", "MD_Item.PalletQty", palletQty), ("@MaxPallet", "MD_Item.MaxPalletQty", maxPalletQty), ("@Tote", "MD_Item.ToteFlag", toteFlag),
            ("@By", "MD_Item.CreatedBy", createdBy), ("@BoxScan", "MD_Item.ScanRequired", scanRequired),
            ("@IssuePct", "MD_Item.IssueAddPct", NormalizeAllowancePct(issueAddPct, nameof(issueAddPct))),
            ("@MrpPct", "MD_Item.MrpAllowPct", NormalizeAllowancePct(mrpAllowPct, nameof(mrpAllowPct))),
            ("@Proc", "MD_Item.ProcureType", NormalizeProcureType(procureType)), ("@PoMin", "MD_Item.PoMinStock", poMinStock??0),
            ("@OperUom", "MD_Item.OperUOM", string.IsNullOrEmpty(operUom) ? null : operUom));
    }

    // SAPFlag 는 쓰지 않는다(SAP 수신만 쓴다). SAP 수신 품목(SAPFlag=1)은 SAP 가 보내는 칸(SapInMasters IF-M02 — 품명·유형·분류·사출·라우팅·
    // 최소·최대·안전재고·단가·적입수량·사용·조달형태)을 저장된 값 그대로 두고(12-01), MES 전용 칸만 바꾼다. 기본 단위는 아래 51832 로 거부.
    // procureType·두 비율이 null 이면 저장된 값을 그대로 둔다(값을 넘기지 않는 저장 경로가 지우지 않게)
    // — 조달형태를 비우려면 빈 문자열, 비율을 비우려면 0.
    // BOM 라인 단위는 구성품의 기본 단위를 따르므로(10-23) 단위를 바꾸면 이 품목을 구성품으로 쓰는 BOM 라인(모든 버전)의 단위도 같은 트랜잭션에서 바꾼다 — 바꾼 라인 수를 돌려준다
    public int UpdateItem(string itemNo, string itemName,
        string? itemType, string? itemCategory, bool injFlag, string? carType, string? defaultUom,
        string? routingType, decimal? minStock, decimal? maxStock, decimal? safetyStock,
        decimal? unitCost, string? pgn, string? alc, string? drawingNo,
        int? palletQty, int? maxPalletQty, bool toteFlag,
        bool activeFlag, string modifiedBy, bool scanRequired = false, string? procureType = null,
        decimal? issueAddPct = null, decimal? mrpAllowPct = null, decimal? poMinStock = null, string? operUom = null)
    {
        ValidateQuantityUnit(defaultUom);
        ValidatePoMinStock(poMinStock);
        operUom = NormalizeOperUom(defaultUom, operUom);
        try { return UpdateItemCore(itemNo, itemName, itemType, itemCategory, injFlag, carType, defaultUom, routingType, minStock, maxStock, safetyStock,
                                    unitCost, pgn, alc, drawingNo, palletQty, maxPalletQty, toteFlag, activeFlag, modifiedBy, scanRequired,
                                    procureType, issueAddPct, mrpAllowPct, poMinStock, operUom); }
        catch (SqlException ex) when (ex.Number == 51832) { throw new ItemUomLockedException(itemNo); }
    }

    int UpdateItemCore(string itemNo, string itemName,
        string? itemType, string? itemCategory, bool injFlag, string? carType, string? defaultUom,
        string? routingType, decimal? minStock, decimal? maxStock, decimal? safetyStock,
        decimal? unitCost, string? pgn, string? alc, string? drawingNo,
        int? palletQty, int? maxPalletQty, bool toteFlag,
        bool activeFlag, string modifiedBy, bool scanRequired, string? procureType,
        decimal? issueAddPct, decimal? mrpAllowPct, decimal? poMinStock, string? operUom)
    {
        return Convert.ToInt32(ExecScalar($"""
            SET NOCOUNT ON;
            SET XACT_ABORT ON;
            BEGIN TRANSACTION;
            DECLARE @OldUom varchar(10), @Sap bit = 0;
            SELECT @OldUom = DefaultUOM, @Sap = ISNULL(SAPFlag, 0) FROM dbo.MD_Item WITH (UPDLOCK, HOLDLOCK) WHERE ItemNo = @No;
            IF EXISTS (SELECT 1 FROM dbo.MD_Item mi
                       WHERE mi.ItemNo = @No AND ISNULL(mi.DefaultUOM, '') <> ISNULL(@Uom, '')
                         AND (ISNULL(mi.SAPFlag, 0) = 1 OR {ItemStockOrResultSql("mi.ItemNo")}))
                THROW 51832, 'Item unit is locked: SAP item, or the item has stock or production records.', 1;
            UPDATE dbo.MD_Item
            SET    ItemName=CASE WHEN @Sap = 1 THEN ItemName ELSE @Name END, ItemType=CASE WHEN @Sap = 1 THEN ItemType ELSE @Type END,
                   ItemCategory=CASE WHEN @Sap = 1 THEN ItemCategory ELSE @Cat END, InjFlag=CASE WHEN @Sap = 1 THEN InjFlag ELSE @Inj END, CarType=@Car, DefaultUOM=@Uom, RoutingType=CASE WHEN @Sap = 1 THEN RoutingType ELSE @Route END,
                   MinStock=CASE WHEN @Sap = 1 THEN MinStock ELSE @Min END, MaxStock=CASE WHEN @Sap = 1 THEN MaxStock ELSE @Max END,
                   SafetyStock=CASE WHEN @Sap = 1 THEN SafetyStock ELSE @Safe END, UnitCost=CASE WHEN @Sap = 1 THEN UnitCost ELSE @Cost END,
                   PGN=@PGN, ALC=@ALC, DrawingNo=@Draw,
                   PalletQty=CASE WHEN @Sap = 1 THEN PalletQty ELSE @Pallet END, MaxPalletQty=@MaxPallet, ToteFlag=@Tote, ScanRequired=@BoxScan,
                   ActiveFlag=CASE WHEN @Sap = 1 THEN ActiveFlag ELSE @Active END, ProcureType=CASE WHEN @Sap = 1 OR @Proc IS NULL THEN ProcureType ELSE NULLIF(@Proc, '') END,
                   {(issueAddPct is null ? "" : "IssueAddPct=@IssuePct, ")}{(mrpAllowPct is null ? "" : "MrpAllowPct=@MrpPct, ")}
                   {(poMinStock is null ? "" : "PoMinStock=@PoMin, ")}
                   {(operUom is null ? "" : "OperUOM=NULLIF(@OperUom, ''), ")}
                   ModifiedBy=@By, ModifiedTS=SYSDATETIME()
            WHERE  ItemNo=@No;
            DECLARE @BomLines int = 0;
            IF ISNULL(@OldUom, '') <> ISNULL(@Uom, '')
            BEGIN
                UPDATE dbo.MD_Bom SET UOM = @Uom, ModifiedBy = @By, ModifiedTS = SYSDATETIME()
                WHERE  CompItemNo = @No AND ISNULL(UOM, '') <> ISNULL(@Uom, '');
                SET @BomLines = @@ROWCOUNT;
            END;
            COMMIT TRANSACTION;
            SELECT @BomLines;
            """,
            ("@No", "MD_Item.ItemNo", itemNo),   ("@Name", "MD_Item.ItemName", itemName),
            ("@Type", "MD_Item.ItemType", itemType), ("@Cat", "MD_Item.ItemCategory", itemCategory), ("@Car", "MD_Item.CarType", carType),
            ("@Inj", "MD_Item.InjFlag", NormalizeInjFlag(itemType, injFlag)),
            ("@Uom", "MD_Item.DefaultUOM", defaultUom),
            ("@Route", "MD_Item.RoutingType", routingType), ("@Min", "MD_Item.MinStock", minStock),  ("@Max", "MD_Item.MaxStock", maxStock),
            ("@Safe", "MD_Item.SafetyStock", safetyStock), ("@Cost", "MD_Item.UnitCost", unitCost), ("@PGN", "MD_Item.PGN", pgn),
            ("@ALC", "MD_Item.ALC", alc),      ("@Draw", "MD_Item.DrawingNo", drawingNo), ("@Active", "MD_Item.ActiveFlag", activeFlag),
            ("@Pallet", "MD_Item.PalletQty", palletQty), ("@MaxPallet", "MD_Item.MaxPalletQty", maxPalletQty), ("@Tote", "MD_Item.ToteFlag", toteFlag),
            ("@By", "MD_Item.ModifiedBy", modifiedBy), ("@BoxScan", "MD_Item.ScanRequired", scanRequired),
            ("@Proc", "MD_Item.ProcureType", procureType is null ? null : NormalizeProcureType(procureType) ?? ""),
            ("@IssuePct", "MD_Item.IssueAddPct", NormalizeAllowancePct(issueAddPct, nameof(issueAddPct))),
            ("@MrpPct", "MD_Item.MrpAllowPct", NormalizeAllowancePct(mrpAllowPct, nameof(mrpAllowPct))),
            ("@PoMin", "MD_Item.PoMinStock", poMinStock),
            ("@OperUom", "MD_Item.OperUOM", operUom)));
    }

    /// <summary>
    /// 운영용 UOM(MD_Item.OperUOM, 11-30) 저장값 — null 은 「바꾸지 않음」(수정)·「없음」(등록), 빈 값·기본 UOM 과 같은 값은 ""(지움 = 기본 UOM 그대로 씀).
    /// 기본 UOM 과 호환되지 않는 단위(<see cref="Services.UomConversion"/>)는 거부한다 — 예) 기본 G 면 KG·G 만.
    /// </summary>
    string? NormalizeOperUom(string? defaultUom, string? operUom)
    {
        if (operUom is null) return null;
        var oper = operUom.Trim().ToUpperInvariant();
        if (oper.Length == 0 || string.Equals(oper, defaultUom?.Trim(), StringComparison.OrdinalIgnoreCase)) return "";
        if (!new Services.UomConversion(ListUoms(includeRetired: true)).CanConvert(defaultUom, oper))
            throw new ArgumentException($"Operational unit {oper} is not convertible from the default unit {defaultUom}.");
        return oper;
    }

    public static void ValidatePoMinStock(decimal? value)
    {
        if(value is <0 or >999999999.999m || value.HasValue && decimal.Round(value.Value,6)!=value.Value)
            throw new ArgumentOutOfRangeException(nameof(value),"PO MIN STOCK must be nonnegative with up to six decimal places.");
    }

    public bool UpdateItemPoMinStock(string itemNo,decimal quantity,decimal original,string actor)
    {
        ValidatePoMinStock(quantity);
        using var c=_factory.OpenConnection();
        using var cmd=new SqlCommand("""
            SET QUOTED_IDENTIFIER ON;
            SET ANSI_NULLS ON;
            UPDATE dbo.MD_Item SET PoMinStock=@Qty,ModifiedBy=@Actor,ModifiedTS=SYSDATETIME()
            WHERE ItemNo=@Item AND PoMinStock=@Original AND ISNULL(ActiveFlag,1)=1;
            """,c);
        ColumnParams.Add(cmd,"@Qty","MD_Item.PoMinStock",quantity);
        ColumnParams.Add(cmd,"@Original","MD_Item.PoMinStock",original);
        ColumnParams.Add(cmd,"@Item","MD_Item.ItemNo",itemNo);
        ColumnParams.Add(cmd,"@Actor","MD_Item.ModifiedBy",actor);
        return cmd.ExecuteNonQuery()==1;
    }

    /// <summary>재고·실적이 있는 품목(10-20)이나 SAP 연동 품목(SAPFlag, 12-01)의 기본 단위를 바꾸려 했다.</summary>
    public sealed class ItemUomLockedException(string itemNo)
        : InvalidOperationException($"The unit of item {itemNo} cannot change: SAP item, or the item has stock or production records.")
    {
        public string ItemNo { get; } = itemNo;
    }

    public static bool IsQuantityUnit(string? unit) => !string.IsNullOrWhiteSpace(unit)
        && unit.Trim().ToUpperInvariant() is not ("BOX" or "PLT" or "PALLET");

    static void ValidateQuantityUnit(string? unit)
    {
        if (!string.IsNullOrWhiteSpace(unit) && !IsQuantityUnit(unit))
            throw new ArgumentException("Select a quantity unit such as EA, SH, KG, G or M. BOX and PALLET are packaging only.");
    }

    const string ItemUsageSql = """
        IF NOT EXISTS (SELECT 1 FROM dbo.MD_Item WITH (UPDLOCK, HOLDLOCK) WHERE ItemNo = @K) RETURN;
        INSERT @r SELECT 'BOM', VersionID FROM dbo.MD_BomVersion WHERE RootItemNo = @K
            UNION SELECT 'BOM', ISNULL(VersionID, BOMID) FROM dbo.MD_Bom WHERE ParentItemNo = @K OR CompItemNo = @K;
        INSERT @r SELECT 'BOP', ISNULL(StationCode, '-') + ' #' + ISNULL(CAST(StepSeq AS varchar(10)), '-') FROM dbo.MD_Bop WHERE ItemNo = @K;
        INSERT @r SELECT 'WO', WoNumber FROM dbo.PP_WorkOrder WHERE ItemNo = @K
            UNION SELECT 'WO', w.WoNumber FROM dbo.PP_WorkOrderRouting s JOIN dbo.PP_WorkOrder w ON w.WoID = s.WoID WHERE s.ItemNo = @K;
        INSERT @r SELECT DISTINCT 'MOLD',  MoldID FROM dbo.MD_MoldItem WHERE ItemNo = @K;
        INSERT @r SELECT DISTINCT 'RESIN', MoldID FROM dbo.MD_MoldItem WHERE ResinItemNo = @K;
        INSERT @r SELECT 'SO', SoNumber + ISNULL('-' + CAST(SoLineNo AS varchar(10)), '') FROM dbo.PP_CustomerOrder WHERE ItemNo = @K;
        IF OBJECT_ID(N'dbo.MD_LocationPart',N'U') IS NULL
            INSERT @r SELECT 'LOCATION',LocationID FROM dbo.MD_Location WHERE PartNo=@K;
        ELSE
            INSERT @r EXEC sys.sp_executesql N'SELECT ''LOCATION'',LocationID FROM dbo.MD_LocationPart WHERE PartNo=@K',N'@K varchar(20)',@K;
        INSERT @r SELECT DISTINCT 'SHIPORDER',O.OrderNo FROM dbo.FG_ShippingOrder O JOIN dbo.FG_ShippingOrderLine L ON L.OrderID=O.OrderID WHERE L.PartNo=@K;
        INSERT @r SELECT 'LOT', ISNULL(LotCode, CAST(LotID AS varchar(20))) FROM dbo.tbl_Lot WHERE ItemNo = @K;
        INSERT @r SELECT DISTINCT 'STOCK', ISNULL(LocationNo, '-') FROM dbo.WH_Inventory
            WHERE PartNo COLLATE DATABASE_DEFAULT = @K COLLATE DATABASE_DEFAULT AND Qty <> 0;
        INSERT @r SELECT 'VENDOR', VendorID FROM dbo.SCM_ItemVendor WHERE ItemNo = @K;
        """;

    public List<UsageRef> ItemUsages(string itemNo) => UsagesOf(ItemUsageSql, itemNo);

    /// <summary>
    /// 사용처가 하나도 없을 때만 품목을 지우고 빈 목록을 돌려준다. 사용처가 있으면 지우지 않고 그 목록을 돌려준다 —
    /// FK 가 없으므로(사용자 결정) 고아 행을 막는 책임이 여기 있다. 사용처 = BOM(버전 최상위·부모·구성품)·BOP·작업지시(헤더·단계 품번)·
    /// 금형(품번·레진)·수주·LOT·재고(수량 ≠ 0 위치)·공급사 매핑. 이력·계획 스냅샷 테이블(MRP·APS·예측·QC 기록 등)은 보지 않는다.
    /// </summary>
    public List<UsageRef> DeleteItem(string itemNo)
        => DeleteIfUnused(ItemUsageSql, "DELETE dbo.MD_Item WHERE ItemNo = @K;", itemNo);

    /// <summary>삭제를 막은 사용처 한 종류 — Kind 코드, 건수, 앞 3건 예시(쉼표 구분).</summary>
    public sealed record UsageRef(string Kind, int Count, string? Samples);

    // 삭제 확인창을 띄우기 전에 사용처만 본다 — 실제 삭제는 DeleteIfUnused 가 같은 SQL 로 다시 검사한다
    List<UsageRef> UsagesOf(string collectSql, string key, int keyLength = 20)
        => DeleteIfUnused(collectSql, "", key, checkOnly: true, keyLength: keyLength);

    // 키 행을 잠근 채 사용처(@r: K = 종류, R = 식별값)를 모아 없으면 지운다. 한 트랜잭션이라 검사와 삭제 사이에 새 사용처가 끼지 않는다
    List<UsageRef> DeleteIfUnused(string collectSql, string deleteSql, string key, bool checkOnly = false, int keyLength = 20)
    {
        var sql = $"""
            SET NOCOUNT ON;
            DECLARE @r TABLE (K varchar(10), R nvarchar(100));
            {collectSql}
            IF EXISTS (SELECT 1 FROM @r)
            BEGIN
                SELECT K, COUNT(*) AS Cnt, STRING_AGG(CASE WHEN rn <= 3 THEN R END, ', ') WITHIN GROUP (ORDER BY rn) AS Samples
                FROM  (SELECT K, R, ROW_NUMBER() OVER (PARTITION BY K ORDER BY R DESC) AS rn FROM @r) x
                GROUP BY K;
                RETURN;
            END
            {deleteSql}
            """;
        using var conn = _factory.OpenConnection();
        using var tx   = conn.BeginTransaction();
        var refs = new List<UsageRef>();
        using (var cmd = new SqlCommand(sql, conn, tx))
        {
            cmd.Parameters.Add("@K", SqlDbType.VarChar, keyLength).Value = key;
            using var r = cmd.ExecuteReader();
            while (r.Read()) refs.Add(new((string)r["K"], (int)r["Cnt"], r["Samples"] as string));
        }
        if (refs.Count > 0 || checkOnly) { tx.Rollback(); return refs; }
        tx.Commit();
        return refs;
    }

    // ── MD-03 BomVersion ─────────────────────────────────────────────────
    public List<BomVersionRow> ListBomVersions(string? statusFilter = null)
    {
        var where = statusFilter is null ? "" : " WHERE v.Status = @S";
        var p     = statusFilter is null
            ? Array.Empty<(string, string?, object?)>()
            : new (string, string?, object?)[] { ("@S", "MD_BomVersion.Status", (object?)statusFilter) };
        return Query($"""
            SELECT v.VersionID, v.RootItemNo,
                   ISNULL(i.ItemName,'') AS RootItemName,
                   v.VersionNo, v.EffFrom, v.EffTo,
                   v.ChangeType, v.ChangeReason,
                   v.RequestedBy, v.ApprovedBy, v.ApprovedTS,
                   ISNULL(v.Status,'DRAFT') AS Status, v.SAPFlag,
                   v.CreatedBy, v.CreatedTS, v.ModifiedBy, v.ModifiedTS
            FROM   dbo.MD_BomVersion v
            LEFT JOIN dbo.MD_Item i ON i.ItemNo = v.RootItemNo
            {where}
            ORDER  BY v.CreatedTS DESC
            """,
            r => new BomVersionRow(
                r.GetString("VersionID"),
                r["RootItemNo"]   as string,
                r.GetString("RootItemName"),
                r["VersionNo"]    as string,
                r["EffFrom"]      is DateTime ef ? DateOnly.FromDateTime(ef) : null,
                r["EffTo"]        is DateTime et ? DateOnly.FromDateTime(et) : null,
                r["ChangeType"]   as string,
                r["ChangeReason"] as string,
                r["RequestedBy"]  as string,
                r["ApprovedBy"]   as string,
                r["ApprovedTS"]   is DateTime at ? at : null,
                r["Status"]       as string ?? "DRAFT",
                r["CreatedBy"]    as string,
                r["CreatedTS"]    is DateTime ct ? ct : null,
                r["ModifiedBy"]   as string,
                r["ModifiedTS"]   is DateTime mt ? mt : null,
                (bool)r["SAPFlag"]), p);
    }

    public bool BomVersionExists(string versionId)
    {
        using var conn = _factory.OpenConnection();
        using var cmd  = new SqlCommand(
            "SELECT COUNT(1) FROM dbo.MD_BomVersion WHERE VersionID=@V", conn);
        ColumnParams.AddFilter(cmd, "@V", "MD_BomVersion.VersionID", versionId);
        return (int)cmd.ExecuteScalar()! > 0;
    }

    public void InsertBomVersion(string versionId, string? rootItemNo, string? versionNo,
        DateOnly? effFrom, DateOnly? effTo, string? changeType, string? changeReason,
        string createdBy)
        => Exec("""
            INSERT INTO dbo.MD_BomVersion
                   (VersionID,RootItemNo,VersionNo,EffFrom,EffTo,
                    ChangeType,ChangeReason,Status,CreatedBy,CreatedTS)
            VALUES (@ID,@Root,@VNo,@EF,@ET,@CT,@CR,'DRAFT',@By,SYSDATETIME())
            """,
            ("@ID", "MD_BomVersion.VersionID", versionId),  ("@Root", "MD_BomVersion.RootItemNo", rootItemNo), ("@VNo", "MD_BomVersion.VersionNo", versionNo),
            ("@EF", "MD_BomVersion.EffFrom", effFrom.HasValue ? (object)effFrom.Value.ToDateTime(TimeOnly.MinValue) : DBNull.Value),
            ("@ET", "MD_BomVersion.EffTo", effTo.HasValue   ? (object)effTo.Value.ToDateTime(TimeOnly.MinValue)   : DBNull.Value),
            ("@CT", "MD_BomVersion.ChangeType", changeType),  ("@CR", "MD_BomVersion.ChangeReason", changeReason), ("@By", "MD_BomVersion.CreatedBy", createdBy));

    /// <summary>DRAFT 버전만 고친다. 다른 사용자가 이미 상태를 바꿨으면 false(변경 없음). SAPFlag 는 건드리지 않는다(SAP 수신만 쓴다).</summary>
    public bool UpdateBomVersion(string versionId, string? rootItemNo, string? versionNo,
        DateOnly? effFrom, DateOnly? effTo, string? changeType, string? changeReason,
        string modifiedBy)
        => ExecCount("""
            UPDATE dbo.MD_BomVersion
            SET    RootItemNo=@Root, VersionNo=@VNo, EffFrom=@EF, EffTo=@ET,
                   ChangeType=@CT, ChangeReason=@CR,
                   ModifiedBy=@By, ModifiedTS=SYSDATETIME()
            WHERE  VersionID=@ID AND Status='DRAFT'
            """,
            ("@ID", "MD_BomVersion.VersionID", versionId),  ("@Root", "MD_BomVersion.RootItemNo", rootItemNo), ("@VNo", "MD_BomVersion.VersionNo", versionNo),
            ("@EF", "MD_BomVersion.EffFrom", effFrom.HasValue ? (object)effFrom.Value.ToDateTime(TimeOnly.MinValue) : DBNull.Value),
            ("@ET", "MD_BomVersion.EffTo", effTo.HasValue   ? (object)effTo.Value.ToDateTime(TimeOnly.MinValue)   : DBNull.Value),
            ("@CT", "MD_BomVersion.ChangeType", changeType), ("@CR", "MD_BomVersion.ChangeReason", changeReason), ("@By", "MD_BomVersion.ModifiedBy", modifiedBy)) > 0;

    /// <summary>
    /// DRAFT 버전을 라인째 한 트랜잭션으로 지운다. 다른 사용자가 이미 승인 요청·승인 등으로 상태를 바꿨거나
    /// 버전이 없으면 아무것도 지우지 않고 false — 승인된 BOM 이 라인 없이 남아 MRP·코어 해석·APS 가 빈 BOM 을 보는 일을 막는다.
    /// </summary>
    public bool DeleteBomVersion(string versionId)
    {
        using var conn = _factory.OpenConnection();
        using var tx   = conn.BeginTransaction();
        using (var cmd = new SqlCommand(
            "SELECT Status FROM dbo.MD_BomVersion WITH (UPDLOCK, HOLDLOCK) WHERE VersionID=@V", conn, tx))
        {
            cmd.Parameters.Add("@V", SqlDbType.VarChar, 24).Value = versionId;
            if ((cmd.ExecuteScalar() as string) != "DRAFT") { tx.Rollback(); return false; }
        }
        using (var cmd = new SqlCommand("""
            DELETE dbo.MD_Bom WHERE VersionID=@V;
            DELETE dbo.MD_BomVersion WHERE VersionID=@V AND Status='DRAFT';
            """, conn, tx))
        {
            cmd.Parameters.Add("@V", SqlDbType.VarChar, 24).Value = versionId;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
        return true;
    }

    /// <summary>승인 요청하려는 버전에 활성 구성요소(BOM 라인)가 하나도 없다(10-20 — 빈 BOM 은 승인 요청할 수 없다).</summary>
    public sealed class BomHasNoLinesException(string versionId)
        : InvalidOperationException($"BOM version {versionId} has no active component lines.")
    {
        public string VersionId { get; } = versionId;
    }

    /// <summary>
    /// DRAFT → PENDING. 다른 사용자가 이미 상태를 바꿨으면 false(변경 없음).
    /// 활성 구성요소가 없으면 <see cref="BomHasNoLinesException"/> — 버전 행을 잠그고 보므로 라인 저장(같은 행을 잠그고 DRAFT 확인)과 엇갈리지 않는다.
    /// </summary>
    public bool RequestBomApproval(string versionId, string requestedBy)
    {
        using var conn = _factory.OpenConnection();
        using var tx   = conn.BeginTransaction();
        string? status; int lines;
        using (var cmd = new SqlCommand("""
            SELECT v.Status,
                   (SELECT COUNT(*) FROM dbo.MD_Bom b WHERE b.VersionID = v.VersionID AND ISNULL(b.ActiveFlag,1) = 1) AS Lines
            FROM   dbo.MD_BomVersion v WITH (UPDLOCK, HOLDLOCK)
            WHERE  v.VersionID = @V
            """, conn, tx))
        {
            ColumnParams.AddFilter(cmd, "@V", "MD_BomVersion.VersionID", versionId);
            using var r = cmd.ExecuteReader();
            if (!r.Read()) { r.Close(); tx.Rollback(); return false; }
            status = r["Status"] as string;
            lines  = (int)r["Lines"];
        }
        if (status != "DRAFT") { tx.Rollback(); return false; }
        if (lines == 0) { tx.Rollback(); throw new BomHasNoLinesException(versionId); }

        using (var cmd = new SqlCommand("""
            UPDATE dbo.MD_BomVersion
            SET    Status='PENDING', RequestedBy=@By,
                   ModifiedBy=@By, ModifiedTS=SYSDATETIME()
            WHERE  VersionID=@V AND Status='DRAFT'
            """, conn, tx))
        {
            ColumnParams.Add(cmd, "@V",  "MD_BomVersion.VersionID",   versionId);
            ColumnParams.Add(cmd, "@By", "MD_BomVersion.RequestedBy", requestedBy);
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
        return true;
    }

    /// <summary>
    /// PENDING 버전을 승인하고, 기간이 겹치는 같은 품번의 기존 승인 버전 종료일을 닫는다(규칙 <see cref="BomVersionRules.PlanApproval"/>).
    /// 닫을 수 없으면 아무것도 바꾸지 않고 Conflict 를 채워 돌려준다. PENDING 이 아니면(다른 사용자가 이미 처리) null(변경 없음).
    /// </summary>
    public BomVersionRules.ApprovalPlan? ApproveBomVersion(string versionId, string approvedBy)
    {
        using var conn = _factory.OpenConnection();
        using var tx   = conn.BeginTransaction();

        DateOnly? from = null, to = null; string? root = null; bool pending = false;
        using (var cmd = new SqlCommand("""
            SELECT RootItemNo, EffFrom, EffTo, Status FROM dbo.MD_BomVersion WITH (UPDLOCK, HOLDLOCK) WHERE VersionID=@V
            """, conn, tx))
        {
            cmd.Parameters.Add("@V", SqlDbType.VarChar, 24).Value = versionId;
            using var r = cmd.ExecuteReader();
            if (r.Read())
            {
                root    = r["RootItemNo"] as string;
                from    = r["EffFrom"] is DateTime f ? DateOnly.FromDateTime(f) : null;
                to      = r["EffTo"]   is DateTime t ? DateOnly.FromDateTime(t) : null;
                pending = (r["Status"] as string) == "PENDING";
            }
        }
        if (!pending) { tx.Rollback(); return null; }

        var others = new List<BomVersionRules.Range>();
        using (var cmd = new SqlCommand("""
            SELECT VersionID, EffFrom, EffTo FROM dbo.MD_BomVersion WITH (UPDLOCK, HOLDLOCK)
            WHERE  RootItemNo=@Root AND VersionID<>@V AND Status='APPROVED'
            """, conn, tx))
        {
            cmd.Parameters.Add("@V",    SqlDbType.VarChar, 24).Value = versionId;
            cmd.Parameters.Add("@Root", SqlDbType.VarChar, 20).Value = (object?)root ?? DBNull.Value;
            using var r = cmd.ExecuteReader();
            while (r.Read())
                others.Add(new((string)r["VersionID"],
                    r["EffFrom"] is DateTime f ? DateOnly.FromDateTime(f) : null,
                    r["EffTo"]   is DateTime t ? DateOnly.FromDateTime(t) : null));
        }

        var plan = BomVersionRules.PlanApproval(new(versionId, from, to), others);
        if (plan.Conflict is not null) { tx.Rollback(); return plan; }

        foreach (var (id, newTo) in plan.Close)
        {
            using var cmd = new SqlCommand("""
                UPDATE dbo.MD_BomVersion SET EffTo=@To, ModifiedBy=@By, ModifiedTS=SYSDATETIME() WHERE VersionID=@V
                """, conn, tx);
            cmd.Parameters.Add("@V",  SqlDbType.VarChar, 24).Value = id;
            cmd.Parameters.Add("@To", SqlDbType.Date).Value        = newTo.ToDateTime(TimeOnly.MinValue);
            cmd.Parameters.Add("@By", SqlDbType.VarChar, 20).Value = approvedBy;
            cmd.ExecuteNonQuery();
        }
        using (var cmd = new SqlCommand("""
            UPDATE dbo.MD_BomVersion
            SET    Status='APPROVED', ApprovedBy=@By, ApprovedTS=SYSDATETIME(),
                   ModifiedBy=@By, ModifiedTS=SYSDATETIME()
            WHERE  VersionID=@V AND Status='PENDING'
            """, conn, tx))
        {
            cmd.Parameters.Add("@V",  SqlDbType.VarChar, 24).Value = versionId;
            cmd.Parameters.Add("@By", SqlDbType.VarChar, 20).Value = approvedBy;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
        return plan;
    }

    /// <summary>
    /// <paramref name="compItemNo"/> 를 <paramref name="parentItemNo"/> 아래에 넣으면 순환이 되는지 —
    /// 자기 자신이거나, 구성품의 하위 BOM(반려 버전·비활성 라인 제외, 깊이 20까지)에 부모가 있으면 true.
    /// </summary>
    public bool BomWouldCycle(string parentItemNo, string compItemNo)
    {
        if (string.Equals(parentItemNo.Trim(), compItemNo.Trim(), StringComparison.OrdinalIgnoreCase)) return true;
        using var conn = _factory.OpenConnection();
        using var cmd  = new SqlCommand("""
            WITH r AS (
                SELECT b.CompItemNo AS Item, 1 AS Depth
                FROM   dbo.MD_Bom b JOIN dbo.MD_BomVersion v ON v.VersionID = b.VersionID
                WHERE  b.ParentItemNo = @Comp AND ISNULL(b.ActiveFlag,1) = 1 AND ISNULL(v.Status,'DRAFT') <> 'REJECTED'
                UNION ALL
                SELECT b.CompItemNo, r.Depth + 1
                FROM   r
                JOIN   dbo.MD_Bom b        ON b.ParentItemNo = r.Item
                JOIN   dbo.MD_BomVersion v ON v.VersionID = b.VersionID
                WHERE  r.Depth < 20 AND ISNULL(b.ActiveFlag,1) = 1 AND ISNULL(v.Status,'DRAFT') <> 'REJECTED'
            )
            SELECT CASE WHEN EXISTS (SELECT 1 FROM r WHERE r.Item = @Par) THEN 1 ELSE 0 END
            OPTION (MAXRECURSION 25);
            """, conn);
        cmd.Parameters.Add("@Par",  SqlDbType.VarChar, 20).Value = parentItemNo.Trim();
        cmd.Parameters.Add("@Comp", SqlDbType.VarChar, 20).Value = compItemNo.Trim();
        return Convert.ToInt32(cmd.ExecuteScalar()) == 1;
    }

    /// <summary>
    /// 종료일(EffTo)이 오늘(DB 날짜)보다 지난 APPROVED 버전을 EXPIRED 로 바꾸고 바뀐 VersionID 를 돌려준다.
    /// MD-004 목록을 읽을 때마다 부른다 — 상태 값은 공통코드 BOM_STATUS(dist/migrate_bom_status_code.sql).
    /// </summary>
    public List<string> ExpireBomVersions(string modifiedBy)
    {
        using var conn = _factory.OpenConnection();
        using var cmd  = new SqlCommand("""
            UPDATE dbo.MD_BomVersion
            SET    Status = 'EXPIRED', ModifiedBy = @By, ModifiedTS = SYSDATETIME()
            OUTPUT inserted.VersionID
            WHERE  Status = 'APPROVED' AND EffTo < CAST(SYSDATETIME() AS date);
            """, conn);
        cmd.Parameters.Add("@By", SqlDbType.VarChar, 20).Value = modifiedBy;
        using var r = cmd.ExecuteReader();
        var ids = new List<string>();
        while (r.Read()) ids.Add((string)r["VersionID"]);
        return ids;
    }

    /// <summary>PENDING → REJECTED. 다른 사용자가 이미 상태를 바꿨으면 false(변경 없음).</summary>
    public bool RejectBomVersion(string versionId, string rejectedBy)
        => ExecCount("""
            UPDATE dbo.MD_BomVersion
            SET    Status='REJECTED',
                   ModifiedBy=@By, ModifiedTS=SYSDATETIME()
            WHERE  VersionID=@V AND Status='PENDING'
            """,
            ("@V", "MD_BomVersion.VersionID", versionId), ("@By", "MD_BomVersion.ModifiedBy", rejectedBy)) > 0;

    /// <summary>REJECTED → DRAFT. 다른 사용자가 이미 상태를 바꿨으면 false(변경 없음).</summary>
    public bool ReviveBomVersion(string versionId, string modifiedBy)
        => ExecCount("""
            UPDATE dbo.MD_BomVersion
            SET    Status='DRAFT', ApprovedBy=NULL, ApprovedTS=NULL,
                   ModifiedBy=@By, ModifiedTS=SYSDATETIME()
            WHERE  VersionID=@V AND Status='REJECTED'
            """,
            ("@V", "MD_BomVersion.VersionID", versionId), ("@By", "MD_BomVersion.ModifiedBy", modifiedBy)) > 0;

    // ── MD-03 BomLine ────────────────────────────────────────────────────
    const string BomLineSelect = """
            SELECT b.BOMID, b.ParentItemNo,
                   ISNULL(p.ItemName,'') AS ParentItemName,
                   b.CompItemNo,
                   ISNULL(c.ItemName,'') AS CompItemName,
                   b.BOMLevel, b.QtyPer, b.UOM, b.ScrapPct,
                   b.VersionID, b.Position, b.Note,
                   ISNULL(b.ActiveFlag,1) AS ActiveFlag,
                   b.CreatedBy, b.CreatedTS, b.ModifiedBy, b.ModifiedTS
            FROM   dbo.MD_Bom b
            LEFT JOIN dbo.MD_Item p ON p.ItemNo = b.ParentItemNo
            LEFT JOIN dbo.MD_Item c ON c.ItemNo = b.CompItemNo

            """;

    public List<BomRow> ListBomLines(string versionId)
        => Query(BomLineSelect + """
            WHERE  b.VersionID = @V
            ORDER  BY ISNULL(b.Position,9999), b.BOMLevel, b.CompItemNo
            """, MapBomRow, ("@V", "MD_Bom.VersionID", (object?)versionId));

    // 모든 버전의 BOM 라인(엑셀 내려받기·올리기 검사용, 10-20)
    public List<BomRow> ListAllBomLines()
        => Query(BomLineSelect + """
            ORDER  BY b.VersionID, ISNULL(b.Position,9999), b.CompItemNo
            """, MapBomRow);

    /// <summary>
    /// MD-004 엑셀 올리기 한 버전을 한 트랜잭션으로 등록한다(10-20, 규칙 <see cref="BomImport"/>) — 새 버전이면 DRAFT 로 만들고 라인을 넣는다.
    /// 있는 버전이면 DRAFT 일 때만 그 버전에 없는 구성품 라인을 더한다. 검사 뒤 다른 사용자가 같은 버전을 만들었거나
    /// 상태를 바꿨으면 아무것도 쓰지 않고 null. 성공하면 넣은 라인 수.
    /// </summary>
    public int? ImportBomVersion(BomImport.Version v, string actor)
    {
        using var conn = _factory.OpenConnection();
        using var tx   = conn.BeginTransaction();
        string? status;
        using (var cmd = new SqlCommand("SELECT Status FROM dbo.MD_BomVersion WITH (UPDLOCK, HOLDLOCK) WHERE VersionID=@V", conn, tx))
        {
            ColumnParams.AddFilter(cmd, "@V", "MD_BomVersion.VersionID", v.VersionId);
            status = cmd.ExecuteScalar() as string;
        }
        if (v.IsNew ? status is not null : status != "DRAFT") { tx.Rollback(); return null; }
        if (v.IsNew)
        {
            using var cmd = new SqlCommand("""
                INSERT INTO dbo.MD_BomVersion
                       (VersionID,RootItemNo,VersionNo,EffFrom,EffTo,ChangeType,ChangeReason,Status,CreatedBy,CreatedTS)
                VALUES (@V,@Root,@VNo,@EF,@ET,@CT,@CR,'DRAFT',@By,SYSDATETIME())
                """, conn, tx);
            ColumnParams.Add(cmd, "@V", "MD_BomVersion.VersionID", v.VersionId);
            ColumnParams.Add(cmd, "@Root", "MD_BomVersion.RootItemNo", v.RootItemNo);
            ColumnParams.Add(cmd, "@VNo", "MD_BomVersion.VersionNo", v.VersionNo);
            ColumnParams.Add(cmd, "@EF", "MD_BomVersion.EffFrom", v.EffFrom.HasValue ? v.EffFrom.Value.ToDateTime(TimeOnly.MinValue) : DBNull.Value);
            ColumnParams.Add(cmd, "@ET", "MD_BomVersion.EffTo", v.EffTo.HasValue ? v.EffTo.Value.ToDateTime(TimeOnly.MinValue) : DBNull.Value);
            ColumnParams.Add(cmd, "@CT", "MD_BomVersion.ChangeType", v.ChangeType);
            ColumnParams.Add(cmd, "@CR", "MD_BomVersion.ChangeReason", v.ChangeReason);
            ColumnParams.Add(cmd, "@By", "MD_BomVersion.CreatedBy", actor);
            cmd.ExecuteNonQuery();
        }
        int added = 0;
        foreach (var l in v.Lines)
        {
            using var cmd = new SqlCommand($"""
                IF NOT EXISTS (SELECT 1 FROM dbo.MD_Bom WHERE VersionID=@V AND CompItemNo=@Comp)
                    INSERT INTO dbo.MD_Bom
                           (BOMID,ParentItemNo,CompItemNo,BOMLevel,QtyPer,UOM,ScrapPct,VersionID,Position,Note,ActiveFlag,CreatedBy,CreatedTS)
                    VALUES (@ID,@Par,@Comp,1,@Qty,{CompUomSql},@Scrap,@V,@Pos,@Note,1,@By,SYSDATETIME())
                """, conn, tx);
            ColumnParams.Add(cmd, "@ID", "MD_Bom.BOMID", "B" + Guid.NewGuid().ToString("N")[..23]);
            ColumnParams.Add(cmd, "@Par", "MD_Bom.ParentItemNo", v.RootItemNo);
            ColumnParams.Add(cmd, "@Comp", "MD_Bom.CompItemNo", l.CompItemNo);
            ColumnParams.Add(cmd, "@Qty", "MD_Bom.QtyPer", l.QtyPer);
            ColumnParams.Add(cmd, "@Scrap", "MD_Bom.ScrapPct", l.ScrapPct);
            ColumnParams.Add(cmd, "@V", "MD_Bom.VersionID", v.VersionId);
            ColumnParams.Add(cmd, "@Pos", "MD_Bom.Position", l.Position);
            ColumnParams.Add(cmd, "@Note", "MD_Bom.Note", l.Note);
            ColumnParams.Add(cmd, "@By", "MD_Bom.CreatedBy", actor);
            added += cmd.ExecuteNonQuery() > 0 ? 1 : 0;
        }
        tx.Commit();
        return added;
    }

    // 역전개 — 이 품번을 구성요소로 쓰는 활성 BOM 라인(모든 버전). 어느 버전을 쓸지는 호출자가 대표 버전으로 고른다
    public List<BomRow> ListBomWhereUsed(string compItemNo)
        => Query(BomLineSelect + """
            WHERE  b.CompItemNo = @C AND ISNULL(b.ActiveFlag,1) = 1
            ORDER  BY b.ParentItemNo, b.VersionID
            """, MapBomRow, ("@C", "MD_Bom.CompItemNo", (object?)compItemNo));

    static BomRow MapBomRow(SqlDataReader r) => new BomRow(
                r.GetString("BOMID"),
                r["ParentItemNo"]   as string, r.GetString("ParentItemName"),
                r["CompItemNo"]     as string, r.GetString("CompItemName"),
                r["BOMLevel"]       is int lv  ? lv  : null,
                r["QtyPer"]         is decimal q ? q  : null,
                r["UOM"]            as string,
                r["ScrapPct"]       is decimal sc ? sc : null,
                r["VersionID"]      as string,
                r["Position"]       is int pos ? pos : null,
                r["Note"]           as string,
                (bool)r["ActiveFlag"],
                r["CreatedBy"]      as string,
                r["CreatedTS"]      is DateTime ct ? ct : null,
                r["ModifiedBy"]     as string,
                r["ModifiedTS"]     is DateTime mt ? mt : null);

    // BOM 라인 추가·수정·삭제·재활성화는 버전이 DRAFT 일 때만 — 승인 요청(PENDING)·승인(APPROVED) 뒤에는 바뀌지 않는다(10-10).
    // 버전 행을 UPDLOCK 으로 잡고 같은 문장에서 상태를 보므로 승인과 엇갈려도 승인된 BOM 이 바뀌지 않는다.
    // 버전이 DRAFT 가 아니거나(다른 사용자가 이미 승인 요청·승인) 라인이 없으면 false(변경 없음).
    // 라인 단위는 받지 않는다 — 구성품의 기본 단위(MD_Item.DefaultUOM)를 그대로 저장한다(10-23, 품목 단위를 바꾸면 UpdateItem 이 같이 바꿈)
    public bool InsertBomLine(string bomId, string? parentItemNo, string? compItemNo,
        int bomLevel, decimal qtyPer, decimal? scrapPct,
        string versionId, int position, string? note, string createdBy)
        => ExecCount($"""
            INSERT INTO dbo.MD_Bom
                   (BOMID,ParentItemNo,CompItemNo,BOMLevel,QtyPer,UOM,
                    ScrapPct,VersionID,Position,Note,ActiveFlag,CreatedBy,CreatedTS)
            SELECT @ID,@Par,@Comp,@Lv,@Qty,{CompUomSql},
                   @Scrap,@VID,@Pos,@Note,1,@By,SYSDATETIME()
            WHERE  EXISTS (SELECT 1 FROM dbo.MD_BomVersion WITH (UPDLOCK, HOLDLOCK) WHERE VersionID=@VID AND Status='DRAFT')
            """,
            ("@ID", "MD_Bom.BOMID", bomId),     ("@Par", "MD_Bom.ParentItemNo", parentItemNo), ("@Comp", "MD_Bom.CompItemNo", compItemNo),
            ("@Lv", "MD_Bom.BOMLevel", bomLevel),  ("@Qty", "MD_Bom.QtyPer", qtyPer),
            ("@Scrap", "MD_Bom.ScrapPct", scrapPct),  ("@VID", "MD_Bom.VersionID", versionId),    ("@Pos", "MD_Bom.Position", position),
            ("@Note", "MD_Bom.Note", note),      ("@By", "MD_Bom.CreatedBy", createdBy)) > 0;

    public bool UpdateBomLine(string bomId, string? parentItemNo, string? compItemNo,
        int bomLevel, decimal qtyPer, decimal? scrapPct,
        int position, string? note, string modifiedBy)
        => ExecCount($"""
            UPDATE b
            SET    ParentItemNo=@Par, CompItemNo=@Comp, BOMLevel=@Lv,
                   QtyPer=@Qty, UOM={CompUomSql}, ScrapPct=@Scrap,
                   Position=@Pos, Note=@Note,
                   ModifiedBy=@By, ModifiedTS=SYSDATETIME()
            {BomLineDraftOnly}
            """,
            ("@ID", "MD_Bom.BOMID", bomId),    ("@Par", "MD_Bom.ParentItemNo", parentItemNo), ("@Comp", "MD_Bom.CompItemNo", compItemNo),
            ("@Lv", "MD_Bom.BOMLevel", bomLevel), ("@Qty", "MD_Bom.QtyPer", qtyPer),
            ("@Scrap", "MD_Bom.ScrapPct", scrapPct), ("@Pos", "MD_Bom.Position", position),     ("@Note", "MD_Bom.Note", note),
            ("@By", "MD_Bom.ModifiedBy", modifiedBy)) > 0;

    // 구성품 @Comp 의 기본 단위 — BOM 라인 단위로 저장한다
    const string CompUomSql = "(SELECT ci.DefaultUOM FROM dbo.MD_Item ci WHERE ci.ItemNo = @Comp)";

    /// <summary>단위 잠금 판정 — 품목에 재고(수량 0 아닌 재고 행)·생산 실적(그 품번 LOT 의 실적)·자동 차감(BACKFLUSH 출고)이 있다.</summary>
    // 안쪽 별칭 i·r·l·t 를 쓰므로 item 에 같은 별칭을 넘기지 말 것
    static string ItemStockOrResultSql(string item) => $"""
        (EXISTS (SELECT 1 FROM dbo.WH_Inventory i WHERE i.PartNo = {item} AND i.Qty <> 0)
         OR EXISTS (SELECT 1 FROM dbo.PR_ProductionResult r JOIN dbo.tbl_Lot l ON l.LotID = r.LotID WHERE l.ItemNo = {item})
         OR EXISTS (SELECT 1 FROM dbo.WH_InventoryTransaction t WHERE t.PartNo = {item} AND t.SourceType = 'BACKFLUSH'))
        """;

    // 품목의 재고·실적 여부 — MD-003 기본 단위 잠금(10-20)
    public bool ItemUomInUse(string? itemNo)
        => !string.IsNullOrWhiteSpace(itemNo)
           && Query($"SELECT CASE WHEN {ItemStockOrResultSql("@C")} THEN 1 ELSE 0 END", r => (int)r[0] == 1,
                    ("@C", "MD_Item.ItemNo", (object?)itemNo)).FirstOrDefault();

    const string BomLineDraftOnly = """
        FROM   dbo.MD_Bom b
        JOIN   dbo.MD_BomVersion v WITH (UPDLOCK, HOLDLOCK) ON v.VersionID = b.VersionID
        WHERE  b.BOMID = @ID AND v.Status = 'DRAFT'
        """;

    /// <summary>BOM 상하위 관계 계산용 활성 라인 전체(버전 → 구성품). <see cref="BomHierarchy.Build"/> 가 대표 버전만 골라 쓴다.</summary>
    public List<BomHierarchy.Edge> ListBomEdges()
        => Query("""
            SELECT VersionID, CompItemNo
            FROM   dbo.MD_Bom
            WHERE  ISNULL(ActiveFlag,1) = 1 AND VersionID IS NOT NULL AND CompItemNo IS NOT NULL
            """,
            r => new BomHierarchy.Edge((string)r["VersionID"], (string)r["CompItemNo"]));

    // 소프트 삭제 — 물리 삭제 대신 ActiveFlag=0 (재활성화 가능). DRAFT 버전만
    public bool DeleteBomLine(string bomId, string modifiedBy)
        => ExecCount($"UPDATE b SET ActiveFlag=0, ModifiedBy=@By, ModifiedTS=SYSDATETIME() {BomLineDraftOnly}",
            ("@ID", "MD_Bom.BOMID", bomId), ("@By", "MD_Bom.ModifiedBy", modifiedBy)) > 0;

    // 소프트 삭제된 라인을 다시 활성화. DRAFT 버전만
    public bool ReactivateBomLine(string bomId, string modifiedBy)
        => ExecCount($"UPDATE b SET ActiveFlag=1, ModifiedBy=@By, ModifiedTS=SYSDATETIME() {BomLineDraftOnly}",
            ("@ID", "MD_Bom.BOMID", bomId), ("@By", "MD_Bom.ModifiedBy", modifiedBy)) > 0;

    // ── Private helpers ──────────────────────────────────────────────────
    // 저장 매개변수는 값이 들어가는 컬럼("테이블.컬럼")을 함께 적는다 — 형식·길이를 DB 컬럼에서 정하고 저장 전에 길이를 검사한다
    // (ColumnParams, 10-12 — AddWithValue 는 nvarchar 로 보내 너무 긴 값이 영어 잘림 오류로 끝났다)
    private void Exec(string sql, params (string Name, string Column, object? Val)[] p) => ExecCount(sql, p);

    private int ExecCount(string sql, params (string Name, string Column, object? Val)[] p)
    {
        using var conn = _factory.OpenConnection();
        using var cmd  = new SqlCommand(sql, conn);
        foreach (var (n, c, v) in p) ColumnParams.Add(cmd, n, c, v);
        return cmd.ExecuteNonQuery();
    }

    private object? ExecScalar(string sql, params (string Name, string Column, object? Val)[] p)
    {
        using var conn = _factory.OpenConnection();
        using var cmd  = new SqlCommand(sql, conn);
        foreach (var (n, c, v) in p) ColumnParams.Add(cmd, n, c, v);
        return cmd.ExecuteScalar();
    }

    private List<T> Query<T>(string sql, Func<SqlDataReader, T> map,
        params (string Name, string? Column, object? Val)[] p)
    {
        using var conn = _factory.OpenConnection();
        using var cmd  = new SqlCommand(sql, conn);
        foreach (var (n, c, v) in p) ColumnParams.AddFilter(cmd, n, c, v);
        using var rdr = cmd.ExecuteReader();
        var list = new List<T>();
        while (rdr.Read()) list.Add(map(rdr));
        return list;
    }

    // ── Row types ────────────────────────────────────────────────────────
    public record CodeGroupRow(
        string GroupCode, string? GroupName, string? GroupNameEn,
        string? Description, bool UseFlag,
        string? CreatedBy, DateTime? CreatedTS,
        string? ModifiedBy, DateTime? ModifiedTS);

    public record ItemRow(
        string ItemNo, string ItemName,
        string? ItemType, string? ItemCategory, bool InjFlag, string? CarType, string? DefaultUOM,
        string? RoutingType,
        decimal? MinStock, decimal? MaxStock, decimal? SafetyStock, decimal? UnitCost,
        string? PGN, string? ALC, string? DrawingNo,
        int? PalletQty, int? MaxPalletQty, bool ToteFlag,
        bool ActiveFlag,
        string? CreatedBy, DateTime? CreatedTS,
        string? ModifiedBy, DateTime? ModifiedTS, bool ScanRequired = false, bool SAPFlag = false, string? ProcureType = null,
        decimal? IssueAddPct = null, decimal? MrpAllowPct = null, decimal PoMinStock = 0, string? OperUOM = null);

    public record CodeItemRow(
        string CodeID, string? GroupCode, string? CodeValue,
        string? CodeName, string? CodeNameEn, string? ParentCodeID,
        int? SortOrder, string? Attribute1, bool UseFlag, string? Description,
        string? CreatedBy, DateTime? CreatedTS,
        string? ModifiedBy, DateTime? ModifiedTS,
        string? Attribute2 = null);   // DB 순서는 Attribute1 다음 — 위치 생성자 호출을 깨지 않으려고 맨 뒤에 둔다

    /// <summary>현재 UI 문화권(ko/en)에 맞는 CodeName을 반환합니다.</summary>
    public static string LocalName(CodeItemRow r) =>
        System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ko"
            ? (r.CodeName   ?? r.CodeValue ?? "")
            : (r.CodeNameEn ?? r.CodeName  ?? r.CodeValue ?? "");

    /// <summary>현재 UI 문화권(ko/en)에 맞는 이름을 반환합니다.</summary>
    public static string LocalName(string? ko, string? en) =>
        System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ko"
            ? (ko ?? en ?? "")
            : (en ?? ko ?? "");

    // ── MD-04 BOP ────────────────────────────────────────────────────────
    public List<BopItemRow> ListBopItems(string? search = null)
    {
        var where = string.IsNullOrWhiteSpace(search)
            ? "" : " WHERE i.ItemNo LIKE @S OR i.ItemName LIKE @S";
        var p = string.IsNullOrWhiteSpace(search)
            ? Array.Empty<(string, string?, object?)>()
            : new (string, string?, object?)[] { ("@S", "MD_Item.ItemName", (object?)("%" + search.Trim() + "%")) };
        return Query($"""
            SELECT i.ItemNo, ISNULL(i.ItemName,'') AS ItemName,
                   COUNT(b.BOPID) AS StepCount
            FROM   dbo.MD_Item i
            LEFT JOIN dbo.MD_Bop b ON b.ItemNo = i.ItemNo
            {where}
            GROUP  BY i.ItemNo, i.ItemName
            ORDER  BY i.ItemNo
            """,
            r => new BopItemRow(
                r.GetString("ItemNo"),
                r.GetString("ItemName"),
                (int)r["StepCount"]), p);
    }

    public List<BopRow> ListBopSteps(string itemNo, string? routingType = null)
    {
        var where2 = routingType is null ? "" : " AND b.RoutingType = @RT";
        var p2 = routingType is null
            ? new (string, string?, object?)[] { ("@N", "MD_Bop.ItemNo", (object?)itemNo) }
            : new (string, string?, object?)[] { ("@N", "MD_Bop.ItemNo", (object?)itemNo), ("@RT", "MD_Bop.RoutingType", (object?)routingType) };
        return Query($"""
            SELECT b.BOPID, b.ItemNo, b.RoutingType, b.StepSeq, b.StationCode,
                   s.StationName, s.StationNameEn,
                   b.StdCycleTime, b.StdSetupTime,
                   ISNULL(b.QcRequiredFlag,0) AS QcRequiredFlag,
                   b.StepDescription,
                   ISNULL(b.ActiveFlag,1) AS ActiveFlag,
                   b.CreatedBy, b.CreatedTS, b.ModifiedBy, b.ModifiedTS, b.InspStdID
            FROM   dbo.MD_Bop b
            LEFT JOIN dbo.MD_Station s ON s.StationCode = b.StationCode
            WHERE  b.ItemNo = @N{where2}
            ORDER  BY b.RoutingType, b.StepSeq
            """,
            r => new BopRow(
                r.GetString("BOPID"),
                r["ItemNo"]         as string,
                r["RoutingType"]    as string,
                r["StepSeq"]        is int sq   ? sq   : null,
                r["StationCode"]    as string,
                r["StationName"]    as string,
                r["StationNameEn"]  as string,
                r["StdCycleTime"]   is decimal ct ? ct : null,
                r["StdSetupTime"]   is decimal st ? st : null,
                (bool)r["QcRequiredFlag"],
                r["StepDescription"] as string,
                (bool)r["ActiveFlag"],
                r["CreatedBy"]      as string,
                r["CreatedTS"]      is DateTime cts ? cts : null,
                r["ModifiedBy"]     as string,
                r["ModifiedTS"]     is DateTime mts ? mts : null,
                r["InspStdID"]      as string), p2);
    }

    /// <summary>같은 품목의 다른 단계가 이미 이 STEP 번호를 쓴다(11-05 — 한 품목 안에서 STEP 은 하나뿐).</summary>
    public sealed class BopStepDuplicateException(int stepSeq)
        : InvalidOperationException($"STEP {stepSeq} is already used by another step of this item.")
    {
        public int StepSeq { get; } = stepSeq;
    }

    // 같은 품목·같은 STEP 의 다른 행이 있으면 52090 — 품목 행 범위를 잡고 확인해 동시 저장도 하나만 통과
    const string BopSeqGuardSql = """
            IF EXISTS (SELECT 1 FROM dbo.MD_Bop WITH (UPDLOCK, HOLDLOCK)
                       WHERE ItemNo = @No AND StepSeq = @Seq AND BOPID <> @ID)
                THROW 52090, 'BOP step number is already used for this item.', 1;
            """;

    /// <summary>한 품목 안에서 STEP 번호가 겹친 단계 묶음(품목·STEP·행 수) — MD-005 경고용.</summary>
    public List<(string ItemNo, int StepSeq, int Count)> ListBopDuplicateSteps()
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand("""
            SELECT ItemNo, StepSeq, COUNT(*) AS Cnt
            FROM   dbo.MD_Bop
            WHERE  ItemNo IS NOT NULL AND StepSeq IS NOT NULL
            GROUP  BY ItemNo, StepSeq
            HAVING COUNT(*) > 1
            ORDER  BY ItemNo, StepSeq;
            """, conn);
        using var r = cmd.ExecuteReader();
        var list = new List<(string, int, int)>();
        while (r.Read()) list.Add((r.GetString(0), r.GetInt32(1), r.GetInt32(2)));
        return list;
    }

    public void InsertBopStep(string bopId, string itemNo, string? routingType,
        int stepSeq, string? stationCode,
        decimal? stdCycleTime, decimal? stdSetupTime, bool qcRequired,
        string? stepDesc, bool activeFlag, string createdBy, string? inspStdId = null)
    {
        try { InsertBopStepCore(bopId, itemNo, routingType, stepSeq, stationCode, stdCycleTime, stdSetupTime, qcRequired, stepDesc, activeFlag, createdBy, inspStdId); }
        catch (SqlException ex) when (ex.Number == 52090) { throw new BopStepDuplicateException(stepSeq); }
    }

    void InsertBopStepCore(string bopId, string itemNo, string? routingType,
        int stepSeq, string? stationCode,
        decimal? stdCycleTime, decimal? stdSetupTime, bool qcRequired,
        string? stepDesc, bool activeFlag, string createdBy, string? inspStdId)
        => Exec($"""
            SET XACT_ABORT ON;
            BEGIN TRAN;
            {BopSeqGuardSql}
            INSERT INTO dbo.MD_Bop
                   (BOPID,ItemNo,RoutingType,StepSeq,StationCode,
                    StdCycleTime,StdSetupTime,QcRequiredFlag,StepDescription,InspStdID,
                    ActiveFlag,CreatedBy,CreatedTS)
            VALUES (@ID,@No,@RT,@Seq,@SC,
                    @CT,@ST,@QC,@Desc,@Insp,
                    @Active,@By,SYSDATETIME());
            COMMIT;
            """,
            ("@ID", "MD_Bop.BOPID", bopId),       ("@No", "MD_Bop.ItemNo", itemNo),      ("@RT", "MD_Bop.RoutingType", routingType),
            ("@Seq", "MD_Bop.StepSeq", stepSeq),     ("@SC", "MD_Bop.StationCode", stationCode),
            ("@CT", "MD_Bop.StdCycleTime", stdCycleTime),("@ST", "MD_Bop.StdSetupTime", stdSetupTime),("@QC", "MD_Bop.QcRequiredFlag", qcRequired),
            ("@Desc", "MD_Bop.StepDescription", stepDesc),    ("@Active", "MD_Bop.ActiveFlag", activeFlag), ("@By", "MD_Bop.CreatedBy", createdBy),
            ("@Insp", "MD_Bop.InspStdID", NormalizeBopInspStd(qcRequired, inspStdId)));

    public void UpdateBopStep(string bopId, string? routingType,
        int stepSeq, string? stationCode,
        decimal? stdCycleTime, decimal? stdSetupTime, bool qcRequired,
        string? stepDesc, bool activeFlag, string modifiedBy, string? inspStdId = null)
    {
        try { UpdateBopStepCore(bopId, routingType, stepSeq, stationCode, stdCycleTime, stdSetupTime, qcRequired, stepDesc, activeFlag, modifiedBy, inspStdId); }
        catch (SqlException ex) when (ex.Number == 52090) { throw new BopStepDuplicateException(stepSeq); }
    }

    void UpdateBopStepCore(string bopId, string? routingType,
        int stepSeq, string? stationCode,
        decimal? stdCycleTime, decimal? stdSetupTime, bool qcRequired,
        string? stepDesc, bool activeFlag, string modifiedBy, string? inspStdId)
        => Exec($"""
            SET XACT_ABORT ON;
            BEGIN TRAN;
            DECLARE @No varchar(20) = (SELECT ItemNo FROM dbo.MD_Bop WITH (UPDLOCK) WHERE BOPID = @ID);
            {BopSeqGuardSql}
            UPDATE dbo.MD_Bop
            SET    RoutingType=@RT, StepSeq=@Seq, StationCode=@SC,
                   StdCycleTime=@CT, StdSetupTime=@ST,
                   QcRequiredFlag=@QC, StepDescription=@Desc, InspStdID=@Insp,
                   ActiveFlag=@Active, ModifiedBy=@By, ModifiedTS=SYSDATETIME()
            WHERE  BOPID=@ID;
            COMMIT;
            """,
            ("@ID", "MD_Bop.BOPID", bopId),       ("@RT", "MD_Bop.RoutingType", routingType), ("@Seq", "MD_Bop.StepSeq", stepSeq),
            ("@SC", "MD_Bop.StationCode", stationCode), ("@CT", "MD_Bop.StdCycleTime", stdCycleTime),
            ("@ST", "MD_Bop.StdSetupTime", stdSetupTime),("@QC", "MD_Bop.QcRequiredFlag", qcRequired),  ("@Desc", "MD_Bop.StepDescription", stepDesc),
            ("@Active", "MD_Bop.ActiveFlag", activeFlag),  ("@By", "MD_Bop.ModifiedBy", modifiedBy),
            ("@Insp", "MD_Bop.InspStdID", NormalizeBopInspStd(qcRequired, inspStdId)));

    // QC 필수가 아니면 검사 기준 연결은 두지 않는다(앞뒤 공백 제거, 빈 값은 NULL).
    internal static string? NormalizeBopInspStd(bool qcRequired, string? inspStdId)
        => qcRequired && !string.IsNullOrWhiteSpace(inspStdId) ? inspStdId.Trim() : null;

    public void DeleteBopStep(string bopId)
        => Exec("DELETE dbo.MD_Bop WHERE BOPID=@I", ("@I", "MD_Bop.BOPID", bopId));

    // 소스 품번의 모든 단계를 대상 품번으로 복사 (BOPID/ItemNo 만 새로, 나머지는 동일)
    // overwrite=true 이면 대상 기존 단계 삭제 후 복사. 복사한 단계 수 반환.
    public int CopyBopSteps(string sourceItemNo, string targetItemNo, bool overwrite, string createdBy)
    {
        using var conn = _factory.OpenConnection();
        using var tx = conn.BeginTransaction();
        try
        {
            if (overwrite)
            {
                using var del = new SqlCommand("DELETE dbo.MD_Bop WHERE ItemNo=@T;", conn, tx);
                del.Parameters.Add("@T", SqlDbType.VarChar, 20).Value = targetItemNo;
                del.ExecuteNonQuery();
            }
            using var ins = new SqlCommand("""
                INSERT INTO dbo.MD_Bop
                    (BOPID, ItemNo, RoutingType, StepSeq, StationCode,
                     StdCycleTime, StdSetupTime, QcRequiredFlag, StepDescription, InspStdID,
                     ActiveFlag, CreatedBy, CreatedTS)
                SELECT 'P' + LEFT(REPLACE(CONVERT(varchar(36), NEWID()), '-', ''), 23),
                       @T, RoutingType, StepSeq, StationCode,
                       StdCycleTime, StdSetupTime, QcRequiredFlag, StepDescription, InspStdID,
                       ISNULL(ActiveFlag,1), @By, SYSDATETIME()
                FROM   dbo.MD_Bop
                WHERE  ItemNo=@S;
                """, conn, tx);
            ins.Parameters.Add("@T",  SqlDbType.VarChar, 20).Value = targetItemNo;
            ins.Parameters.Add("@S",  SqlDbType.VarChar, 20).Value = sourceItemNo;
            ins.Parameters.Add("@By", SqlDbType.VarChar, 20).Value = createdBy;
            int n = ins.ExecuteNonQuery();
            tx.Commit();
            return n;
        }
        catch { tx.Rollback(); throw; }
    }

    public record BopItemRow(string ItemNo, string ItemName, int StepCount);

    public record BopKpiRow(int TotalOps, int ActiveOps, decimal? AvgCycle, int ProductsRouted);

    // 상단 KPI 집계 (전체 MD_Bop 기준, 검색과 무관)
    public BopKpiRow BopKpi() => Query("""
        SELECT COUNT(*)                                                    AS TotalOps,
               SUM(CASE WHEN ISNULL(ActiveFlag,1)=1 THEN 1 ELSE 0 END)     AS ActiveOps,
               AVG(CAST(StdCycleTime AS decimal(18,4)))                    AS AvgCycle,
               COUNT(DISTINCT ItemNo)                                      AS ProductsRouted
        FROM   dbo.MD_Bop
        """, r => new BopKpiRow(
            r["TotalOps"]       is int t ? t : 0,
            r["ActiveOps"]      is int a ? a : 0,
            r["AvgCycle"]       is decimal av ? av : (decimal?)null,
            r["ProductsRouted"] is int p ? p : 0))
        .FirstOrDefault() ?? new BopKpiRow(0, 0, null, 0);

    public record BopRow(
        string BOPID, string? ItemNo, string? RoutingType,
        int? StepSeq, string? StationCode,
        string? StationName, string? StationNameEn,
        decimal? StdCycleTime, decimal? StdSetupTime,
        bool QcRequiredFlag, string? StepDescription, bool ActiveFlag,
        string? CreatedBy, DateTime? CreatedTS,
        string? ModifiedBy, DateTime? ModifiedTS,
        string? InspStdID = null);

    // ── MD-031 라우팅 템플릿 (MD_RoutingStep) ─────────────────────────────
    public record RoutingStepRow(
        string RoutingType, int StepSeq, string ProcessCode,
        bool QcRequiredFlag, bool ActiveFlag,
        string? CreatedBy, DateTime? CreatedTS,
        string? ModifiedBy, DateTime? ModifiedTS);

    public List<RoutingStepRow> ListRoutingSteps(string? routingType = null)
    {
        var where = routingType is null ? "" : " WHERE RoutingType = @RT";
        var p = routingType is null
            ? Array.Empty<(string, string?, object?)>()
            : new (string, string?, object?)[] { ("@RT", "MD_RoutingStep.RoutingType", (object?)routingType) };
        return Query($"""
            SELECT RoutingType, StepSeq, ProcessCode,
                   ISNULL(QcRequiredFlag,0) AS QcRequiredFlag,
                   ISNULL(ActiveFlag,1)     AS ActiveFlag,
                   CreatedBy, CreatedTS, ModifiedBy, ModifiedTS
            FROM   dbo.MD_RoutingStep
            {where}
            ORDER  BY RoutingType, StepSeq
            """,
            r => new RoutingStepRow(
                r.GetString("RoutingType"),
                (int)r["StepSeq"],
                r.GetString("ProcessCode"),
                (bool)r["QcRequiredFlag"],
                (bool)r["ActiveFlag"],
                r["CreatedBy"]  as string,
                r["CreatedTS"]  is DateTime cts ? cts : null,
                r["ModifiedBy"] as string,
                r["ModifiedTS"] is DateTime mts ? mts : null), p);
    }

    /// <summary>라우팅 타입의 활성 공정 시퀀스(ProcessCode)를 StepSeq 순서로 반환.</summary>
    public List<string> ListRoutingProcesses(string routingType) =>
        Query("""
            SELECT ProcessCode
            FROM   dbo.MD_RoutingStep
            WHERE  RoutingType = @RT AND ISNULL(ActiveFlag,1) = 1
            ORDER  BY StepSeq
            """,
            r => r.GetString("ProcessCode"),
            ("@RT", "MD_RoutingStep.RoutingType", routingType));

    public void InsertRoutingStep(string routingType, int stepSeq, string processCode,
        bool qcRequired, bool activeFlag, string createdBy)
        => Exec("""
            INSERT INTO dbo.MD_RoutingStep
                   (RoutingType, StepSeq, ProcessCode, QcRequiredFlag, ActiveFlag, CreatedBy, CreatedTS)
            VALUES (@RT, @Seq, @PC, @QC, @Active, @By, SYSDATETIME())
            """,
            ("@RT", "MD_RoutingStep.RoutingType", routingType), ("@Seq", "MD_RoutingStep.StepSeq", stepSeq), ("@PC", "MD_RoutingStep.ProcessCode", processCode),
            ("@QC", "MD_RoutingStep.QcRequiredFlag", qcRequired), ("@Active", "MD_RoutingStep.ActiveFlag", activeFlag), ("@By", "MD_RoutingStep.CreatedBy", createdBy));

    public void UpdateRoutingStep(string routingType, int stepSeq, string processCode,
        bool qcRequired, bool activeFlag, string modifiedBy)
        => Exec("""
            UPDATE dbo.MD_RoutingStep
            SET    ProcessCode=@PC, QcRequiredFlag=@QC, ActiveFlag=@Active,
                   ModifiedBy=@By, ModifiedTS=SYSDATETIME()
            WHERE  RoutingType=@RT AND StepSeq=@Seq
            """,
            ("@RT", "MD_RoutingStep.RoutingType", routingType), ("@Seq", "MD_RoutingStep.StepSeq", stepSeq), ("@PC", "MD_RoutingStep.ProcessCode", processCode),
            ("@QC", "MD_RoutingStep.QcRequiredFlag", qcRequired), ("@Active", "MD_RoutingStep.ActiveFlag", activeFlag), ("@By", "MD_RoutingStep.ModifiedBy", modifiedBy));

    public void DeleteRoutingStep(string routingType, int stepSeq)
        => Exec("DELETE dbo.MD_RoutingStep WHERE RoutingType=@RT AND StepSeq=@Seq",
            ("@RT", "MD_RoutingStep.RoutingType", routingType), ("@Seq", "MD_RoutingStep.StepSeq", stepSeq));

    public record BomKpiRow(int BomProducts, int TotalComponents);

    // 상단 KPI 집계 (전체 BOM 기준) — 제품 수(고유 RootItemNo) · 총 구성품 라인 수
    public BomKpiRow BomKpi() => Query("""
        SELECT (SELECT COUNT(DISTINCT RootItemNo) FROM dbo.MD_BomVersion) AS BomProducts,
               (SELECT COUNT(*)                   FROM dbo.MD_Bom)        AS TotalComponents
        """, r => new BomKpiRow(
            r["BomProducts"]     is int p ? p : 0,
            r["TotalComponents"] is int c ? c : 0))
        .FirstOrDefault() ?? new BomKpiRow(0, 0);

    public record BomVersionRow(
        string VersionID, string? RootItemNo, string RootItemName,
        string? VersionNo, DateOnly? EffFrom, DateOnly? EffTo,
        string? ChangeType, string? ChangeReason,
        string? RequestedBy, string? ApprovedBy, DateTime? ApprovedTS,
        string Status,
        string? CreatedBy, DateTime? CreatedTS,
        string? ModifiedBy, DateTime? ModifiedTS,
        bool SAPFlag = false);

    public static BomVersionRules.VersionInfo ToVersionInfo(BomVersionRow v)
        => new(v.VersionID, v.RootItemNo, v.Status, v.EffFrom, v.EffTo, v.CreatedTS);

    public record BomRow(
        string BOMID,
        string? ParentItemNo, string ParentItemName,
        string? CompItemNo,   string CompItemName,
        int? BOMLevel, decimal? QtyPer, string? UOM, decimal? ScrapPct,
        string? VersionID, int? Position, string? Note, bool ActiveFlag,
        string? CreatedBy, DateTime? CreatedTS,
        string? ModifiedBy, DateTime? ModifiedTS);

    // ╔══════════════════════════════════════════════════════════════════╗
    // ║  MD_Customer (MD-05)                                             ║
    // ╚══════════════════════════════════════════════════════════════════╝

    public record CustomerRow(
        string CustomerID, string? CustomerCode,
        string? CustomerName, string? CustomerNameEn,
        string? CustomerType, string? BizRegNo, string? Country,
        string? ContactPerson, string? ContactPhone, string? ContactEmail,
        bool EDIFlag, string? CurrencyCode, string? Status,
        string? CreatedBy, DateTime? CreatedTS,
        string? ModifiedBy, DateTime? ModifiedTS,
        bool SAPFlag)
    {
        /// <summary>화면 표시용 「코드 - 이름」(11-30 — 고객사는 어디서나 이 형식으로 보인다). 코드 = CustomerCode, 없으면 CustomerID.</summary>
        public string Label => CustomerLabel(CustomerCode ?? CustomerID, LocalName(CustomerName, CustomerNameEn));
    }

    /// <summary>고객 「코드 - 이름」. 이름이 없거나 코드와 같으면 코드만.</summary>
    public static string CustomerLabel(string? code, string? name)
    {
        code = code?.Trim(); name = name?.Trim();
        if (string.IsNullOrEmpty(code)) return name ?? "";
        return string.IsNullOrEmpty(name) || string.Equals(code, name, StringComparison.OrdinalIgnoreCase) ? code : $"{code} - {name}";
    }

    /// <summary>고객 ID(또는 코드)로 목록에서 찾아 「코드 - 이름」. 없으면 ID 그대로.</summary>
    public static string CustomerLabel(IEnumerable<CustomerRow> customers, string? id)
    {
        if (string.IsNullOrEmpty(id)) return "";
        var c = customers.FirstOrDefault(x => string.Equals(x.CustomerID, id, StringComparison.OrdinalIgnoreCase)
                                            || string.Equals(x.CustomerCode, id, StringComparison.OrdinalIgnoreCase));
        return c?.Label ?? id;
    }

    public List<CustomerRow> ListCustomers(string? search = null)
    {
        using var conn = _factory.OpenConnection();
        var sql = """
            SELECT CustomerID, CustomerCode, CustomerName, CustomerNameEn,
                   CustomerType, BizRegNo, Country,
                   ContactPerson, ContactPhone, ContactEmail,
                   ISNULL(EDIFlag,0) AS EDIFlag, CurrencyCode, Status,
                   CreatedBy, CreatedTS, ModifiedBy, ModifiedTS, SAPFlag
            FROM dbo.MD_Customer
            WHERE @S IS NULL
               OR CustomerID   LIKE '%'+@S+'%'
               OR CustomerCode LIKE '%'+@S+'%'
               OR CustomerName LIKE '%'+@S+'%'
            ORDER BY CustomerName;
            """;
        using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.Add("@S", SqlDbType.NVarChar, 80).Value = (object?)search ?? DBNull.Value;
        using var r = cmd.ExecuteReader();
        var list = new List<CustomerRow>();
        while (r.Read())
            list.Add(new CustomerRow(
                (string)r["CustomerID"],
                r["CustomerCode"] as string,
                r["CustomerName"] as string,
                r["CustomerNameEn"] as string,
                r["CustomerType"] as string,
                r["BizRegNo"] as string,
                r["Country"] as string,
                r["ContactPerson"] as string,
                r["ContactPhone"] as string,
                r["ContactEmail"] as string,
                (bool)r["EDIFlag"],
                r["CurrencyCode"] as string,
                r["Status"] as string,
                r["CreatedBy"] as string,
                r["CreatedTS"] as DateTime?,
                r["ModifiedBy"] as string,
                r["ModifiedTS"] as DateTime?,
                (bool)r["SAPFlag"]));
        return list;
    }

    public bool CustomerExists(string id)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(
            "SELECT 1 FROM dbo.MD_Customer WHERE CustomerID=@I;", conn);
        cmd.Parameters.Add("@I", SqlDbType.VarChar, 20).Value = id;
        return cmd.ExecuteScalar() is not null;
    }

    public void InsertCustomer(
        string customerId, string? customerCode, string? customerName, string? customerNameEn,
        string? customerType, string? bizRegNo, string? country,
        string? contactPerson, string? contactPhone, string? contactEmail,
        bool ediFlag, string? currencyCode, string? status, string createdBy)
    {
        using var conn = _factory.OpenConnection();
        using var tx = conn.BeginTransaction(IsolationLevel.Serializable);
        EnsureCustomerCodeFree(conn, tx, customerCode, null);
        using var cmd = new SqlCommand("""
            INSERT INTO dbo.MD_Customer
              (CustomerID,CustomerCode,CustomerName,CustomerNameEn,
               CustomerType,BizRegNo,Country,
               ContactPerson,ContactPhone,ContactEmail,
               EDIFlag,CurrencyCode,Status,CreatedBy,CreatedTS)
            VALUES
              (@ID,@Code,@Name,@NameEn,
               @Type,@Biz,@Cty,
               @CP,@Ph,@Em,
               @EDI,@Cur,@St,@By,SYSDATETIME());
            """, conn, tx);
        cmd.Parameters.Add("@ID",   SqlDbType.VarChar,  20).Value = customerId;
        cmd.Parameters.Add("@Code", SqlDbType.VarChar,  20).Value = (object?)customerCode   ?? DBNull.Value;
        cmd.Parameters.Add("@Name", SqlDbType.NVarChar, 80).Value = (object?)customerName   ?? DBNull.Value;
        cmd.Parameters.Add("@NameEn",SqlDbType.NVarChar,80).Value = (object?)customerNameEn ?? DBNull.Value;
        cmd.Parameters.Add("@Type", SqlDbType.VarChar,  12).Value = (object?)customerType   ?? DBNull.Value;
        cmd.Parameters.Add("@Biz",  SqlDbType.VarChar,  20).Value = (object?)bizRegNo       ?? DBNull.Value;
        cmd.Parameters.Add("@Cty",  SqlDbType.Char,      3).Value = (object?)country        ?? DBNull.Value;
        cmd.Parameters.Add("@CP",   SqlDbType.NVarChar, 40).Value = (object?)contactPerson  ?? DBNull.Value;
        cmd.Parameters.Add("@Ph",   SqlDbType.VarChar,  20).Value = (object?)contactPhone   ?? DBNull.Value;
        cmd.Parameters.Add("@Em",   SqlDbType.VarChar,  60).Value = (object?)contactEmail   ?? DBNull.Value;
        cmd.Parameters.Add("@EDI",  SqlDbType.Bit).Value          = ediFlag;
        cmd.Parameters.Add("@Cur",  SqlDbType.Char,      3).Value = (object?)currencyCode   ?? DBNull.Value;
        cmd.Parameters.Add("@St",   SqlDbType.VarChar,   8).Value = (object?)status         ?? DBNull.Value;
        cmd.Parameters.Add("@By",   SqlDbType.VarChar,  20).Value = createdBy;
        cmd.ExecuteNonQuery();
        tx.Commit();
    }

    // 고객 코드는 공백·대소문자를 무시하고 하나뿐이어야 한다(CustomerCode 컬럼 콜레이션이 대소문자 무시). 비어 있으면 검사하지 않는다.
    static void EnsureCustomerCodeFree(SqlConnection conn, SqlTransaction tx, string? code, string? excludeId)
    {
        code = code?.Trim();
        if (string.IsNullOrEmpty(code)) return;
        using var chk = new SqlCommand(
            "SELECT TOP 1 1 FROM dbo.MD_Customer WITH (UPDLOCK, HOLDLOCK) WHERE LTRIM(RTRIM(CustomerCode)) = @Code AND (@Ex IS NULL OR CustomerID <> @Ex)", conn, tx);
        chk.Parameters.Add("@Code", SqlDbType.VarChar, 20).Value = code.Length > 20 ? code[..20] : code;
        chk.Parameters.Add("@Ex", SqlDbType.VarChar, 20).Value = (object?)excludeId ?? DBNull.Value;
        if (chk.ExecuteScalar() is not null) throw new DuplicateCustomerCodeException(code);
    }

    public void UpdateCustomer(
        string customerId, string? customerCode, string? customerName, string? customerNameEn,
        string? customerType, string? bizRegNo, string? country,
        string? contactPerson, string? contactPhone, string? contactEmail,
        bool ediFlag, string? currencyCode, string? status, string modifiedBy)
    {
        using var conn = _factory.OpenConnection();
        using var tx = conn.BeginTransaction(IsolationLevel.Serializable);
        EnsureCustomerCodeFree(conn, tx, customerCode, customerId);
        using var cmd = new SqlCommand("""
            UPDATE dbo.MD_Customer SET
              CustomerCode=@Code, CustomerName=@Name, CustomerNameEn=@NameEn,
              CustomerType=@Type, BizRegNo=@Biz, Country=@Cty,
              ContactPerson=@CP, ContactPhone=@Ph, ContactEmail=@Em,
              EDIFlag=@EDI, CurrencyCode=@Cur, Status=@St,
              ModifiedBy=@By, ModifiedTS=SYSDATETIME()
            WHERE CustomerID=@ID;
            """, conn, tx);
        cmd.Parameters.Add("@ID",   SqlDbType.VarChar,  20).Value = customerId;
        cmd.Parameters.Add("@Code", SqlDbType.VarChar,  20).Value = (object?)customerCode   ?? DBNull.Value;
        cmd.Parameters.Add("@Name", SqlDbType.NVarChar, 80).Value = (object?)customerName   ?? DBNull.Value;
        cmd.Parameters.Add("@NameEn",SqlDbType.NVarChar,80).Value = (object?)customerNameEn ?? DBNull.Value;
        cmd.Parameters.Add("@Type", SqlDbType.VarChar,  12).Value = (object?)customerType   ?? DBNull.Value;
        cmd.Parameters.Add("@Biz",  SqlDbType.VarChar,  20).Value = (object?)bizRegNo       ?? DBNull.Value;
        cmd.Parameters.Add("@Cty",  SqlDbType.Char,      3).Value = (object?)country        ?? DBNull.Value;
        cmd.Parameters.Add("@CP",   SqlDbType.NVarChar, 40).Value = (object?)contactPerson  ?? DBNull.Value;
        cmd.Parameters.Add("@Ph",   SqlDbType.VarChar,  20).Value = (object?)contactPhone   ?? DBNull.Value;
        cmd.Parameters.Add("@Em",   SqlDbType.VarChar,  60).Value = (object?)contactEmail   ?? DBNull.Value;
        cmd.Parameters.Add("@EDI",  SqlDbType.Bit).Value          = ediFlag;
        cmd.Parameters.Add("@Cur",  SqlDbType.Char,      3).Value = (object?)currencyCode   ?? DBNull.Value;
        cmd.Parameters.Add("@St",   SqlDbType.VarChar,   8).Value = (object?)status         ?? DBNull.Value;
        cmd.Parameters.Add("@By",   SqlDbType.VarChar, 20).Value = modifiedBy;
        cmd.ExecuteNonQuery();
        tx.Commit();
    }

    // 사용처 = 수주·일별 구매계획·예측·출하지·라벨 양식·출하 지시·전용 팔레트·검사 기준(고객 코드)·PO/일별 계획 수집 소스(공통코드 Attribute1).
    // APS 실행의 고객 필터·업로드 배치 같은 이력은 보지 않는다
    const string CustomerUsageSql = """
        IF NOT EXISTS (SELECT 1 FROM dbo.MD_Customer WITH (UPDLOCK, HOLDLOCK) WHERE CustomerID = @K) RETURN;
        DECLARE @Code varchar(20) = (SELECT CustomerCode FROM dbo.MD_Customer WHERE CustomerID = @K);
        INSERT @r SELECT 'SO', SoNumber + ISNULL('-' + CAST(SoLineNo AS varchar(10)), '') FROM dbo.PP_CustomerOrder WHERE CustomerID = @K;
        INSERT @r SELECT DISTINCT 'DEMAND', ItemNo FROM dbo.PP_DemandPlan WHERE CustomerID = @K;
        INSERT @r SELECT DISTINCT 'FORECAST', ISNULL(ForecastBatch, CAST(ForecastID AS varchar(20))) FROM dbo.PP_Forecast WHERE CustomerID = @K;
        INSERT @r SELECT 'SHIPDEST', ShipDestID FROM dbo.MD_ShipmentDest WHERE CustomerID = @K;
        INSERT @r SELECT 'LABEL', LabelTemplateID FROM dbo.MD_LabelTemplate WHERE CustomerID = @K;
        INSERT @r SELECT 'SHIPMENT', LotNo FROM dbo.FG_Shipment WHERE CustomerID = @K;
        INSERT @r SELECT 'SHIPORDER',OrderNo FROM dbo.FG_ShippingOrder WHERE CustomerID=@K;
        INSERT @r SELECT 'DELIVERY',DeliveryNo FROM dbo.FG_Delivery WHERE CustomerID=@K;
        INSERT @r SELECT 'PALLET', PalletNo FROM dbo.MD_Pallet WHERE CustomerID = @K;
        INSERT @r SELECT 'QCSTD', StdCode + ISNULL(' ' + VerNo, '') FROM dbo.QC_InspectionStd WHERE @Code IS NOT NULL AND CustomerCode = @Code;
        INSERT @r SELECT 'WORKER', GroupCode + ':' + CodeValue FROM dbo.MD_CodeItem
            WHERE GroupCode IN ('SW_POSYNC_SOURCE', 'SW_DPSYNC_SOURCE') AND Attribute1 = @K;
        """;

    public List<UsageRef> CustomerUsages(string customerId) => UsagesOf(CustomerUsageSql, customerId);

    /// <summary>사용처가 없을 때만 지우고 빈 목록, 있으면 지우지 않고 그 목록(FK 가 없어 고아 방지 책임이 여기 있다).</summary>
    public List<UsageRef> DeleteCustomer(string customerId)
        => DeleteIfUnused(CustomerUsageSql, "DELETE dbo.MD_Customer WHERE CustomerID = @K;", customerId);

    // ╔══════════════════════════════════════════════════════════════════╗
    // ║  MD_ShipmentDest (MD-06)                                         ║
    // ╚══════════════════════════════════════════════════════════════════╝

    public record ShipmentDestRow(
        string ShipDestID, string? CustomerID, string? CustomerName,
        string? DestName, string? DestType, string? Address, string? Country,
        string? DeliveryDock, int? LeadTimeDays,
        string? DefaultCarrier, string? DeliveryWindow, string? Status,
        string? CreatedBy, DateTime? CreatedTS,
        string? ModifiedBy, DateTime? ModifiedTS);

    public List<ShipmentDestRow> ListShipmentDests(string? customerId = null, string? search = null)
    {
        using var conn = _factory.OpenConnection();
        var sql = """
            SELECT d.ShipDestID, d.CustomerID, c.CustomerName,
                   d.DestName, d.DestType, d.Address, d.Country,
                   d.DeliveryDock, d.LeadTimeDays,
                   d.DefaultCarrier, d.DeliveryWindow, d.Status,
                   d.CreatedBy, d.CreatedTS, d.ModifiedBy, d.ModifiedTS
            FROM dbo.MD_ShipmentDest d
            LEFT JOIN dbo.MD_Customer c ON c.CustomerID = d.CustomerID
            WHERE (@CID IS NULL OR d.CustomerID = @CID)
              AND (@S IS NULL
                   OR d.ShipDestID LIKE '%'+@S+'%'
                   OR d.DestName   LIKE '%'+@S+'%'
                   OR d.CustomerID LIKE '%'+@S+'%')
            ORDER BY c.CustomerName, d.DestName;
            """;
        using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.Add("@CID", SqlDbType.VarChar, 20).Value  = (object?)customerId ?? DBNull.Value;
        cmd.Parameters.Add("@S",   SqlDbType.NVarChar, 80).Value = (object?)search     ?? DBNull.Value;
        using var r = cmd.ExecuteReader();
        var list = new List<ShipmentDestRow>();
        while (r.Read())
            list.Add(new ShipmentDestRow(
                (string)r["ShipDestID"],
                r["CustomerID"] as string,
                r["CustomerName"] as string,
                r["DestName"] as string,
                r["DestType"] as string,
                r["Address"] as string,
                r["Country"] as string,
                r["DeliveryDock"] as string,
                r["LeadTimeDays"] is int lt ? lt : null,
                r["DefaultCarrier"] as string,
                r["DeliveryWindow"] as string,
                r["Status"] as string,
                r["CreatedBy"] as string,
                r["CreatedTS"] as DateTime?,
                r["ModifiedBy"] as string,
                r["ModifiedTS"] as DateTime?));
        return list;
    }

    public void InsertShipmentDest(
        string shipDestId, string? customerId, string? destName, string? destType,
        string? address, string? country, string? deliveryDock, int? leadTimeDays,
        string? defaultCarrier, string? deliveryWindow, string? status, string createdBy)
    {
        if (string.IsNullOrWhiteSpace(customerId)) throw new MdValueRuleException("CustomerRequired");
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand("""
            INSERT INTO dbo.MD_ShipmentDest
              (ShipDestID,CustomerID,DestName,DestType,Address,Country,
               DeliveryDock,LeadTimeDays,DefaultCarrier,DeliveryWindow,Status,
               CreatedBy,CreatedTS)
            VALUES
              (@ID,@CID,@DN,@DT,@Addr,@Cty,
               @Dock,@LT,@Car,@DW,@St,
               @By,SYSDATETIME());
            """, conn);
        cmd.Parameters.Add("@ID",  SqlDbType.VarChar,  20).Value  = shipDestId;
        cmd.Parameters.Add("@CID", SqlDbType.VarChar,  20).Value  = (object?)customerId     ?? DBNull.Value;
        cmd.Parameters.Add("@DN",  SqlDbType.NVarChar, 80).Value  = (object?)destName       ?? DBNull.Value;
        cmd.Parameters.Add("@DT",  SqlDbType.VarChar,  10).Value  = (object?)destType       ?? DBNull.Value;
        cmd.Parameters.Add("@Addr",SqlDbType.NVarChar,200).Value  = (object?)address        ?? DBNull.Value;
        cmd.Parameters.Add("@Cty", SqlDbType.Char,      3).Value  = (object?)country        ?? DBNull.Value;
        cmd.Parameters.Add("@Dock",SqlDbType.VarChar,  20).Value  = (object?)deliveryDock   ?? DBNull.Value;
        cmd.Parameters.Add("@LT",  SqlDbType.Int).Value           = (object?)leadTimeDays   ?? DBNull.Value;
        cmd.Parameters.Add("@Car", SqlDbType.NVarChar, 40).Value  = (object?)defaultCarrier ?? DBNull.Value;
        cmd.Parameters.Add("@DW",  SqlDbType.VarChar,  40).Value  = (object?)deliveryWindow ?? DBNull.Value;
        cmd.Parameters.Add("@St",  SqlDbType.VarChar,   8).Value  = (object?)status         ?? DBNull.Value;
        cmd.Parameters.Add("@By",  SqlDbType.VarChar,  20).Value  = createdBy;
        cmd.ExecuteNonQuery();
    }

    public void UpdateShipmentDest(
        string shipDestId, string? customerId, string? destName, string? destType,
        string? address, string? country, string? deliveryDock, int? leadTimeDays,
        string? defaultCarrier, string? deliveryWindow, string? status, string modifiedBy)
    {
        if (string.IsNullOrWhiteSpace(customerId)) throw new MdValueRuleException("CustomerRequired");
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand("""
            UPDATE dbo.MD_ShipmentDest SET
              CustomerID=@CID, DestName=@DN, DestType=@DT,
              Address=@Addr, Country=@Cty,
              DeliveryDock=@Dock, LeadTimeDays=@LT,
              DefaultCarrier=@Car, DeliveryWindow=@DW, Status=@St,
              ModifiedBy=@By, ModifiedTS=SYSDATETIME()
            WHERE ShipDestID=@ID;
            """, conn);
        cmd.Parameters.Add("@ID",  SqlDbType.VarChar,  20).Value  = shipDestId;
        cmd.Parameters.Add("@CID", SqlDbType.VarChar,  20).Value  = (object?)customerId     ?? DBNull.Value;
        cmd.Parameters.Add("@DN",  SqlDbType.NVarChar, 80).Value  = (object?)destName       ?? DBNull.Value;
        cmd.Parameters.Add("@DT",  SqlDbType.VarChar,  10).Value  = (object?)destType       ?? DBNull.Value;
        cmd.Parameters.Add("@Addr",SqlDbType.NVarChar,200).Value  = (object?)address        ?? DBNull.Value;
        cmd.Parameters.Add("@Cty", SqlDbType.Char,      3).Value  = (object?)country        ?? DBNull.Value;
        cmd.Parameters.Add("@Dock",SqlDbType.VarChar,  20).Value  = (object?)deliveryDock   ?? DBNull.Value;
        cmd.Parameters.Add("@LT",  SqlDbType.Int).Value           = (object?)leadTimeDays   ?? DBNull.Value;
        cmd.Parameters.Add("@Car", SqlDbType.NVarChar, 40).Value  = (object?)defaultCarrier ?? DBNull.Value;
        cmd.Parameters.Add("@DW",  SqlDbType.VarChar,  40).Value  = (object?)deliveryWindow ?? DBNull.Value;
        cmd.Parameters.Add("@St",  SqlDbType.VarChar,   8).Value  = (object?)status         ?? DBNull.Value;
        cmd.Parameters.Add("@By",  SqlDbType.VarChar, 20).Value  = modifiedBy;
        cmd.ExecuteNonQuery();
    }

    public void DeleteShipmentDest(string shipDestId)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(
            "DELETE FROM dbo.MD_ShipmentDest WHERE ShipDestID=@I;", conn);
        cmd.Parameters.Add("@I", SqlDbType.VarChar, 20).Value = shipDestId;
        cmd.ExecuteNonQuery();
    }

    // ╔══════════════════════════════════════════════════════════════════╗
    // ║  MD_Vendor (MD-07)                                               ║
    // ╚══════════════════════════════════════════════════════════════════╝

    public record VendorRow(
        string VendorID, string? VendorName, string? VendorType, string? VendorCategory,
        string? BizRegNo, string? ContactPerson, string? Phone, string? Email,
        string? ScmURL, bool EdiFlag, decimal? OtdTargetRate,
        string? PaymentTerms, bool ActiveFlag,
        string? CreatedBy, DateTime? CreatedTS,
        string? ModifiedBy, DateTime? ModifiedTS, bool SAPFlag = false);

    public List<VendorRow> ListVendors(string? search = null)
    {
        using var conn = _factory.OpenConnection();
        var sql = """
            SELECT VendorID, VendorName, VendorType, VendorCategory,
                   BizRegNo, ContactPerson, Phone, Email, ScmURL,
                   ISNULL(EdiFlag,0) AS EdiFlag, OtdTargetRate,
                   PaymentTerms, ISNULL(ActiveFlag,1) AS ActiveFlag, SAPFlag,
                   CreatedBy, CreatedTS, ModifiedBy, ModifiedTS
            FROM dbo.MD_Vendor
            WHERE @S IS NULL
               OR VendorID   LIKE '%'+@S+'%'
               OR VendorName LIKE '%'+@S+'%'
            ORDER BY VendorName;
            """;
        using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.Add("@S", SqlDbType.NVarChar, 80).Value = (object?)search ?? DBNull.Value;
        using var r = cmd.ExecuteReader();
        var list = new List<VendorRow>();
        while (r.Read())
        {
            var otd = r["OtdTargetRate"];
            list.Add(new VendorRow(
                (string)r["VendorID"],
                r["VendorName"] as string,
                r["VendorType"] as string,
                r["VendorCategory"] as string,
                r["BizRegNo"] as string,
                r["ContactPerson"] as string,
                r["Phone"] as string,
                r["Email"] as string,
                r["ScmURL"] as string,
                (bool)r["EdiFlag"],
                otd is DBNull ? null : (decimal?)Convert.ToDecimal(otd),
                r["PaymentTerms"] as string,
                (bool)r["ActiveFlag"],
                r["CreatedBy"] as string,
                r["CreatedTS"] as DateTime?,
                r["ModifiedBy"] as string,
                r["ModifiedTS"] as DateTime?,
                (bool)r["SAPFlag"]));
        }
        return list;
    }

    public bool VendorExists(string id)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(
            "SELECT 1 FROM dbo.MD_Vendor WHERE VendorID=@I;", conn);
        cmd.Parameters.Add("@I", SqlDbType.VarChar, 20).Value = id;
        return cmd.ExecuteScalar() is not null;
    }

    public void InsertVendor(
        string vendorId, string? vendorName, string? vendorType, string? vendorCategory,
        string? bizRegNo, string? contactPerson, string? phone, string? email,
        string? scmUrl, bool ediFlag, decimal? otdTargetRate,
        string? paymentTerms, bool activeFlag, string createdBy)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand("""
            INSERT INTO dbo.MD_Vendor
              (VendorID,VendorName,VendorType,VendorCategory,
               BizRegNo,ContactPerson,Phone,Email,ScmURL,
               EdiFlag,OtdTargetRate,PaymentTerms,ActiveFlag,
               CreatedBy,CreatedTS)
            VALUES
              (@ID,@Name,@Type,@Cat,
               @Biz,@CP,@Ph,@Em,@Url,
               @EDI,@Otd,@Pay,@Active,
               @By,SYSDATETIME());
            """, conn);
        cmd.Parameters.Add("@ID",   SqlDbType.VarChar,  20).Value = vendorId;
        cmd.Parameters.Add("@Name", SqlDbType.NVarChar, 80).Value = (object?)vendorName     ?? DBNull.Value;
        cmd.Parameters.Add("@Type", SqlDbType.VarChar,  10).Value = (object?)vendorType     ?? DBNull.Value;
        cmd.Parameters.Add("@Cat",  SqlDbType.NVarChar, 30).Value = (object?)vendorCategory ?? DBNull.Value;
        cmd.Parameters.Add("@Biz",  SqlDbType.VarChar,  20).Value = (object?)bizRegNo       ?? DBNull.Value;
        cmd.Parameters.Add("@CP",   SqlDbType.NVarChar, 40).Value = (object?)contactPerson  ?? DBNull.Value;
        cmd.Parameters.Add("@Ph",   SqlDbType.VarChar,  20).Value = (object?)phone          ?? DBNull.Value;
        cmd.Parameters.Add("@Em",   SqlDbType.VarChar,  60).Value = (object?)email          ?? DBNull.Value;
        cmd.Parameters.Add("@Url",  SqlDbType.VarChar, 255).Value = (object?)scmUrl         ?? DBNull.Value;
        cmd.Parameters.Add("@EDI",  SqlDbType.Bit).Value          = ediFlag;
        cmd.Parameters.Add("@Otd",  SqlDbType.Decimal).Value      = (object?)otdTargetRate  ?? DBNull.Value;
        cmd.Parameters["@Otd"].Precision = 5; cmd.Parameters["@Otd"].Scale = 2;
        cmd.Parameters.Add("@Pay",  SqlDbType.VarChar,  30).Value = (object?)paymentTerms   ?? DBNull.Value;
        cmd.Parameters.Add("@Active",SqlDbType.Bit).Value         = activeFlag;
        cmd.Parameters.Add("@By",   SqlDbType.VarChar,  20).Value = createdBy;
        cmd.ExecuteNonQuery();
    }

    public void UpdateVendor(
        string vendorId, string? vendorName, string? vendorType, string? vendorCategory,
        string? bizRegNo, string? contactPerson, string? phone, string? email,
        string? scmUrl, bool ediFlag, decimal? otdTargetRate,
        string? paymentTerms, bool activeFlag, string modifiedBy)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand("""
            UPDATE dbo.MD_Vendor SET
              VendorName=@Name, VendorType=@Type, VendorCategory=@Cat,
              BizRegNo=@Biz, ContactPerson=@CP, Phone=@Ph, Email=@Em, ScmURL=@Url,
              EdiFlag=@EDI, OtdTargetRate=@Otd, PaymentTerms=@Pay,
              ActiveFlag=@Active,
              ModifiedBy=@By, ModifiedTS=SYSDATETIME()
            WHERE VendorID=@ID;
            """, conn);
        cmd.Parameters.Add("@ID",   SqlDbType.VarChar,  20).Value = vendorId;
        cmd.Parameters.Add("@Name", SqlDbType.NVarChar, 80).Value = (object?)vendorName     ?? DBNull.Value;
        cmd.Parameters.Add("@Type", SqlDbType.VarChar,  10).Value = (object?)vendorType     ?? DBNull.Value;
        cmd.Parameters.Add("@Cat",  SqlDbType.NVarChar, 30).Value = (object?)vendorCategory ?? DBNull.Value;
        cmd.Parameters.Add("@Biz",  SqlDbType.VarChar,  20).Value = (object?)bizRegNo       ?? DBNull.Value;
        cmd.Parameters.Add("@CP",   SqlDbType.NVarChar, 40).Value = (object?)contactPerson  ?? DBNull.Value;
        cmd.Parameters.Add("@Ph",   SqlDbType.VarChar,  20).Value = (object?)phone          ?? DBNull.Value;
        cmd.Parameters.Add("@Em",   SqlDbType.VarChar,  60).Value = (object?)email          ?? DBNull.Value;
        cmd.Parameters.Add("@Url",  SqlDbType.VarChar, 255).Value = (object?)scmUrl         ?? DBNull.Value;
        cmd.Parameters.Add("@EDI",  SqlDbType.Bit).Value          = ediFlag;
        cmd.Parameters.Add("@Otd",  SqlDbType.Decimal).Value      = (object?)otdTargetRate  ?? DBNull.Value;
        cmd.Parameters["@Otd"].Precision = 5; cmd.Parameters["@Otd"].Scale = 2;
        cmd.Parameters.Add("@Pay",  SqlDbType.VarChar,  30).Value = (object?)paymentTerms   ?? DBNull.Value;
        cmd.Parameters.Add("@Active",SqlDbType.Bit).Value         = activeFlag;
        cmd.Parameters.Add("@By",   SqlDbType.VarChar, 20).Value = modifiedBy;
        cmd.ExecuteNonQuery();
    }

    // 사용처 = 품목 공급 매핑·발주·구매요청·납품·납품서·케이스·포탈 사용자·예비품 공급사·원단 공급사
    const string VendorUsageSql = """
        IF NOT EXISTS (SELECT 1 FROM dbo.MD_Vendor WITH (UPDLOCK, HOLDLOCK) WHERE VendorID = @K) RETURN;
        INSERT @r SELECT 'ITEMVENDOR', ItemNo FROM dbo.SCM_ItemVendor WHERE VendorID = @K;
        INSERT @r SELECT DISTINCT 'PO', PoNumber FROM dbo.WH_PurchaseOrder WHERE VendorID = @K;
        INSERT @r SELECT 'PR', PrNumber FROM dbo.PP_PurchaseRequest WHERE VendorID = @K;
        INSERT @r SELECT 'DELIVERY', ISNULL(DeliveryNumber, CAST(DeliveryID AS varchar(20))) FROM dbo.SCM_Delivery WHERE VendorID = @K;
        INSERT @r SELECT 'DNOTE', ISNULL(NoteNumber, CAST(NoteID AS varchar(20))) FROM dbo.SCM_DeliveryNote WHERE VendorID = @K;
        INSERT @r SELECT 'DCASE', CaseNo FROM dbo.SCM_DeliveryCase WHERE VendorID = @K;
        INSERT @r SELECT 'PORTALUSER', UserID FROM dbo.SCM_PortalVendorUser WHERE VendorID = @K;
        INSERT @r SELECT 'SPARE', SparePartNo FROM dbo.MD_SparePart WHERE SupplierID = @K;
        INSERT @r SELECT 'FABRIC', MatLotID FROM dbo.MD_PaintFabric WHERE SupplierID = @K;
        """;

    public List<UsageRef> VendorUsages(string vendorId) => UsagesOf(VendorUsageSql, vendorId);

    /// <summary>사용처가 없을 때만 지우고 빈 목록, 있으면 지우지 않고 그 목록.</summary>
    public List<UsageRef> DeleteVendor(string vendorId)
        => DeleteIfUnused(VendorUsageSql, "DELETE dbo.MD_Vendor WHERE VendorID = @K;", vendorId);

    // ╔══════════════════════════════════════════════════════════════════╗
    // ║  MD_Mold (MD-007)                                                ║
    // ╚══════════════════════════════════════════════════════════════════╝

    // CarType/RefCode/AssyInjResultFlag/CumulativeShots 는 SIS 정합화(migrate_mold_master.sql)
    // 추가 컬럼 — 뒤쪽 기본값 파라미터라 기존 위치 인자 호출과 호환된다.
    public record MoldRow(
        string MoldID, string? MoldName,
        int? RatedShots, int? CurrentShots, int? CavityCount, int? Tonnage,
        string? StorageLoc, DateOnly? LastMaintDate, string? Status,
        string? CreatedBy, DateTime? CreatedTS,
        string? ModifiedBy, DateTime? ModifiedTS,
        string? CarType = null, string? RefCode = null,
        bool AssyInjResultFlag = false, long CumulativeShots = 0, int? MoldChangeMin = null);

    public List<MoldRow> ListMolds()
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand("""
            SELECT MoldID, MoldName,
                   RatedShots, CurrentShots, CavityCount, Tonnage,
                   StorageLoc, LastMaintDate, Status,
                   CreatedBy, CreatedTS, ModifiedBy, ModifiedTS,
                   CarType, RefCode, AssyInjResultFlag, CumulativeShots, MoldChangeMin
            FROM   dbo.MD_Mold
            ORDER  BY MoldID;
            """, conn);
        using var r = cmd.ExecuteReader();
        var list = new List<MoldRow>();
        while (r.Read())
            list.Add(new MoldRow(
                (string)r["MoldID"],
                r["MoldName"]      as string,
                r["RatedShots"]    is int rs ? rs : null,
                r["CurrentShots"]  is int cs ? cs : null,
                r["CavityCount"]   is int cc ? cc : null,
                r["Tonnage"]       is int tn ? tn : null,
                r["StorageLoc"]    as string,
                r["LastMaintDate"] is DateTime lmd ? DateOnly.FromDateTime(lmd) : null,
                r["Status"]        as string,
                r["CreatedBy"]     as string,
                r["CreatedTS"]     as DateTime?,
                r["ModifiedBy"]    as string,
                r["ModifiedTS"]    as DateTime?,
                r["CarType"]       as string,
                r["RefCode"]       as string,
                r["AssyInjResultFlag"] is bool af && af,
                r["CumulativeShots"]   is long cum ? cum : 0,
                r["MoldChangeMin"]     is int mcm ? mcm : null));
        return list;
    }

    /// <summary>
    /// 중복 판정은 PK(MoldID)가 아니라 UX_MD_Mold_MoldCodeClean 과 같은 규칙(하이픈 제거)으로
    /// 봐야 한다 — 'LQ2DTRU' 는 PK 로는 새 값이지만 'LQ2-DTRU' 와 같은 금형이라 INSERT 가 깨진다.
    /// 충돌한 기존 MoldID 를 돌려줘 호출부가 어느 금형과 겹치는지 알릴 수 있게 한다.
    /// </summary>
    public string? FindMoldIdByCleanCode(string moldId)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(
            "SELECT MoldID FROM dbo.MD_Mold WHERE MoldCodeClean = REPLACE(@I,'-','');", conn);
        cmd.Parameters.Add("@I", SqlDbType.VarChar, 20).Value = moldId;
        return cmd.ExecuteScalar() as string;
    }

    public void InsertMold(
        string moldId, string? moldName,
        int? ratedShots, int? currentShots, int? cavityCount, int? tonnage,
        string? storageLoc, DateOnly? lastMaintDate, string? status, string createdBy,
        string? carType = null, string? refCode = null, bool assyInjResultFlag = false, int? moldChangeMin = null)
    {
        MdValueRules.Throw(MdValueRules.MoldStorageLoc(storageLoc));
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand("""
            INSERT INTO dbo.MD_Mold
              (MoldID, MoldName, RatedShots, CurrentShots, CavityCount, Tonnage,
               StorageLoc, LastMaintDate, Status, CarType, RefCode, AssyInjResultFlag, MoldChangeMin,
               CreatedBy, CreatedTS)
            VALUES
              (@ID, @Name, @RS, @CS, @CC, @Ton,
               @Loc, @Maint, @St, @Car, @Ref, @Assy, @Chg, @By, SYSDATETIME());
            """, conn);
        cmd.Parameters.Add("@Car",  SqlDbType.VarChar, 20).Value = (object?)carType ?? DBNull.Value;
        cmd.Parameters.Add("@Ref",  SqlDbType.VarChar, 20).Value = (object?)refCode ?? DBNull.Value;
        cmd.Parameters.Add("@Assy", SqlDbType.Bit).Value         = assyInjResultFlag;
        cmd.Parameters.Add("@Chg",  SqlDbType.Int).Value         = (object?)moldChangeMin ?? DBNull.Value;
        cmd.Parameters.Add("@ID",    SqlDbType.VarChar,  20).Value = moldId;
        cmd.Parameters.Add("@Name",  SqlDbType.NVarChar, 50).Value = (object?)moldName     ?? DBNull.Value;
        cmd.Parameters.Add("@RS",    SqlDbType.Int).Value          = (object?)ratedShots   ?? DBNull.Value;
        cmd.Parameters.Add("@CS",    SqlDbType.Int).Value          = (object?)currentShots ?? DBNull.Value;
        cmd.Parameters.Add("@CC",    SqlDbType.Int).Value          = (object?)cavityCount  ?? DBNull.Value;
        cmd.Parameters.Add("@Ton",   SqlDbType.Int).Value          = (object?)tonnage      ?? DBNull.Value;
        cmd.Parameters.Add("@Loc",   SqlDbType.VarChar,  20).Value = (object?)storageLoc   ?? DBNull.Value;
        cmd.Parameters.Add("@Maint", SqlDbType.Date).Value         = lastMaintDate.HasValue
                                                                        ? lastMaintDate.Value.ToDateTime(TimeOnly.MinValue)
                                                                        : DBNull.Value;
        cmd.Parameters.Add("@St",    SqlDbType.VarChar,  10).Value = (object?)status       ?? DBNull.Value;
        cmd.Parameters.Add("@By",    SqlDbType.VarChar,  20).Value = createdBy;
        cmd.ExecuteNonQuery();
    }

    public void UpdateMold(
        string moldId, string? moldName,
        int? ratedShots, int? currentShots, int? cavityCount, int? tonnage,
        string? storageLoc, DateOnly? lastMaintDate, string? status, string modifiedBy,
        string? carType = null, string? refCode = null, bool assyInjResultFlag = false, int? moldChangeMin = null)
    {
        MdValueRules.Throw(MdValueRules.MoldStorageLoc(storageLoc));
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand("""
            UPDATE dbo.MD_Mold SET
              MoldName=@Name, RatedShots=@RS, CurrentShots=@CS,
              CavityCount=@CC, Tonnage=@Ton, StorageLoc=@Loc,
              LastMaintDate=@Maint, Status=@St,
              CarType=@Car, RefCode=@Ref, AssyInjResultFlag=@Assy, MoldChangeMin=@Chg,
              ModifiedBy=@By, ModifiedTS=SYSDATETIME()
            WHERE  MoldID=@ID;
            """, conn);
        cmd.Parameters.Add("@Car",  SqlDbType.VarChar, 20).Value = (object?)carType ?? DBNull.Value;
        cmd.Parameters.Add("@Ref",  SqlDbType.VarChar, 20).Value = (object?)refCode ?? DBNull.Value;
        cmd.Parameters.Add("@Assy", SqlDbType.Bit).Value         = assyInjResultFlag;
        cmd.Parameters.Add("@Chg",  SqlDbType.Int).Value         = (object?)moldChangeMin ?? DBNull.Value;
        cmd.Parameters.Add("@ID",    SqlDbType.VarChar,   20).Value = moldId;
        cmd.Parameters.Add("@Name",  SqlDbType.NVarChar,  50).Value = (object?)moldName     ?? DBNull.Value;
        cmd.Parameters.Add("@RS",    SqlDbType.Int).Value           = (object?)ratedShots   ?? DBNull.Value;
        cmd.Parameters.Add("@CS",    SqlDbType.Int).Value           = (object?)currentShots ?? DBNull.Value;
        cmd.Parameters.Add("@CC",    SqlDbType.Int).Value           = (object?)cavityCount  ?? DBNull.Value;
        cmd.Parameters.Add("@Ton",   SqlDbType.Int).Value           = (object?)tonnage      ?? DBNull.Value;
        cmd.Parameters.Add("@Loc",   SqlDbType.VarChar,   20).Value = (object?)storageLoc   ?? DBNull.Value;
        cmd.Parameters.Add("@Maint", SqlDbType.Date).Value          = lastMaintDate.HasValue
                                                                         ? lastMaintDate.Value.ToDateTime(TimeOnly.MinValue)
                                                                         : DBNull.Value;
        cmd.Parameters.Add("@St",    SqlDbType.VarChar,   10).Value = (object?)status       ?? DBNull.Value;
        cmd.Parameters.Add("@By",    SqlDbType.VarChar,   20).Value = modifiedBy;
        cmd.ExecuteNonQuery();
    }

    // 사용처 = 제품정보(MD_MoldItem — 품번·색상)·라인 배정(MD_MoldLine)·설비 장착(MNT_EquipmentStatus)·라인 스케줄(지난 날짜 포함)·
    // 작업지시·샷 카운트(MNT_MoldShotCount)·사출 LOT(10-12 사용자 결정). 실적·샷·교체 이력(PR_ProductionResult·PR_ShotCount·PR_MoldChange)은
    // 품목 삭제와 같이 보지 않는다 — 사출 LOT 가 대신 막는다
    const string MoldUsageSql = """
        IF NOT EXISTS (SELECT 1 FROM dbo.MD_Mold WITH (UPDLOCK, HOLDLOCK) WHERE MoldID = @K) RETURN;
        INSERT @r SELECT 'MOLDITEM', ItemNo + ISNULL(' ' + Color, '') FROM dbo.MD_MoldItem WHERE MoldID = @K;
        INSERT @r SELECT 'MOLDLINE', LineCode FROM dbo.MD_MoldLine WHERE MoldID = @K;
        INSERT @r SELECT 'MOUNTED', EquipID FROM dbo.MNT_EquipmentStatus WHERE MountedMoldID = @K;
        INSERT @r SELECT DISTINCT 'SCHEDULE', LineID + ' ' + CONVERT(char(10), ScheduleDate, 23) FROM dbo.PP_LineSchedule WHERE MoldID = @K;
        INSERT @r SELECT 'WO', WoNumber FROM dbo.PP_WorkOrder WHERE MoldID = @K;
        INSERT @r SELECT 'SHOTCOUNT', ISNULL(ItemNo, CAST(MoldShotCountID AS varchar(20))) FROM dbo.MNT_MoldShotCount WHERE MoldID = @K;
        INSERT @r SELECT 'LOT', ISNULL(l.LotCode, CAST(p.LotID AS varchar(20))) FROM dbo.PR_InjLot p LEFT JOIN dbo.tbl_Lot l ON l.LotID = p.LotID WHERE p.MoldID = @K;
        """;

    public List<UsageRef> MoldUsages(string moldId) => UsagesOf(MoldUsageSql, moldId);

    /// <summary>사용처가 없을 때만 금형을 지우고 빈 목록, 있으면 지우지 않고 그 목록.</summary>
    public List<UsageRef> DeleteMold(string moldId)
        => DeleteIfUnused(MoldUsageSql, "DELETE dbo.MD_Mold WHERE MoldID = @K;", moldId);

    // ╔══════════════════════════════════════════════════════════════════╗
    // ║  MD_MoldItem (ZPD20042 — 금형별 제품정보, SIS APM2120)           ║
    // ╚══════════════════════════════════════════════════════════════════╝

    public record MoldItemRow(
        string MoldID, string ItemNo, string? ItemName,
        string? Color, int CavitySeq, string? CavityPos,
        decimal? Usage, string? ResinItemNo, decimal? ResinUsage,
        int CavityCount, string? MoldCategory, bool ActiveFlag,
        string? CreatedBy, DateTime? CreatedTS, string? ModifiedBy, DateTime? ModifiedTS);

    /// <summary>
    /// MD-007 금형별 제품 관리 — 품번·품명에 검색어가 들어 있는 제품정보(MD_MoldItem)를 가진 금형 ID. 금형 목록 검색을 품번으로도 하게 한다.
    /// 부분 일치이고 대소문자를 가리지 않는다(와일드카드 문자도 글자 그대로 찾는다).
    /// </summary>
    public HashSet<string> FindMoldIdsByItem(string text)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(text)) return set;
        const string sql = """
            SELECT DISTINCT mi.MoldID
            FROM   dbo.MD_MoldItem mi
            LEFT JOIN dbo.MD_Item i ON i.ItemNo = mi.ItemNo
            WHERE  CHARINDEX(@Q, mi.ItemNo) > 0 OR CHARINDEX(@Q, ISNULL(i.ItemName, N'')) > 0;
            """;
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(sql, conn);
        ColumnParams.AddFilter(cmd, "@Q", null, text.Trim());
        using var r = cmd.ExecuteReader();
        while (r.Read()) set.Add(r.GetString(0));
        return set;
    }

    public List<MoldItemRow> ListMoldItems(string moldId)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand("""
            SELECT mi.MoldID, mi.ItemNo, i.ItemName,
                   mi.Color, mi.CavitySeq, mi.CavityPos,
                   mi.[Usage], mi.ResinItemNo, mi.ResinUsage,
                   mi.CavityCount, mi.MoldCategory, mi.ActiveFlag,
                   mi.CreatedBy, mi.CreatedTS, mi.ModifiedBy, mi.ModifiedTS
            FROM   dbo.MD_MoldItem mi
            LEFT   JOIN dbo.MD_Item i ON i.ItemNo = mi.ItemNo
            WHERE  mi.MoldID=@I
            ORDER  BY mi.CavitySeq, mi.ItemNo;
            """, conn);
        cmd.Parameters.Add("@I", SqlDbType.VarChar, 20).Value = moldId;
        using var r = cmd.ExecuteReader();
        var list = new List<MoldItemRow>();
        while (r.Read())
            list.Add(new MoldItemRow(
                (string)r["MoldID"], (string)r["ItemNo"], r["ItemName"] as string,
                r["Color"] as string, Convert.ToInt32(r["CavitySeq"]), r["CavityPos"] as string,
                r["Usage"]      is decimal u  ? u  : null,
                r["ResinItemNo"] as string,
                r["ResinUsage"] is decimal ru ? ru : null,
                Convert.ToInt32(r["CavityCount"]), r["MoldCategory"] as string,
                r["ActiveFlag"] is bool af && af,
                r["CreatedBy"] as string, r["CreatedTS"] as DateTime?,
                r["ModifiedBy"] as string, r["ModifiedTS"] as DateTime?));
        return list;
    }

    public record MoldSiblingRow(string MoldID, string? MoldName, string ItemNo, string? ItemName, string? Color, string? CavityPos, bool ActiveFlag);

    /// <summary>
    /// 품번 BOM 미리보기 — 이 품번을 찍는 금형(MD_MoldItem)과 그 금형의 제품 전부(자기 자신 포함). 금형·캐비티 순.
    /// </summary>
    public List<MoldSiblingRow> ListMoldSiblings(string itemNo)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand("""
            SELECT mi.MoldID, m.MoldName, mi.ItemNo, i.ItemName, mi.Color, mi.CavityPos,
                   CAST(ISNULL(mi.ActiveFlag, 1) AS bit) AS ActiveFlag
            FROM   dbo.MD_MoldItem mi
            LEFT   JOIN dbo.MD_Mold m ON m.MoldID = mi.MoldID
            LEFT   JOIN dbo.MD_Item i ON i.ItemNo = mi.ItemNo
            WHERE  mi.MoldID IN (SELECT MoldID FROM dbo.MD_MoldItem WHERE ItemNo = @P)
            ORDER  BY mi.MoldID, mi.CavitySeq, mi.ItemNo;
            """, conn);
        ColumnParams.AddFilter(cmd, "@P", "MD_MoldItem.ItemNo", itemNo);
        using var r = cmd.ExecuteReader();
        var list = new List<MoldSiblingRow>();
        while (r.Read())
            list.Add(new MoldSiblingRow((string)r["MoldID"], r["MoldName"] as string, (string)r["ItemNo"], r["ItemName"] as string,
                                        r["Color"] as string, r["CavityPos"] as string, (bool)r["ActiveFlag"]));
        return list;
    }

    /// <summary>팝업용 금형 요약 — 마스터(MD_Mold) + Shot 카운트(MNT_MoldShotCount)의 장착 설비·등급.</summary>
    public record MoldInfoRow(
        string MoldID, string? MoldName, string? CarType,
        int? CavityCount, int? Tonnage, int? RatedShots, int? CurrentShots, long CumulativeShots,
        string? Status, string? StorageLoc, DateOnly? LastMaintDate,
        string? MountedEquipID, string? MountedEquipName, string? ThresholdLevel);

    /// <summary>
    /// WO 팝업·품번 BOM 미리보기의 금형 정보. moldIds 가 있으면 그 금형들, 없으면 itemNos 중 하나라도 찍는 금형(MD_MoldItem) 전부. 금형 ID 순.
    /// </summary>
    public List<MoldInfoRow> ListMoldInfo(IEnumerable<string>? moldIds, IEnumerable<string>? itemNos = null)
    {
        static List<string> Clean(IEnumerable<string>? v) => (v ?? Enumerable.Empty<string>())
            .Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(50).ToList();
        var ids = Clean(moldIds);
        var items = Clean(itemNos);
        if (ids.Count == 0 && items.Count == 0) return new();

        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand { Connection = conn };
        string where;
        if (ids.Count > 0)
        {
            var names = new List<string>();
            for (var k = 0; k < ids.Count; k++)
            {
                names.Add("@M" + k);
                ColumnParams.AddFilter(cmd, "@M" + k, "MD_Mold.MoldID", ids[k]);
            }
            where = $"m.MoldID IN ({string.Join(",", names)})";
        }
        else
        {
            var names = new List<string>();
            for (var k = 0; k < items.Count; k++)
            {
                names.Add("@P" + k);
                ColumnParams.AddFilter(cmd, "@P" + k, "MD_MoldItem.ItemNo", items[k]);
            }
            where = $"m.MoldID IN (SELECT MoldID FROM dbo.MD_MoldItem WHERE ItemNo IN ({string.Join(",", names)}))";
        }
        cmd.CommandText = $"""
            SELECT m.MoldID, m.MoldName, m.CarType, m.CavityCount, m.Tonnage,
                   m.RatedShots, m.CurrentShots, m.CumulativeShots,
                   m.Status, m.StorageLoc, m.LastMaintDate,
                   sc.MountedEquipID, e.EquipName AS MountedEquipName, sc.ThresholdLevel
            FROM   dbo.MD_Mold m
            OUTER APPLY (SELECT TOP (1) s.MountedEquipID, s.ThresholdLevel
                         FROM dbo.MNT_MoldShotCount s WHERE s.MoldID = m.MoldID
                         ORDER BY s.MoldShotCountID DESC) sc
            LEFT   JOIN dbo.MD_Equipment e ON e.EquipID = sc.MountedEquipID
            WHERE  {where}
            ORDER  BY m.MoldID;
            """;
        using var r = cmd.ExecuteReader();
        var list = new List<MoldInfoRow>();
        while (r.Read())
            list.Add(new MoldInfoRow(
                (string)r["MoldID"], r["MoldName"] as string, r["CarType"] as string,
                r["CavityCount"] as int?, r["Tonnage"] as int?,
                r["RatedShots"] as int?, r["CurrentShots"] as int?,
                r["CumulativeShots"] is long cum ? cum : 0,
                r["Status"] as string, r["StorageLoc"] as string,
                r["LastMaintDate"] is DateTime lmd ? DateOnly.FromDateTime(lmd) : null,
                r["MountedEquipID"] as string, r["MountedEquipName"] as string, r["ThresholdLevel"] as string));
        return list;
    }

    public bool MoldItemExists(string moldId, string itemNo)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(
            "SELECT 1 FROM dbo.MD_MoldItem WHERE MoldID=@I AND ItemNo=@P;", conn);
        cmd.Parameters.Add("@I", SqlDbType.VarChar, 20).Value = moldId;
        cmd.Parameters.Add("@P", SqlDbType.VarChar, 20).Value = itemNo;
        return cmd.ExecuteScalar() is not null;
    }

    public void InsertMoldItem(
        string moldId, string itemNo, string? color, int cavitySeq, string? cavityPos,
        decimal? usage, string? resinItemNo, decimal? resinUsage,
        int cavityCount, string? moldCategory, bool activeFlag, string createdBy)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand("""
            INSERT INTO dbo.MD_MoldItem
              (MoldID, ItemNo, Color, CavitySeq, CavityPos,
               [Usage], ResinItemNo, ResinUsage, CavityCount, MoldCategory, ActiveFlag,
               CreatedBy, CreatedTS)
            VALUES
              (@I, @P, @Col, @Seq, @Pos, @U, @RI, @RU, @CC, @Cat, @Act, @By, SYSDATETIME());
            """, conn);
        FillMoldItemParams(cmd, moldId, itemNo, color, cavitySeq, cavityPos,
                           usage, resinItemNo, resinUsage, cavityCount, moldCategory, activeFlag);
        cmd.Parameters.Add("@By", SqlDbType.VarChar, 20).Value = createdBy;
        cmd.ExecuteNonQuery();
    }

    public void UpdateMoldItem(
        string moldId, string itemNo, string? color, int cavitySeq, string? cavityPos,
        decimal? usage, string? resinItemNo, decimal? resinUsage,
        int cavityCount, string? moldCategory, bool activeFlag, string modifiedBy)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand("""
            UPDATE dbo.MD_MoldItem SET
              Color=@Col, CavitySeq=@Seq, CavityPos=@Pos,
              [Usage]=@U, ResinItemNo=@RI, ResinUsage=@RU,
              CavityCount=@CC, MoldCategory=@Cat, ActiveFlag=@Act,
              ModifiedBy=@By, ModifiedTS=SYSDATETIME()
            WHERE  MoldID=@I AND ItemNo=@P;
            """, conn);
        FillMoldItemParams(cmd, moldId, itemNo, color, cavitySeq, cavityPos,
                           usage, resinItemNo, resinUsage, cavityCount, moldCategory, activeFlag);
        cmd.Parameters.Add("@By", SqlDbType.VarChar,   20).Value = modifiedBy;
        cmd.ExecuteNonQuery();
    }

    static void FillMoldItemParams(SqlCommand cmd,
        string moldId, string itemNo, string? color, int cavitySeq, string? cavityPos,
        decimal? usage, string? resinItemNo, decimal? resinUsage,
        int cavityCount, string? moldCategory, bool activeFlag)
    {
        cmd.Parameters.Add("@I",   SqlDbType.VarChar, 20).Value = moldId;
        cmd.Parameters.Add("@P",   SqlDbType.VarChar, 20).Value = itemNo;
        cmd.Parameters.Add("@Col", SqlDbType.VarChar, 10).Value = (object?)color        ?? DBNull.Value;
        cmd.Parameters.Add("@Seq", SqlDbType.Int).Value         = cavitySeq;
        cmd.Parameters.Add("@Pos", SqlDbType.VarChar,  4).Value = (object?)cavityPos    ?? DBNull.Value;
        cmd.Parameters.Add("@U",   SqlDbType.Decimal).Value     = (object?)usage        ?? DBNull.Value;
        cmd.Parameters.Add("@RI",  SqlDbType.VarChar, 20).Value = (object?)resinItemNo  ?? DBNull.Value;
        cmd.Parameters.Add("@RU",  SqlDbType.Decimal).Value     = (object?)resinUsage   ?? DBNull.Value;
        cmd.Parameters.Add("@CC",  SqlDbType.Int).Value         = cavityCount;
        cmd.Parameters.Add("@Cat", SqlDbType.VarChar, 20).Value = (object?)moldCategory ?? DBNull.Value;
        cmd.Parameters.Add("@Act", SqlDbType.Bit).Value         = activeFlag;
    }

    public void DeleteMoldItem(string moldId, string itemNo)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(
            "DELETE FROM dbo.MD_MoldItem WHERE MoldID=@I AND ItemNo=@P;", conn);
        cmd.Parameters.Add("@I", SqlDbType.VarChar, 20).Value = moldId;
        cmd.Parameters.Add("@P", SqlDbType.VarChar, 20).Value = itemNo;
        cmd.ExecuteNonQuery();
    }

    // ╔══════════════════════════════════════════════════════════════════╗
    // ║  MD_MoldLine (ZPD20043 — 라인별 금형, SIS APM2130)               ║
    // ╚══════════════════════════════════════════════════════════════════╝

    public record MoldLineRow(
        string LineCode, string MoldID, string? MoldName,
        decimal? UPH, decimal? PrepTime,
        string? CreatedBy, DateTime? CreatedTS, string? ModifiedBy, DateTime? ModifiedTS);

    public List<MoldLineRow> ListMoldLines(string lineCode)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand("""
            SELECT ml.LineCode, ml.MoldID, m.MoldName, ml.UPH, ml.PrepTime,
                   ml.CreatedBy, ml.CreatedTS, ml.ModifiedBy, ml.ModifiedTS
            FROM   dbo.MD_MoldLine ml
            LEFT   JOIN dbo.MD_Mold m ON m.MoldID = ml.MoldID
            WHERE  ml.LineCode=@L
            ORDER  BY ml.MoldID;
            """, conn);
        cmd.Parameters.Add("@L", SqlDbType.VarChar, 20).Value = lineCode;
        using var r = cmd.ExecuteReader();
        var list = new List<MoldLineRow>();
        while (r.Read())
            list.Add(new MoldLineRow(
                (string)r["LineCode"], (string)r["MoldID"], r["MoldName"] as string,
                r["UPH"]      is decimal u ? u : null,
                r["PrepTime"] is decimal p ? p : null,
                r["CreatedBy"] as string, r["CreatedTS"] as DateTime?,
                r["ModifiedBy"] as string, r["ModifiedTS"] as DateTime?));
        return list;
    }

    public bool MoldLineExists(string lineCode, string moldId)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(
            "SELECT 1 FROM dbo.MD_MoldLine WHERE LineCode=@L AND MoldID=@I;", conn);
        cmd.Parameters.Add("@L", SqlDbType.VarChar, 20).Value = lineCode;
        cmd.Parameters.Add("@I", SqlDbType.VarChar, 20).Value = moldId;
        return cmd.ExecuteScalar() is not null;
    }

    public void InsertMoldLine(string lineCode, string moldId, decimal? uph, decimal? prepTime, string createdBy)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand("""
            INSERT INTO dbo.MD_MoldLine (LineCode, MoldID, UPH, PrepTime, CreatedBy, CreatedTS)
            VALUES (@L, @I, @U, @P, @By, SYSDATETIME());
            """, conn);
        cmd.Parameters.Add("@L",  SqlDbType.VarChar, 20).Value = lineCode;
        cmd.Parameters.Add("@I",  SqlDbType.VarChar, 20).Value = moldId;
        cmd.Parameters.Add("@U",  SqlDbType.Decimal).Value     = (object?)uph      ?? DBNull.Value;
        cmd.Parameters.Add("@P",  SqlDbType.Decimal).Value     = (object?)prepTime ?? DBNull.Value;
        cmd.Parameters.Add("@By", SqlDbType.VarChar, 20).Value = createdBy;
        cmd.ExecuteNonQuery();
    }

    public void UpdateMoldLine(string lineCode, string moldId, decimal? uph, decimal? prepTime, string modifiedBy)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand("""
            UPDATE dbo.MD_MoldLine SET
              UPH=@U, PrepTime=@P, ModifiedBy=@By, ModifiedTS=SYSDATETIME()
            WHERE  LineCode=@L AND MoldID=@I;
            """, conn);
        cmd.Parameters.Add("@L",  SqlDbType.VarChar, 20).Value = lineCode;
        cmd.Parameters.Add("@I",  SqlDbType.VarChar, 20).Value = moldId;
        cmd.Parameters.Add("@U",  SqlDbType.Decimal).Value     = (object?)uph      ?? DBNull.Value;
        cmd.Parameters.Add("@P",  SqlDbType.Decimal).Value     = (object?)prepTime ?? DBNull.Value;
        cmd.Parameters.Add("@By", SqlDbType.VarChar,   20).Value = modifiedBy;
        cmd.ExecuteNonQuery();
    }

    public void DeleteMoldLine(string lineCode, string moldId)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(
            "DELETE FROM dbo.MD_MoldLine WHERE LineCode=@L AND MoldID=@I;", conn);
        cmd.Parameters.Add("@L", SqlDbType.VarChar, 20).Value = lineCode;
        cmd.Parameters.Add("@I", SqlDbType.VarChar, 20).Value = moldId;
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// 계획 배치용 금형 후보 — 품번의 활성 MD_MoldItem 금형(LH/RH 여러 행이라도 금형당 1건).
    /// AssignedToLine = 그 라인에 MD_MoldLine 배정, ChangeMin = COALESCE(라인 PrepTime, 금형 MoldChangeMin, 0) 올림.
    /// 선택 규칙은 AMES.Data.Services.MoldResolver.Choose.
    /// </summary>
    public List<MoldResolver.MoldCandidate> ListMoldCandidates(string itemNo, string lineId)
    {
        using var conn = _factory.OpenConnection();
        return ReadMoldCandidates(conn, null, itemNo, lineId);
    }

    internal static List<MoldResolver.MoldCandidate> ReadMoldCandidates(SqlConnection conn, SqlTransaction? tx, string itemNo, string lineId)
    {
        using var cmd = new SqlCommand("""
            SELECT DISTINCT mi.MoldID, mi.Color,
                   CAST(CASE WHEN ml.MoldID IS NULL THEN 0 ELSE 1 END AS bit) AS AssignedToLine,
                   CAST(CEILING(COALESCE(ml.PrepTime, CAST(m.MoldChangeMin AS decimal(18,4)), 0)) AS int) AS ChangeMin,
                   m.CavityCount,
                   (SELECT COUNT(*) FROM dbo.MD_MoldItem x
                    WHERE  x.MoldID = mi.MoldID AND ISNULL(x.ActiveFlag, 1) = 1 AND ISNULL(x.Color, '') = ISNULL(mi.Color, '')) AS ActiveItems
            FROM   dbo.MD_MoldItem mi
            JOIN   dbo.MD_Mold     m  ON m.MoldID  = mi.MoldID
            LEFT   JOIN dbo.MD_MoldLine ml ON ml.MoldID = mi.MoldID AND ml.LineCode = @Line
            WHERE  mi.ItemNo = @Item AND ISNULL(mi.ActiveFlag, 1) = 1
            ORDER  BY mi.MoldID;
            """, conn, tx);
        cmd.Parameters.Add("@Item", SqlDbType.VarChar, 20).Value = itemNo;
        cmd.Parameters.Add("@Line", SqlDbType.VarChar, 20).Value = lineId;
        using var r = cmd.ExecuteReader();
        var list = new List<MoldResolver.MoldCandidate>();
        while (r.Read())
            list.Add(new MoldResolver.MoldCandidate((string)r["MoldID"], (bool)r["AssignedToLine"], Convert.ToInt32(r["ChangeMin"]), r["Color"] as string,
                                                    r["CavityCount"] as int?, Convert.ToInt32(r["ActiveItems"])));
        return list;
    }

    // ╔══════════════════════════════════════════════════════════════════╗
    // ║  MD_WorkCenter (MD-006)                                          ║
    // ╚══════════════════════════════════════════════════════════════════╝

    public record WorkCenterRow(
        string WCID, string? WCName, string? DefaultLineID, string? ProcessCode,
        int? DailyCapacity, int? StdManpower,
        string? CostCenterCode, string? LocationDesc, bool ActiveFlag,
        string? CreatedBy, DateTime? CreatedTS,
        string? ModifiedBy, DateTime? ModifiedTS);

    public List<WorkCenterRow> ListWorkCenters()
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand("""
            SELECT WCID, WCName, DefaultLineID, ProcessCode,
                   DailyCapacity, StdManpower, CostCenterCode, LocationDesc,
                   ISNULL(ActiveFlag,1) AS ActiveFlag,
                   CreatedBy, CreatedTS, ModifiedBy, ModifiedTS
            FROM   dbo.MD_WorkCenter
            ORDER  BY WCID;
            """, conn);
        using var r = cmd.ExecuteReader();
        var list = new List<WorkCenterRow>();
        while (r.Read())
            list.Add(new WorkCenterRow(
                (string)r["WCID"],
                r["WCName"]         as string,
                r["DefaultLineID"]  as string,
                r["ProcessCode"]    as string,
                r["DailyCapacity"]  is int dc ? dc : null,
                r["StdManpower"]    is int sm ? sm : null,
                r["CostCenterCode"] as string,
                r["LocationDesc"]   as string,
                (bool)r["ActiveFlag"],
                r["CreatedBy"]      as string,
                r["CreatedTS"]      as DateTime?,
                r["ModifiedBy"]     as string,
                r["ModifiedTS"]     as DateTime?));
        return list;
    }

    public bool WorkCenterExists(string wcid)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(
            "SELECT 1 FROM dbo.MD_WorkCenter WHERE WCID=@I;", conn);
        cmd.Parameters.Add("@I", SqlDbType.VarChar, 20).Value = wcid;
        return cmd.ExecuteScalar() is not null;
    }

    public void InsertWorkCenter(
        string wcid, string? wcName, string? processCode,
        string? lineId, int? dailyCapacity, int? stdManpower,
        string? costCenterCode, string? locationDesc,
        bool activeFlag, string createdBy)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand("""
            INSERT INTO dbo.MD_WorkCenter
              (WCID, WCName, DefaultLineID, ProcessCode, DailyCapacity, StdManpower,
               CostCenterCode, LocationDesc, ActiveFlag, CreatedBy, CreatedTS)
            VALUES
              (@ID, @Name, @Line, @Proc, @Cap, @Man,
               @CC, @Loc, @Act, @By, SYSDATETIME());
            """, conn);
        cmd.Parameters.Add("@ID",   SqlDbType.VarChar,  20).Value = wcid;
        cmd.Parameters.Add("@Name", SqlDbType.NVarChar, 50).Value = (object?)wcName         ?? DBNull.Value;
        cmd.Parameters.Add("@Proc", SqlDbType.VarChar,  10).Value = (object?)processCode    ?? DBNull.Value;
        cmd.Parameters.Add("@Line", SqlDbType.VarChar,  20).Value = (object?)lineId         ?? DBNull.Value;
        cmd.Parameters.Add("@Cap",  SqlDbType.Int).Value          = (object?)dailyCapacity  ?? DBNull.Value;
        cmd.Parameters.Add("@Man",  SqlDbType.Int).Value          = (object?)stdManpower    ?? DBNull.Value;
        cmd.Parameters.Add("@CC",   SqlDbType.VarChar,  20).Value = (object?)costCenterCode ?? DBNull.Value;
        cmd.Parameters.Add("@Loc",  SqlDbType.NVarChar, 60).Value = (object?)locationDesc   ?? DBNull.Value;
        cmd.Parameters.Add("@Act",  SqlDbType.Bit).Value          = activeFlag;
        cmd.Parameters.Add("@By",   SqlDbType.VarChar,  20).Value = createdBy;
        cmd.ExecuteNonQuery();
    }

    public void UpdateWorkCenter(
        string wcid, string? wcName, string? processCode,
        string? lineId, int? dailyCapacity, int? stdManpower,
        string? costCenterCode, string? locationDesc,
        bool activeFlag, string modifiedBy)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand("""
            UPDATE dbo.MD_WorkCenter SET
              WCName=@Name, DefaultLineID=@Line, ProcessCode=@Proc,
              DailyCapacity=@Cap, StdManpower=@Man,
              CostCenterCode=@CC, LocationDesc=@Loc,
              ActiveFlag=@Act, ModifiedBy=@By, ModifiedTS=SYSDATETIME()
            WHERE  WCID=@ID;
            """, conn);
        cmd.Parameters.Add("@ID",   SqlDbType.VarChar,   20).Value = wcid;
        cmd.Parameters.Add("@Name", SqlDbType.NVarChar,  50).Value = (object?)wcName         ?? DBNull.Value;
        cmd.Parameters.Add("@Proc", SqlDbType.VarChar,   10).Value = (object?)processCode    ?? DBNull.Value;
        cmd.Parameters.Add("@Line", SqlDbType.VarChar,   20).Value = (object?)lineId         ?? DBNull.Value;
        cmd.Parameters.Add("@Cap",  SqlDbType.Int).Value           = (object?)dailyCapacity  ?? DBNull.Value;
        cmd.Parameters.Add("@Man",  SqlDbType.Int).Value           = (object?)stdManpower    ?? DBNull.Value;
        cmd.Parameters.Add("@CC",   SqlDbType.VarChar,   20).Value = (object?)costCenterCode ?? DBNull.Value;
        cmd.Parameters.Add("@Loc",  SqlDbType.NVarChar,  60).Value = (object?)locationDesc   ?? DBNull.Value;
        cmd.Parameters.Add("@Act",  SqlDbType.Bit).Value           = activeFlag;
        cmd.Parameters.Add("@By",   SqlDbType.VarChar,   20).Value = modifiedBy;
        cmd.ExecuteNonQuery();
    }

    // 사용처 = 이 작업장에 속한 라인·설비 (POP 모듈 분기가 라인 → 작업장 ProcessCode 로 정해진다)
    const string WorkCenterUsageSql = """
        IF NOT EXISTS (SELECT 1 FROM dbo.MD_WorkCenter WITH (UPDLOCK, HOLDLOCK) WHERE WCID = @K) RETURN;
        INSERT @r SELECT 'LINE',  LineID  FROM dbo.MD_Line      WHERE WCID = @K;
        INSERT @r SELECT 'EQUIP', EquipID FROM dbo.MD_Equipment WHERE WCID = @K;
        """;

    public List<UsageRef> WorkCenterUsages(string wcid) => UsagesOf(WorkCenterUsageSql, wcid);

    /// <summary>사용처가 없을 때만 지우고 빈 목록, 있으면 지우지 않고 그 목록.</summary>
    public List<UsageRef> DeleteWorkCenter(string wcid)
        => DeleteIfUnused(WorkCenterUsageSql, "DELETE dbo.MD_WorkCenter WHERE WCID = @K;", wcid);

    // ╔══════════════════════════════════════════════════════════════════╗
    // ║  MD_Station (MD-002)                                             ║
    // ╚══════════════════════════════════════════════════════════════════╝

    public record StationRow(
        string StationCode, string? StationName, string? StationNameEn, string? LineID,
        string? ProcessCode,   // 파생: 라인 → 작업장(WCID) → ProcessCode 상속 (저장 컬럼 아님)
        string? FormName,
        int? OrderSeq, string? Status,
        string? CreatedBy, DateTime? CreatedTS,
        string? ModifiedBy, DateTime? ModifiedTS);

    public List<StationRow> ListStations()
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand($"""
            SELECT st.StationCode, st.StationName, st.StationNameEn, st.LineID,
                   wc.ProcessCode AS ProcessCode,
                   st.FormName, st.OrderSeq, st.Status,
                   st.CreatedBy, st.CreatedTS, st.ModifiedBy, st.ModifiedTS
            FROM   dbo.MD_Station st
            LEFT JOIN dbo.MD_Line       l  ON l.LineID = st.LineID
            LEFT JOIN dbo.MD_WorkCenter wc ON wc.WCID  = l.WCID
            ORDER  BY {LineOrder.RankSql("st.LineID")}, st.LineID, st.OrderSeq, st.StationCode;
            """, conn);
        using var r = cmd.ExecuteReader();
        var list = new List<StationRow>();
        while (r.Read())
            list.Add(new StationRow(
                (string)r["StationCode"],
                r["StationName"]   as string,
                r["StationNameEn"] as string,
                r["LineID"]        as string,
                r["ProcessCode"]   as string,
                r["FormName"]      as string,
                r["OrderSeq"]      is int os ? os : null,
                r["Status"]        as string,
                r["CreatedBy"]     as string,
                r["CreatedTS"]     as DateTime?,
                r["ModifiedBy"]    as string,
                r["ModifiedTS"]    as DateTime?));
        return list;
    }

    /// <summary>POP 로그인 픽커용 — 해당 라인의 활성 스테이션 (OrderSeq 순).</summary>
    public List<StationRow> ListActiveStations(string lineId)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand("dbo.SP_POP_MASTER_ListActiveStations", conn) { CommandType = System.Data.CommandType.StoredProcedure };
        cmd.Parameters.Add("@L", SqlDbType.VarChar, 20).Value = lineId;
        using var r = cmd.ExecuteReader();
        var list = new List<StationRow>();
        while (r.Read())
            list.Add(new StationRow(
                (string)r["StationCode"],
                r["StationName"]   as string,
                r["StationNameEn"] as string,
                r["LineID"]        as string,
                r["ProcessCode"]   as string,
                r["FormName"]      as string,
                r["OrderSeq"]      is int os ? os : null,
                r["Status"]        as string,
                r["CreatedBy"]     as string,
                r["CreatedTS"]     as DateTime?,
                r["ModifiedBy"]    as string,
                r["ModifiedTS"]    as DateTime?));
        return list;
    }

    public bool StationExists(string id)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(
            "SELECT 1 FROM dbo.MD_Station WHERE StationCode=@I;", conn);
        cmd.Parameters.Add("@I", SqlDbType.VarChar, 20).Value = id;
        return cmd.ExecuteScalar() is not null;
    }

    public void InsertStation(
        string stationId, string? stationName, string? stationNameEn, string? lineId,
        string? formName, int? orderSeq, string? status, string createdBy)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand("""
            INSERT INTO dbo.MD_Station
              (StationCode, StationName, StationNameEn, LineID, FormName, OrderSeq, Status, CreatedBy, CreatedTS)
            VALUES
              (@ID, @Name, @NameEn, @Line, @Form, @Seq, @St, @By, SYSDATETIME());
            """, conn);
        cmd.Parameters.Add("@ID",    SqlDbType.VarChar,  20).Value = stationId;
        cmd.Parameters.Add("@Name",  SqlDbType.NVarChar, 60).Value = (object?)stationName   ?? DBNull.Value;
        cmd.Parameters.Add("@NameEn",SqlDbType.NVarChar, 60).Value = (object?)stationNameEn ?? DBNull.Value;
        cmd.Parameters.Add("@Line",  SqlDbType.VarChar,  20).Value = (object?)lineId        ?? DBNull.Value;
        cmd.Parameters.Add("@Form",  SqlDbType.VarChar,  50).Value = (object?)formName      ?? DBNull.Value;
        cmd.Parameters.Add("@Seq",   SqlDbType.Int).Value          = (object?)orderSeq      ?? DBNull.Value;
        cmd.Parameters.Add("@St",    SqlDbType.VarChar,  10).Value = (object?)status        ?? DBNull.Value;
        cmd.Parameters.Add("@By",    SqlDbType.VarChar,  20).Value = createdBy;
        cmd.ExecuteNonQuery();
    }

    public void UpdateStation(
        string stationId, string? stationName, string? stationNameEn, string? lineId,
        string? formName, int? orderSeq, string? status, string modifiedBy)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand("""
            UPDATE dbo.MD_Station SET
              StationName=@Name, StationNameEn=@NameEn, LineID=@Line, FormName=@Form,
              OrderSeq=@Seq, Status=@St, ModifiedBy=@By, ModifiedTS=SYSDATETIME()
            WHERE  StationCode=@ID;
            """, conn);
        cmd.Parameters.Add("@ID",    SqlDbType.VarChar,   20).Value = stationId;
        cmd.Parameters.Add("@Name",  SqlDbType.NVarChar,  60).Value = (object?)stationName   ?? DBNull.Value;
        cmd.Parameters.Add("@NameEn",SqlDbType.NVarChar,  60).Value = (object?)stationNameEn ?? DBNull.Value;
        cmd.Parameters.Add("@Line",  SqlDbType.VarChar,   20).Value = (object?)lineId        ?? DBNull.Value;
        cmd.Parameters.Add("@Form",  SqlDbType.VarChar,   50).Value = (object?)formName      ?? DBNull.Value;
        cmd.Parameters.Add("@Seq",   SqlDbType.Int).Value           = (object?)orderSeq      ?? DBNull.Value;
        cmd.Parameters.Add("@St",    SqlDbType.VarChar,   10).Value = (object?)status        ?? DBNull.Value;
        cmd.Parameters.Add("@By",    SqlDbType.VarChar,   20).Value = modifiedBy;
        cmd.ExecuteNonQuery();
    }

    // 사용처 = BOP (INJ/IMG-MAIN 좌측 품번 목록이 스테이션 BOP 로 정해진다). POP 세션·캐시 같은 이력은 보지 않는다
    const string StationUsageSql = """
        IF NOT EXISTS (SELECT 1 FROM dbo.MD_Station WITH (UPDLOCK, HOLDLOCK) WHERE StationCode = @K) RETURN;
        INSERT @r SELECT 'BOP', ISNULL(ItemNo, '-') + ' #' + ISNULL(CAST(StepSeq AS varchar(10)), '-') FROM dbo.MD_Bop WHERE StationCode = @K;
        """;

    public List<UsageRef> StationUsages(string stationId) => UsagesOf(StationUsageSql, stationId);

    /// <summary>사용처가 없을 때만 지우고 빈 목록, 있으면 지우지 않고 그 목록.</summary>
    public List<UsageRef> DeleteStation(string stationId)
        => DeleteIfUnused(StationUsageSql, "DELETE dbo.MD_Station WHERE StationCode = @K;", stationId);

    // ╔══════════════════════════════════════════════════════════════════╗
    // ║  MD_Line (MD-08)                                                 ║
    // ╚══════════════════════════════════════════════════════════════════╝

    public record LineRow(
        string LineID, string? LineName, string? LineNameEn,
        string? PlantCode, string? WCID,
        int? DailyCap, string? ShiftPattern,
        bool RfidEnabledFlag, string? Status,
        string? CreatedBy, DateTime? CreatedTS,
        string? ModifiedBy, DateTime? ModifiedTS,string? LotPrefix=null);

    /// <summary>
    /// POP 로그인 픽커용 — 활성 라인 + WC 상속 공정코드.
    /// WC 미배정 라인은 공정 판별이 불가하므로 제외한다.
    /// </summary>
    public record PopLineOptionRow(
        string LineID, string? LineName, string? LineNameEn, string ProcessCode);

    public List<PopLineOptionRow> ListPopLineOptions()
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand("dbo.SP_POP_MASTER_ListPopLineOptions", conn) { CommandType = System.Data.CommandType.StoredProcedure };
        using var r = cmd.ExecuteReader();
        var list = new List<PopLineOptionRow>();
        while (r.Read())
            list.Add(new PopLineOptionRow(
                (string)r["LineID"],
                r["LineName"]   as string,
                r["LineNameEn"] as string,
                (string)r["ProcessCode"]));
        return list;
    }

    /// <summary>재작업(작업장 공정 RWK) 라인 ID — 생산 라인이 아니라 비가동·가동 현황(PP-DTL·PP-ODM)에서 뺀다.</summary>
    public HashSet<string> ReworkLineIds()
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand("""
            SELECT l.LineID
            FROM   dbo.MD_Line l
            JOIN   dbo.MD_WorkCenter w ON w.WCID = l.WCID
            WHERE  w.ProcessCode = 'RWK';
            """, conn);
        using var r = cmd.ExecuteReader();
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (r.Read()) set.Add((string)r["LineID"]);
        return set;
    }

    /// <summary>
    /// 라인별 공정 정렬 순서 — 라인 작업장(WC)의 ProcessCode 를 공통코드 PROCESS 의 SortOrder 로 바꾼 값
    /// (사출 → 감싸기 → 도장 → 재작업). 공정을 모르는 라인은 사전에 없다 — 호출자가 맨 뒤로 보낸다.
    /// </summary>
    public Dictionary<string, int> LineProcessOrder()
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand("""
            SELECT l.LineID, c.SortOrder
            FROM   dbo.MD_Line l
            JOIN   dbo.MD_WorkCenter w ON w.WCID = l.WCID
            JOIN   dbo.MD_CodeItem  c ON c.GroupCode = 'PROCESS' AND c.CodeValue = w.ProcessCode
            WHERE  c.SortOrder IS NOT NULL;
            """, conn);
        using var r = cmd.ExecuteReader();
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        while (r.Read()) map[(string)r["LineID"]] = Convert.ToInt32(r["SortOrder"]);
        return map;
    }

    public List<LineRow> ListLines(string? search = null)
    {
        using var conn = _factory.OpenConnection();
        var sql = $"""
            SELECT LineID, LineName, LineNameEn, PlantCode, WCID,
                   DailyCap, ShiftPattern,
                   ISNULL(RfidEnabledFlag,0) AS RfidEnabledFlag, Status,
                   CreatedBy, CreatedTS, ModifiedBy, ModifiedTS, LotPrefix
            FROM dbo.MD_Line ml
            WHERE @S IS NULL
               OR LineID   LIKE '%'+@S+'%'
               OR LineName LIKE '%'+@S+'%'
            ORDER BY {LineOrder.RankSql("ml.LineID")}, LineID;
            """;
        using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.Add("@S", SqlDbType.NVarChar, 50).Value = (object?)search ?? DBNull.Value;
        using var r = cmd.ExecuteReader();
        var list = new List<LineRow>();
        while (r.Read())
            list.Add(new LineRow(
                (string)r["LineID"],
                r["LineName"]   as string,
                r["LineNameEn"] as string,
                r["PlantCode"]  as string,
                r["WCID"] as string,
                r["DailyCap"] is int dc ? dc : null,
                r["ShiftPattern"] as string,
                (bool)r["RfidEnabledFlag"],
                r["Status"]     as string,
                r["CreatedBy"]  as string,
                r["CreatedTS"]  as DateTime?,
                r["ModifiedBy"] as string,
                r["ModifiedTS"] as DateTime?,r["LotPrefix"] as string));
        return list;
    }

    public bool LineExists(string id)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(
            "SELECT 1 FROM dbo.MD_Line WHERE LineID=@I;", conn);
        cmd.Parameters.Add("@I", SqlDbType.VarChar, 20).Value = id;
        return cmd.ExecuteScalar() is not null;
    }

    // LOT PREFIX 는 LOT 을 발행하는 공정(사출·감싸기·도장)의 라인만 필수, 그 밖(재작업 등)은 받지 않는다(10-23, LotPrefixRules) — 없으면 52079
    static readonly string LotPrefixGuardSql = $"""
        DECLARE @Proc varchar(10) = (SELECT ProcessCode FROM dbo.MD_WorkCenter WHERE WCID = @WC);
        IF @Proc IS NULL OR @Proc NOT IN ({LotPrefixRules.LotProcessSqlList}) SET @Prefix = NULL;
        ELSE IF COALESCE(@Prefix, (SELECT NULLIF(RTRIM(LotPrefix), '') FROM dbo.MD_Line WHERE LineID = @ID)) IS NULL
            THROW 52079, 'LOT PREFIX is required for injection, wrapping and painting lines.', 1;
        """;

    // 접두어 @Old 가 이미 쓰였는가 — LOT 번호(4~5번째 글자)·채번 헤더·라인 재고 위치(BF- 자리표시 포함). 쓰인 접두어는 바꾸지 않는다(52080, 10-23)
    // 바꾸면 기존 LOT·라인 재고와 연결이 끊긴다. 라인 로케이션·WH_AREA 코드는 라인 등록 때 생기므로 기준에 넣지 않는다(사용자 결정)
    const string LotPrefixUsedSql = """
        (EXISTS (SELECT 1 FROM dbo.tbl_Lot WHERE LineID = @ID AND SUBSTRING(LotCode, 4, 2) = @Old)
         OR EXISTS (SELECT 1 FROM dbo.SYS_LotSeq WHERE SUBSTRING(Header, 4, 2) = @Old)
         OR EXISTS (SELECT 1 FROM dbo.WH_Inventory WHERE LocationNo = @Old))
        """;

    /// <summary>그 라인의 지금 접두어가 이미 쓰였으면 true — MD-001 수정 창이 입력칸을 잠근다(저장은 UpdateLine 이 52080 으로 다시 막는다).</summary>
    public bool LotPrefixInUse(string lineId)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand($"""
            DECLARE @Old varchar(2) = (SELECT NULLIF(RTRIM(LotPrefix), '') FROM dbo.MD_Line WHERE LineID = @ID);
            SELECT CASE WHEN @Old IS NOT NULL AND {LotPrefixUsedSql} THEN 1 ELSE 0 END;
            """, conn);
        cmd.Parameters.Add("@ID", SqlDbType.VarChar, 20).Value = lineId;
        return Convert.ToInt32(cmd.ExecuteScalar()) == 1;
    }

    public void InsertLine(
        string lineId, string? lineName, string? lineNameEn,
        string? plantCode, string? defaultWcId,
        int? dailyCap, string? shiftPattern,
        bool rfidEnabled, string? status, string createdBy, string? lotPrefix = null)
    {
        lotPrefix = NormalizeLinePrefix(lotPrefix);
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand($"""
            {LotPrefixGuardSql}
            IF @Prefix IS NOT NULL AND EXISTS(SELECT 1 FROM dbo.MD_Line WHERE LotPrefix=@Prefix)
                THROW 52078,'LOT PREFIX is already assigned to another line.',1;
            INSERT INTO dbo.MD_Line
              (LineID,LineName,LineNameEn,PlantCode,WCID,
               DailyCap,ShiftPattern,RfidEnabledFlag,Status,LotPrefix,
               CreatedBy,CreatedTS)
            VALUES
              (@ID,@Name,@NameEn,@Plant,@WC,
               @Cap,@Shift,@Rfid,@St,@Prefix,
               @By,SYSDATETIME());
            -- 라인 위치(MD-018 로케이션 마스터·로케이션 지도 라인 구역)를 같이 만든다.
            -- 기존 라인 규칙: ID = 접두어 + 01A1F1, 구역 = 접두어, 통로 A1·열 01·층 F1. 접두어 없는 라인(재작업)은 만들지 않는다.
            IF @Prefix IS NOT NULL AND NOT EXISTS(SELECT 1 FROM dbo.MD_Location WHERE LocationID = @Prefix + '01A1F1')
                INSERT INTO dbo.MD_Location
                  (LocationID,LocationName,WhCode,AreaCode,Aisle,Bay,Slot,LocationType,PlantCode,ActiveFlag,LocationLevel,LineID,CreatedBy)
                VALUES
                  (@Prefix + '01A1F1',@NameEn,'EOS',@Prefix,'A1','01','F1','LINE',@Plant,1,2,@ID,@By);
            -- 라인 구역 코드(지도의 라인 구역 목록)도 같이 만든다. 기존 라인은 WH_AREA_<접두어>, 순서 100, 상위 창고 EOS.
            IF @Prefix IS NOT NULL AND NOT EXISTS(SELECT 1 FROM dbo.MD_CodeItem WHERE CodeID = N'WH_AREA_' + @Prefix)
                INSERT INTO dbo.MD_CodeItem
                  (CodeID,GroupCode,CodeValue,CodeName,CodeNameEn,ParentCodeID,SortOrder,Attribute1,UseFlag,CreatedBy,CreatedTS)
                VALUES
                  (N'WH_AREA_' + @Prefix,N'WH_AREA',@Prefix,COALESCE(@NameEn,@Prefix),COALESCE(@NameEn,@Prefix),
                   (SELECT TOP 1 CodeID FROM dbo.MD_CodeItem WHERE GroupCode = N'WH_CODE' AND CodeValue = N'EOS'),
                   100,@Prefix,1,@By,SYSDATETIME());
            """, conn);
        cmd.Parameters.Add("@ID",    SqlDbType.VarChar,  20).Value = lineId;
        cmd.Parameters.Add("@Name",  SqlDbType.NVarChar, 50).Value = (object?)lineName    ?? DBNull.Value;
        cmd.Parameters.Add("@NameEn",SqlDbType.NVarChar, 50).Value = (object?)lineNameEn  ?? DBNull.Value;
        cmd.Parameters.Add("@Plant", SqlDbType.VarChar,  20).Value = (object?)plantCode   ?? DBNull.Value;
        cmd.Parameters.Add("@WC",    SqlDbType.VarChar,  20).Value = (object?)defaultWcId ?? DBNull.Value;
        cmd.Parameters.Add("@Cap",   SqlDbType.Int).Value          = (object?)dailyCap    ?? DBNull.Value;
        cmd.Parameters.Add("@Shift", SqlDbType.VarChar,  20).Value = (object?)shiftPattern ?? DBNull.Value;
        cmd.Parameters.Add("@Rfid",  SqlDbType.Bit).Value          = rfidEnabled;
        cmd.Parameters.Add("@St",    SqlDbType.VarChar,  10).Value = (object?)status      ?? DBNull.Value;
        cmd.Parameters.Add("@By",    SqlDbType.VarChar,  20).Value = createdBy;
        cmd.Parameters.Add("@Prefix",SqlDbType.VarChar,   2).Value = (object?)lotPrefix ?? DBNull.Value;
        cmd.ExecuteNonQuery();
    }

    public void UpdateLine(
        string lineId, string? lineName, string? lineNameEn,
        string? plantCode, string? defaultWcId,
        int? dailyCap, string? shiftPattern,
        bool rfidEnabled, string? status, string modifiedBy, string? lotPrefix = null)
    {
        lotPrefix = NormalizeLinePrefix(lotPrefix);
        using var conn = _factory.OpenConnection();
        using var tx = conn.BeginTransaction();
        using var cmd = new SqlCommand($"""
            DECLARE @Old varchar(2) = (SELECT NULLIF(RTRIM(LotPrefix), '') FROM dbo.MD_Line WITH (UPDLOCK, HOLDLOCK) WHERE LineID = @ID);
            {LotPrefixGuardSql}
            IF @Prefix IS NOT NULL AND EXISTS(SELECT 1 FROM dbo.MD_Line WHERE LotPrefix=@Prefix AND LineID<>@ID)
                THROW 52078,'LOT PREFIX is already assigned to another line.',1;
            IF @Prefix IS NOT NULL AND @Old IS NOT NULL AND @Prefix <> @Old AND {LotPrefixUsedSql}
                THROW 52080,'LOT PREFIX is already used by LOTs or line stock and cannot be changed.',1;
            UPDATE dbo.MD_Line SET
              LineName=@Name, LineNameEn=@NameEn,
              PlantCode=@Plant, WCID=@WC,
              DailyCap=@Cap, ShiftPattern=@Shift,
              RfidEnabledFlag=@Rfid, Status=@St,
              ModifiedBy=@By, ModifiedTS=SYSDATETIME()
            WHERE LineID=@ID;
            UPDATE A SET CodeName=@NameEn,CodeNameEn=@NameEn,ModifiedBy=@By,ModifiedTS=SYSDATETIME()
            FROM dbo.MD_CodeItem A JOIN dbo.MD_Line L ON L.LotPrefix=A.CodeValue
            WHERE L.LineID=@ID AND A.GroupCode='WH_AREA' AND A.ParentCodeID=(
                SELECT CodeID FROM dbo.MD_CodeItem WHERE GroupCode='WH_CODE' AND CodeValue='EOS') AND NULLIF(@NameEn,'') IS NOT NULL;
            UPDATE dbo.MD_Location SET LocationName=@NameEn,ModifiedBy=@By,ModifiedTS=SYSDATETIME()
            WHERE LineID=@ID AND NULLIF(LTRIM(RTRIM(@NameEn)),'') IS NOT NULL AND COALESCE(LocationName,'')<>@NameEn;
            UPDATE dbo.MD_Line SET LotPrefix=COALESCE(@Prefix,LotPrefix) WHERE LineID=@ID;
            """, conn, tx);
        cmd.Parameters.Add("@ID",    SqlDbType.VarChar,  20).Value = lineId;
        cmd.Parameters.Add("@Name",  SqlDbType.NVarChar, 50).Value = (object?)lineName    ?? DBNull.Value;
        cmd.Parameters.Add("@NameEn",SqlDbType.NVarChar, 50).Value = (object?)lineNameEn  ?? DBNull.Value;
        cmd.Parameters.Add("@Plant", SqlDbType.VarChar,  20).Value = (object?)plantCode   ?? DBNull.Value;
        cmd.Parameters.Add("@WC",    SqlDbType.VarChar,  20).Value = (object?)defaultWcId ?? DBNull.Value;
        cmd.Parameters.Add("@Cap",   SqlDbType.Int).Value          = (object?)dailyCap    ?? DBNull.Value;
        cmd.Parameters.Add("@Shift", SqlDbType.VarChar,  20).Value = (object?)shiftPattern ?? DBNull.Value;
        cmd.Parameters.Add("@Rfid",  SqlDbType.Bit).Value          = rfidEnabled;
        cmd.Parameters.Add("@St",    SqlDbType.VarChar,  10).Value = (object?)status      ?? DBNull.Value;
        cmd.Parameters.Add("@By",    SqlDbType.VarChar, 20).Value = modifiedBy;
        cmd.Parameters.Add("@Prefix",SqlDbType.VarChar,  2).Value = (object?)lotPrefix ?? DBNull.Value;
        cmd.ExecuteNonQuery();
        tx.Commit();
    }

    private static string? NormalizeLinePrefix(string? prefix)
    {
        if (prefix is null) return null;
        prefix = prefix.Trim().ToUpperInvariant();
        if (prefix.Length != 2 || prefix.Any(c => !char.IsAsciiLetterOrDigit(c)))
            throw new ArgumentException("LOT PREFIX must contain exactly 2 letters or digits.", nameof(prefix));
        return prefix;
    }

    // 사용처 = 마스터(스테이션·설비·책임자·시간 패턴·APS 라인 설정·금형 라인·오븐·RFID·사출 조건·작업장 기본 라인)
    // + 계획·생산(작업지시 헤더·단계·라인 스케줄·LOT). 실적·비가동·OEE·세션 같은 이력은 LOT·WO 가 대신 막는다
    const string LineUsageSql = """
        IF NOT EXISTS (SELECT 1 FROM dbo.MD_Line WITH (UPDLOCK, HOLDLOCK) WHERE LineID = @K) RETURN;
        INSERT @r SELECT 'STATION',    StationCode FROM dbo.MD_Station         WHERE LineID = @K;
        -- 라인 등록 때 자동으로 만든 빈 라인 위치(LINE)는 사용처가 아니다. 재고·하위 위치·품번이 있는 위치만 막는다.
        INSERT @r SELECT 'LOCATION', L.LocationID FROM dbo.MD_Location L WHERE L.LineID = @K
            AND (L.LocationType IS NULL OR L.LocationType <> 'LINE' OR L.PartNo IS NOT NULL
                 OR EXISTS(SELECT 1 FROM dbo.WH_Inventory i WHERE i.LocationNo = L.LocationID)
                 OR EXISTS(SELECT 1 FROM dbo.MD_Location c WHERE c.ParentLocationID = L.LocationID));
        INSERT @r SELECT 'EQUIP',      EquipID     FROM dbo.MD_Equipment       WHERE LineID = @K;
        INSERT @r SELECT 'SUPERVISOR', EmployeeNo  FROM dbo.MD_LineSupervisor  WHERE LineID = @K;
        INSERT @r SELECT 'PATTERN',    PatternID   FROM dbo.MD_LineTimePattern WHERE LineID = @K;
        INSERT @r SELECT 'APSLINE',    LineID      FROM dbo.MD_ApsLineStage    WHERE LineID = @K;
        INSERT @r SELECT DISTINCT 'MOLD', MoldID   FROM dbo.MD_MoldLine        WHERE LineCode = @K;
        INSERT @r SELECT 'OVEN',       OvenID      FROM dbo.MD_Oven            WHERE LineID = @K;
        INSERT @r SELECT 'RFID',       ReaderID    FROM dbo.MD_RfidReader      WHERE LineID = @K;
        INSERT @r SELECT 'INJCOND',    ISNULL(ItemCode, CAST(CondItemID AS varchar(20))) FROM dbo.MD_InjCondItem WHERE LineID = @K;
        INSERT @r SELECT 'WCDEFAULT',  WCID        FROM dbo.MD_WorkCenter      WHERE DefaultLineID = @K;
        INSERT @r SELECT 'WO', WoNumber FROM dbo.PP_WorkOrder WHERE LineID = @K
            UNION SELECT 'WO', w.WoNumber FROM dbo.PP_WorkOrderRouting s JOIN dbo.PP_WorkOrder w ON w.WoID = s.WoID WHERE s.LineID = @K;
        INSERT @r SELECT DISTINCT 'SCHEDULE',  CONVERT(varchar(10), ScheduleDate, 23) FROM dbo.PP_LineSchedule WHERE LineID = @K;
        INSERT @r SELECT 'LOT', ISNULL(LotCode, CAST(LotID AS varchar(20))) FROM dbo.tbl_Lot WHERE LineID = @K;
        """;

    public List<UsageRef> LineUsages(string lineId) => UsagesOf(LineUsageSql, lineId);

    /// <summary>사용처가 없을 때만 지우고 빈 목록, 있으면 지우지 않고 그 목록.</summary>
    public List<UsageRef> DeleteLine(string lineId)
        => DeleteIfUnused(LineUsageSql, """
            DELETE L FROM dbo.MD_Location L WHERE L.LineID = @K AND L.LocationType = 'LINE' AND L.PartNo IS NULL
                AND NOT EXISTS(SELECT 1 FROM dbo.WH_Inventory i WHERE i.LocationNo = L.LocationID)
                AND NOT EXISTS(SELECT 1 FROM dbo.MD_Location c WHERE c.ParentLocationID = L.LocationID);
            DELETE CI FROM dbo.MD_CodeItem CI JOIN dbo.MD_Line M ON M.LotPrefix = CI.CodeValue
            WHERE M.LineID = @K AND CI.GroupCode = N'WH_AREA' AND NOT EXISTS(SELECT 1 FROM dbo.MD_Location X WHERE X.AreaCode = CI.CodeValue);
            DELETE dbo.MD_Line WHERE LineID = @K;
            """, lineId);

    // ── MD_DefectCode ────────────────────────────────────────────────
    public record DefectCodeRow(
        string DefectCode, string? DefectName, string? DefectNameEn,
        string? ProcessCode, string? DefectCategory, string? SeverityLevel,
        string? DispositionDefault, string? DefaultCauseCode,
        bool ParetoFlag, bool ActiveFlag,
        string? CreatedBy, DateTime? CreatedTS, string? ModifiedBy, DateTime? ModifiedTS);

    public List<DefectCodeRow> ListDefectCodes()
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(
            "SELECT DefectCode,DefectName,DefectNameEn,ProcessCode,DefectCategory," +
            "SeverityLevel,DispositionDefault,DefaultCauseCode,ISNULL(ParetoFlag,0)," +
            "ISNULL(ActiveFlag,1) AS ActiveFlag,CreatedBy,CreatedTS,ModifiedBy,ModifiedTS " +
            "FROM dbo.MD_DefectCode ORDER BY DefectCode;", conn);
        using var rdr = cmd.ExecuteReader();
        var list = new List<DefectCodeRow>();
        while (rdr.Read())
            list.Add(new DefectCodeRow(
                rdr.GetString(0),
                rdr.IsDBNull(1)  ? null : rdr.GetString(1),
                rdr.IsDBNull(2)  ? null : rdr.GetString(2),
                rdr.IsDBNull(3)  ? null : rdr.GetString(3),
                rdr.IsDBNull(4)  ? null : rdr.GetString(4),
                rdr.IsDBNull(5)  ? null : rdr.GetString(5),
                rdr.IsDBNull(6)  ? null : rdr.GetString(6),
                rdr.IsDBNull(7)  ? null : rdr.GetString(7),
                rdr.GetBoolean(8),
                rdr.GetBoolean(9),
                rdr.IsDBNull(10) ? null : rdr.GetString(10),
                rdr.IsDBNull(11) ? null : rdr.GetDateTime(11),
                rdr.IsDBNull(12) ? null : rdr.GetString(12),
                rdr.IsDBNull(13) ? null : rdr.GetDateTime(13)));
        return list;
    }

    public bool DefectCodeExists(string code)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(
            "SELECT 1 FROM dbo.MD_DefectCode WHERE DefectCode=@C;", conn);
        cmd.Parameters.Add("@C", SqlDbType.VarChar, 16).Value = code;
        return cmd.ExecuteScalar() is not null;
    }

    public void InsertDefectCode(
        string code, string? name, string? nameEn,
        string? processCode, string? category, string? severity,
        string? disposition, string? causeCode, bool paretoFlag,
        bool activeFlag, string createdBy)
    {
        Exec("INSERT INTO dbo.MD_DefectCode" +
            "(DefectCode,DefectName,DefectNameEn,ProcessCode,DefectCategory," +
            "SeverityLevel,DispositionDefault,DefaultCauseCode,ParetoFlag,ActiveFlag,CreatedBy)" +
            " VALUES(@C,@N,@NE,@PC,@CAT,@SEV,@DIS,@CC,@PF,@AF,@CB);",
            ("@C",   "MD_DefectCode.DefectCode",         code),
            ("@N",   "MD_DefectCode.DefectName",         name),
            ("@NE",  "MD_DefectCode.DefectNameEn",       nameEn),
            ("@PC",  "MD_DefectCode.ProcessCode",        processCode),
            ("@CAT", "MD_DefectCode.DefectCategory",     category),
            ("@SEV", "MD_DefectCode.SeverityLevel",      severity),
            ("@DIS", "MD_DefectCode.DispositionDefault", disposition),
            ("@CC",  "MD_DefectCode.DefaultCauseCode",   causeCode),
            ("@PF",  "MD_DefectCode.ParetoFlag",         paretoFlag),
            ("@AF",  "MD_DefectCode.ActiveFlag",         activeFlag),
            ("@CB",  "MD_DefectCode.CreatedBy",          createdBy));
    }

    public void UpdateDefectCode(
        string code, string? name, string? nameEn,
        string? processCode, string? category, string? severity,
        string? disposition, string? causeCode, bool paretoFlag,
        bool activeFlag, string modifiedBy)
    {
        Exec("UPDATE dbo.MD_DefectCode SET " +
            "DefectName=@N,DefectNameEn=@NE,ProcessCode=@PC,DefectCategory=@CAT," +
            "SeverityLevel=@SEV,DispositionDefault=@DIS,DefaultCauseCode=@CC," +
            "ParetoFlag=@PF,ActiveFlag=@AF,ModifiedTS=SYSDATETIME(),ModifiedBy=@MB " +
            "WHERE DefectCode=@C;",
            ("@C",   "MD_DefectCode.DefectCode",         code),
            ("@N",   "MD_DefectCode.DefectName",         name),
            ("@NE",  "MD_DefectCode.DefectNameEn",       nameEn),
            ("@PC",  "MD_DefectCode.ProcessCode",        processCode),
            ("@CAT", "MD_DefectCode.DefectCategory",     category),
            ("@SEV", "MD_DefectCode.SeverityLevel",      severity),
            ("@DIS", "MD_DefectCode.DispositionDefault", disposition),
            ("@CC",  "MD_DefectCode.DefaultCauseCode",   causeCode),
            ("@PF",  "MD_DefectCode.ParetoFlag",         paretoFlag),
            ("@AF",  "MD_DefectCode.ActiveFlag",         activeFlag),
            ("@MB",  "MD_DefectCode.ModifiedBy",         modifiedBy));
    }

    const string DefectCodeUsageSql = """
        IF NOT EXISTS (SELECT 1 FROM dbo.MD_DefectCode WITH (UPDLOCK, HOLDLOCK) WHERE DefectCode = @K) RETURN;
        INSERT @r SELECT 'DEFECT', ISNULL(l.LotCode, CAST(d.DefectID AS varchar(20)))
            FROM dbo.PR_DefectDetail d LEFT JOIN dbo.tbl_Lot l ON l.LotID = d.LotID WHERE d.DefectCode = @K;
        """;

    public List<UsageRef> DefectCodeUsages(string code) => UsagesOf(DefectCodeUsageSql, code, 16);

    /// <summary>불량 기록(PR_DefectDetail)이 쓰는 불량코드는 지우지 않고 그 목록을 돌려준다.</summary>
    public List<UsageRef> DeleteDefectCode(string code)
        => DeleteIfUnused(DefectCodeUsageSql, "DELETE dbo.MD_DefectCode WHERE DefectCode = @K;", code, keyLength: 16);

    // ── MD_DefectCause ───────────────────────────────────────────────
    public record DefectCauseRow(
        string CauseCode, string? CauseName, string? CauseNameEn, string? CauseCategory,
        string? ParentCauseCode, string? ProcessCode,
        bool RootCauseFlag, string? CorrectiveGuide, string? ResponsibleDept,
        int? SortOrder, bool ActiveFlag,
        string? CreatedBy, DateTime? CreatedTS, string? ModifiedBy, DateTime? ModifiedTS);

    public List<DefectCauseRow> ListDefectCauses()
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(
            "SELECT CauseCode,CauseName,CauseNameEn,CauseCategory,ParentCauseCode,ProcessCode," +
            "ISNULL(RootCauseFlag,0),CorrectiveGuide,ResponsibleDept,SortOrder," +
            "ISNULL(ActiveFlag,1) AS ActiveFlag,CreatedBy,CreatedTS,ModifiedBy,ModifiedTS " +
            "FROM dbo.MD_DefectCause ORDER BY ISNULL(SortOrder,9999),CauseCode;", conn);
        using var rdr = cmd.ExecuteReader();
        var list = new List<DefectCauseRow>();
        while (rdr.Read())
            list.Add(new DefectCauseRow(
                rdr.GetString(0),
                rdr.IsDBNull(1)  ? null : rdr.GetString(1),
                rdr.IsDBNull(2)  ? null : rdr.GetString(2),
                rdr.IsDBNull(3)  ? null : rdr.GetString(3),
                rdr.IsDBNull(4)  ? null : rdr.GetString(4),
                rdr.IsDBNull(5)  ? null : rdr.GetString(5),
                rdr.GetBoolean(6),
                rdr.IsDBNull(7)  ? null : rdr.GetString(7),
                rdr.IsDBNull(8)  ? null : rdr.GetString(8),
                rdr.IsDBNull(9)  ? null : rdr.GetInt32(9),
                rdr.GetBoolean(10),
                rdr.IsDBNull(11) ? null : rdr.GetString(11),
                rdr.IsDBNull(12) ? null : rdr.GetDateTime(12),
                rdr.IsDBNull(13) ? null : rdr.GetString(13),
                rdr.IsDBNull(14) ? null : rdr.GetDateTime(14)));
        return list;
    }

    public bool DefectCauseExists(string code)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(
            "SELECT 1 FROM dbo.MD_DefectCause WHERE CauseCode=@C;", conn);
        cmd.Parameters.Add("@C", SqlDbType.VarChar, 16).Value = code;
        return cmd.ExecuteScalar() is not null;
    }

    public void InsertDefectCause(
        string code, string? name, string? nameEn, string? category,
        string? parentCode, string? processCode,
        bool rootCauseFlag, string? correctiveGuide, string? responsibleDept,
        int? sortOrder, bool activeFlag, string createdBy)
    {
        Exec("INSERT INTO dbo.MD_DefectCause" +
            "(CauseCode,CauseName,CauseNameEn,CauseCategory,ParentCauseCode,ProcessCode," +
            "RootCauseFlag,CorrectiveGuide,ResponsibleDept,SortOrder,ActiveFlag,CreatedBy)" +
            " VALUES(@C,@N,@NE,@CAT,@PC2,@PC,@RF,@CG,@RD,@SO,@AF,@CB);",
            ("@C",   "MD_DefectCause.CauseCode",       code),
            ("@N",   "MD_DefectCause.CauseName",       name),
            ("@NE",  "MD_DefectCause.CauseNameEn",     nameEn),
            ("@CAT", "MD_DefectCause.CauseCategory",   category),
            ("@PC2", "MD_DefectCause.ParentCauseCode", parentCode),
            ("@PC",  "MD_DefectCause.ProcessCode",     processCode),
            ("@RF",  "MD_DefectCause.RootCauseFlag",   rootCauseFlag),
            ("@CG",  "MD_DefectCause.CorrectiveGuide", correctiveGuide),
            ("@RD",  "MD_DefectCause.ResponsibleDept", responsibleDept),
            ("@SO",  "MD_DefectCause.SortOrder",       sortOrder),
            ("@AF",  "MD_DefectCause.ActiveFlag",      activeFlag),
            ("@CB",  "MD_DefectCause.CreatedBy",       createdBy));
    }

    public void UpdateDefectCause(
        string code, string? name, string? nameEn, string? category,
        string? parentCode, string? processCode,
        bool rootCauseFlag, string? correctiveGuide, string? responsibleDept,
        int? sortOrder, bool activeFlag, string modifiedBy)
    {
        Exec("UPDATE dbo.MD_DefectCause SET " +
            "CauseName=@N,CauseNameEn=@NE,CauseCategory=@CAT,ParentCauseCode=@PC2,ProcessCode=@PC," +
            "RootCauseFlag=@RF,CorrectiveGuide=@CG,ResponsibleDept=@RD," +
            "SortOrder=@SO,ActiveFlag=@AF,ModifiedTS=SYSDATETIME(),ModifiedBy=@MB " +
            "WHERE CauseCode=@C;",
            ("@C",   "MD_DefectCause.CauseCode",       code),
            ("@N",   "MD_DefectCause.CauseName",       name),
            ("@NE",  "MD_DefectCause.CauseNameEn",     nameEn),
            ("@CAT", "MD_DefectCause.CauseCategory",   category),
            ("@PC2", "MD_DefectCause.ParentCauseCode", parentCode),
            ("@PC",  "MD_DefectCause.ProcessCode",     processCode),
            ("@RF",  "MD_DefectCause.RootCauseFlag",   rootCauseFlag),
            ("@CG",  "MD_DefectCause.CorrectiveGuide", correctiveGuide),
            ("@RD",  "MD_DefectCause.ResponsibleDept", responsibleDept),
            ("@SO",  "MD_DefectCause.SortOrder",       sortOrder),
            ("@AF",  "MD_DefectCause.ActiveFlag",      activeFlag),
            ("@MB",  "MD_DefectCause.ModifiedBy",      modifiedBy));
    }

    const string DefectCauseUsageSql = """
        IF NOT EXISTS (SELECT 1 FROM dbo.MD_DefectCause WITH (UPDLOCK, HOLDLOCK) WHERE CauseCode = @K) RETURN;
        INSERT @r SELECT 'DEFECTCODE', DefectCode FROM dbo.MD_DefectCode WHERE DefaultCauseCode = @K;
        INSERT @r SELECT 'DEFECT', ISNULL(l.LotCode, CAST(d.DefectID AS varchar(20)))
            FROM dbo.PR_DefectDetail d LEFT JOIN dbo.tbl_Lot l ON l.LotID = d.LotID WHERE d.CauseCode = @K;
        """;

    public List<UsageRef> DefectCauseUsages(string code) => UsagesOf(DefectCauseUsageSql, code, 16);

    /// <summary>불량코드의 기본 원인이거나 불량 기록(재작업 판정)이 쓰는 원인은 지우지 않고 그 목록을 돌려준다.</summary>
    public List<UsageRef> DeleteDefectCause(string code)
        => DeleteIfUnused(DefectCauseUsageSql, "DELETE dbo.MD_DefectCause WHERE CauseCode = @K;", code, keyLength: 16);

    // ── MD_Equipment ─────────────────────────────────────────────────
    // EquipType = 공통코드 EQUIP_TYPE(INJ 사출·WRAP 감싸기·PNT 도장). Tonnage(MD_Mold.Tonnage 와 같은 int)는 사출 설비만 가진다.
    public const string EquipTypeInjection = "INJ";

    /// <summary>사출(INJ)이 아닌 설비는 톤수를 비운다 — 저장 직전에 적용.</summary>
    public static int? NormalizeEquipTonnage(string? equipType, int? tonnage)
        => string.Equals(equipType?.Trim(), EquipTypeInjection, StringComparison.OrdinalIgnoreCase) ? tonnage : null;

    /// <summary>설비 유형과 라인 공정이 맞지 않는다(예: 사출 설비를 감싸기 라인에 붙임).</summary>
    public sealed class EquipmentLineMismatchException(string equipType, string lineId)
        : InvalidOperationException($"Equipment type {equipType} cannot be placed on line {lineId}.")
    {
        public string EquipType { get; } = equipType;
        public string LineId { get; } = lineId;
    }

    // 라인이 있으면 그 라인의 작업장 공정이 설비 유형과 맞는지 확인한다. 라인이나 유형이 비면 검사하지 않는다.
    void EnsureLineFitsEquipType(string? equipType, string? lineId)
    {
        if (string.IsNullOrWhiteSpace(lineId) || EquipmentLineRules.ProcessFor(equipType) is null) return;
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand("""
            SELECT wc.ProcessCode FROM dbo.MD_Line L LEFT JOIN dbo.MD_WorkCenter wc ON wc.WCID = L.WCID
            WHERE L.LineID = @L;
            """, conn);
        cmd.Parameters.Add("@L", SqlDbType.VarChar, 20).Value = lineId.Trim();
        var process = cmd.ExecuteScalar() as string;
        if (!EquipmentLineRules.Allows(equipType, process))
            throw new EquipmentLineMismatchException(equipType!.Trim().ToUpperInvariant(), lineId.Trim());
    }

    public record EquipmentRow(
        string EquipID, string? EquipName, string? EquipType,
        string? LineID, string? WCID, string? MakerModel,
        DateOnly? InstallDate, decimal? TheoreticalCycle, decimal? TargetOEE, int? Tonnage,
        string? PlcAddress, string? Status, bool ActiveFlag,
        string? CreatedBy, DateTime? CreatedTS, string? ModifiedBy, DateTime? ModifiedTS);

    public List<EquipmentRow> ListEquipments()
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(
            "SELECT EquipID,EquipName,EquipType,LineID,WCID,MakerModel," +
            "InstallDate,TheoreticalCycle,TargetOEE,PlcAddress,Status," +
            "ISNULL(ActiveFlag,1),CreatedBy,CreatedTS,ModifiedBy,ModifiedTS,Tonnage " +
            "FROM dbo.MD_Equipment ORDER BY EquipID;", conn);
        using var rdr = cmd.ExecuteReader();
        var list = new List<EquipmentRow>();
        while (rdr.Read())
            list.Add(new EquipmentRow(
                rdr.GetString(0),
                rdr.IsDBNull(1)  ? null : rdr.GetString(1),
                rdr.IsDBNull(2)  ? null : rdr.GetString(2),
                rdr.IsDBNull(3)  ? null : rdr.GetString(3),
                rdr.IsDBNull(4)  ? null : rdr.GetString(4),
                rdr.IsDBNull(5)  ? null : rdr.GetString(5),
                rdr.IsDBNull(6)  ? null : DateOnly.FromDateTime(rdr.GetDateTime(6)),
                rdr.IsDBNull(7)  ? null : rdr.GetDecimal(7),
                rdr.IsDBNull(8)  ? null : rdr.GetDecimal(8),
                rdr.IsDBNull(16) ? null : rdr.GetInt32(16),
                rdr.IsDBNull(9)  ? null : rdr.GetString(9),
                rdr.IsDBNull(10) ? null : rdr.GetString(10),
                rdr.GetBoolean(11),
                rdr.IsDBNull(12) ? null : rdr.GetString(12),
                rdr.IsDBNull(13) ? null : rdr.GetDateTime(13),
                rdr.IsDBNull(14) ? null : rdr.GetString(14),
                rdr.IsDBNull(15) ? null : rdr.GetDateTime(15)));
        return list;
    }

    public bool EquipmentExists(string id)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(
            "SELECT 1 FROM dbo.MD_Equipment WHERE EquipID=@I;", conn);
        cmd.Parameters.Add("@I", SqlDbType.VarChar, 20).Value = id;
        return cmd.ExecuteScalar() is not null;
    }

    public void InsertEquipment(
        string equipId, string? name, string? type,
        string? lineId, string? wcid, string? makerModel,
        DateOnly? installDate, decimal? theoreticalCycle, decimal? targetOee, int? tonnage,
        string? plcAddress, string? status, bool activeFlag, string createdBy)
    {
        EnsureLineFitsEquipType(type, lineId);
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(
            "INSERT INTO dbo.MD_Equipment" +
            "(EquipID,EquipName,EquipType,LineID,WCID,MakerModel," +
            "InstallDate,TheoreticalCycle,TargetOEE,Tonnage,PlcAddress,Status,ActiveFlag,CreatedBy)" +
            " VALUES(@I,@N,@T,@L,@W,@M,@ID,@TC,@OEE,@TON,@PLC,@ST,@AF,@CB);", conn);
        cmd.Parameters.Add("@I",   SqlDbType.VarChar,   20).Value = equipId;
        cmd.Parameters.Add("@N",   SqlDbType.NVarChar,  50).Value = (object?)name          ?? DBNull.Value;
        cmd.Parameters.Add("@T",   SqlDbType.VarChar,   16).Value = (object?)type           ?? DBNull.Value;
        cmd.Parameters.Add("@L",   SqlDbType.VarChar,   20).Value = (object?)lineId         ?? DBNull.Value;
        cmd.Parameters.Add("@W",   SqlDbType.VarChar,   20).Value = (object?)wcid           ?? DBNull.Value;
        cmd.Parameters.Add("@M",   SqlDbType.NVarChar,  60).Value = (object?)makerModel     ?? DBNull.Value;
        cmd.Parameters.Add("@ID",  SqlDbType.Date).Value          = installDate.HasValue ? (object)installDate.Value.ToDateTime(TimeOnly.MinValue) : DBNull.Value;
        cmd.Parameters.Add("@TC",  SqlDbType.Decimal).Value       = (object?)theoreticalCycle ?? DBNull.Value;
        cmd.Parameters["@TC"].Precision = 8; cmd.Parameters["@TC"].Scale = 2;
        cmd.Parameters.Add("@OEE", SqlDbType.Decimal).Value       = (object?)targetOee      ?? DBNull.Value;
        cmd.Parameters["@OEE"].Precision = 5; cmd.Parameters["@OEE"].Scale = 2;
        cmd.Parameters.Add("@TON", SqlDbType.Int).Value            = (object?)NormalizeEquipTonnage(type, tonnage) ?? DBNull.Value;
        cmd.Parameters.Add("@PLC", SqlDbType.VarChar,   40).Value = (object?)plcAddress     ?? DBNull.Value;
        cmd.Parameters.Add("@ST",  SqlDbType.VarChar,    8).Value = (object?)status         ?? DBNull.Value;
        cmd.Parameters.Add("@AF",  SqlDbType.Bit).Value           = activeFlag;
        cmd.Parameters.Add("@CB",  SqlDbType.VarChar,   20).Value = createdBy;
        cmd.ExecuteNonQuery();
    }

    public void UpdateEquipment(
        string equipId, string? name, string? type,
        string? lineId, string? wcid, string? makerModel,
        DateOnly? installDate, decimal? theoreticalCycle, decimal? targetOee, int? tonnage,
        string? plcAddress, string? status, bool activeFlag, string modifiedBy)
    {
        EnsureLineFitsEquipType(type, lineId);
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(
            "UPDATE dbo.MD_Equipment SET " +
            "EquipName=@N,EquipType=@T,LineID=@L,WCID=@W,MakerModel=@M," +
            "InstallDate=@ID,TheoreticalCycle=@TC,TargetOEE=@OEE,Tonnage=@TON," +
            "PlcAddress=@PLC,Status=@ST,ActiveFlag=@AF," +
            "ModifiedTS=SYSDATETIME(),ModifiedBy=@MB " +
            "WHERE EquipID=@I;", conn);
        cmd.Parameters.Add("@I",   SqlDbType.VarChar,   20).Value = equipId;
        cmd.Parameters.Add("@N",   SqlDbType.NVarChar,  50).Value = (object?)name          ?? DBNull.Value;
        cmd.Parameters.Add("@T",   SqlDbType.VarChar,   16).Value = (object?)type           ?? DBNull.Value;
        cmd.Parameters.Add("@L",   SqlDbType.VarChar,   20).Value = (object?)lineId         ?? DBNull.Value;
        cmd.Parameters.Add("@W",   SqlDbType.VarChar,   20).Value = (object?)wcid           ?? DBNull.Value;
        cmd.Parameters.Add("@M",   SqlDbType.NVarChar,  60).Value = (object?)makerModel     ?? DBNull.Value;
        cmd.Parameters.Add("@ID",  SqlDbType.Date).Value          = installDate.HasValue ? (object)installDate.Value.ToDateTime(TimeOnly.MinValue) : DBNull.Value;
        cmd.Parameters.Add("@TC",  SqlDbType.Decimal).Value       = (object?)theoreticalCycle ?? DBNull.Value;
        cmd.Parameters["@TC"].Precision = 8; cmd.Parameters["@TC"].Scale = 2;
        cmd.Parameters.Add("@OEE", SqlDbType.Decimal).Value       = (object?)targetOee      ?? DBNull.Value;
        cmd.Parameters["@OEE"].Precision = 5; cmd.Parameters["@OEE"].Scale = 2;
        cmd.Parameters.Add("@TON", SqlDbType.Int).Value            = (object?)NormalizeEquipTonnage(type, tonnage) ?? DBNull.Value;
        cmd.Parameters.Add("@PLC", SqlDbType.VarChar,   40).Value = (object?)plcAddress     ?? DBNull.Value;
        cmd.Parameters.Add("@ST",  SqlDbType.VarChar,    8).Value = (object?)status         ?? DBNull.Value;
        cmd.Parameters.Add("@AF",  SqlDbType.Bit).Value           = activeFlag;
        cmd.Parameters.Add("@MB",  SqlDbType.VarChar,   20).Value = modifiedBy;
        cmd.ExecuteNonQuery();
    }

    // 사용처 = MNT-001 설비 카드·PM 일정·보전 작업지시·고장·장착 금형·생산 LOT(사출·IMG). OEE·상태 로그·안돈 같은 이력은 보지 않는다
    const string EquipmentUsageSql = """
        IF NOT EXISTS (SELECT 1 FROM dbo.MD_Equipment WITH (UPDLOCK, HOLDLOCK) WHERE EquipID = @K) RETURN;
        INSERT @r SELECT 'CARD',    EquipID FROM dbo.MNT_EquipmentStatus WHERE EquipID = @K;
        INSERT @r SELECT 'PM',      ISNULL(PMPlanNumber, CAST(PMScheduleID AS varchar(20))) FROM dbo.MNT_PMSchedule WHERE EquipID = @K;
        INSERT @r SELECT 'MWO',     ISNULL(WoNumber, CAST(WorkOrderID AS varchar(20)))     FROM dbo.MNT_WorkOrder WHERE EquipID = @K;
        INSERT @r SELECT 'FAILURE', ISNULL(FailureNumber, CAST(FailureID AS varchar(20)))  FROM dbo.MNT_FailureRegister WHERE EquipID = @K;
        INSERT @r SELECT DISTINCT 'MOLD', MoldID FROM dbo.MNT_MoldShotCount WHERE MountedEquipID = @K;
        INSERT @r SELECT 'LOT', ISNULL(l.LotCode, CAST(p.LotID AS varchar(20))) FROM dbo.PR_InjLot p LEFT JOIN dbo.tbl_Lot l ON l.LotID = p.LotID WHERE p.EquipID = @K
            UNION ALL SELECT 'LOT', ISNULL(l.LotCode, CAST(p.LotID AS varchar(20))) FROM dbo.PR_ImgLot p LEFT JOIN dbo.tbl_Lot l ON l.LotID = p.LotID WHERE p.EquipID = @K
            UNION ALL SELECT 'LOT', ISNULL(l.LotCode, CAST(p.LotID AS varchar(20))) FROM dbo.PR_PntLot p LEFT JOIN dbo.tbl_Lot l ON l.LotID = p.LotID WHERE p.EquipID = @K;
        """;

    public List<UsageRef> EquipmentUsages(string equipId) => UsagesOf(EquipmentUsageSql, equipId);

    /// <summary>사용처가 없을 때만 지우고 빈 목록, 있으면 지우지 않고 그 목록.</summary>
    public List<UsageRef> DeleteEquipment(string equipId)
        => DeleteIfUnused(EquipmentUsageSql, "DELETE dbo.MD_Equipment WHERE EquipID = @K;", equipId);

    // ── MD_Oven ──────────────────────────────────────────────────────
    public record OvenRow(
        string OvenID, string? OvenName, string? LineID,
        int? ZoneCount, int? TargetTemp, int? Tolerance, int? DwellSec,
        decimal? ConveyorSpeed, decimal? MaxLoadKg, string? Status,
        string? CreatedBy, DateTime? CreatedTS, string? ModifiedBy, DateTime? ModifiedTS);

    public List<OvenRow> ListOvens()
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(
            "SELECT OvenID,OvenName,LineID,ZoneCount,TargetTemp,Tolerance,DwellSec," +
            "ConveyorSpeed,MaxLoadKg,Status,CreatedBy,CreatedTS,ModifiedBy,ModifiedTS " +
            "FROM dbo.MD_Oven ORDER BY OvenID;", conn);
        using var rdr = cmd.ExecuteReader();
        var list = new List<OvenRow>();
        while (rdr.Read())
            list.Add(new OvenRow(
                rdr.GetString(0),
                rdr.IsDBNull(1)  ? null : rdr.GetString(1),
                rdr.IsDBNull(2)  ? null : rdr.GetString(2),
                rdr.IsDBNull(3)  ? null : rdr.GetInt32(3),
                rdr.IsDBNull(4)  ? null : rdr.GetInt32(4),
                rdr.IsDBNull(5)  ? null : rdr.GetInt32(5),
                rdr.IsDBNull(6)  ? null : rdr.GetInt32(6),
                rdr.IsDBNull(7)  ? null : rdr.GetDecimal(7),
                rdr.IsDBNull(8)  ? null : rdr.GetDecimal(8),
                rdr.IsDBNull(9)  ? null : rdr.GetString(9),
                rdr.IsDBNull(10) ? null : rdr.GetString(10),
                rdr.IsDBNull(11) ? null : rdr.GetDateTime(11),
                rdr.IsDBNull(12) ? null : rdr.GetString(12),
                rdr.IsDBNull(13) ? null : rdr.GetDateTime(13)));
        return list;
    }

    public bool OvenExists(string id)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(
            "SELECT 1 FROM dbo.MD_Oven WHERE OvenID=@I;", conn);
        cmd.Parameters.Add("@I", SqlDbType.VarChar, 20).Value = id;
        return cmd.ExecuteScalar() is not null;
    }

    public void InsertOven(
        string ovenId, string? name, string? lineId,
        int? zoneCount, int? targetTemp, int? tolerance, int? dwellSec,
        decimal? conveyorSpeed, decimal? maxLoadKg, string? status, string createdBy)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(
            "INSERT INTO dbo.MD_Oven" +
            "(OvenID,OvenName,LineID,ZoneCount,TargetTemp,Tolerance,DwellSec," +
            "ConveyorSpeed,MaxLoadKg,Status,CreatedBy)" +
            " VALUES(@I,@N,@L,@ZC,@TT,@TOL,@DS,@CS,@ML,@ST,@CB);", conn);
        cmd.Parameters.Add("@I",   SqlDbType.VarChar,  20).Value = ovenId;
        cmd.Parameters.Add("@N",   SqlDbType.NVarChar, 50).Value = (object?)name         ?? DBNull.Value;
        cmd.Parameters.Add("@L",   SqlDbType.VarChar,  20).Value = (object?)lineId        ?? DBNull.Value;
        cmd.Parameters.Add("@ZC",  SqlDbType.Int).Value          = (object?)zoneCount     ?? DBNull.Value;
        cmd.Parameters.Add("@TT",  SqlDbType.Int).Value          = (object?)targetTemp    ?? DBNull.Value;
        cmd.Parameters.Add("@TOL", SqlDbType.Int).Value          = (object?)tolerance     ?? DBNull.Value;
        cmd.Parameters.Add("@DS",  SqlDbType.Int).Value          = (object?)dwellSec      ?? DBNull.Value;
        cmd.Parameters.Add("@CS",  SqlDbType.Decimal).Value      = (object?)conveyorSpeed ?? DBNull.Value;
        cmd.Parameters["@CS"].Precision = 6; cmd.Parameters["@CS"].Scale = 2;
        cmd.Parameters.Add("@ML",  SqlDbType.Decimal).Value      = (object?)maxLoadKg     ?? DBNull.Value;
        cmd.Parameters["@ML"].Precision = 8; cmd.Parameters["@ML"].Scale = 1;
        cmd.Parameters.Add("@ST",  SqlDbType.VarChar,   8).Value = (object?)status        ?? DBNull.Value;
        cmd.Parameters.Add("@CB",  SqlDbType.VarChar,  20).Value = createdBy;
        cmd.ExecuteNonQuery();
    }

    public void UpdateOven(
        string ovenId, string? name, string? lineId,
        int? zoneCount, int? targetTemp, int? tolerance, int? dwellSec,
        decimal? conveyorSpeed, decimal? maxLoadKg, string? status, string modifiedBy)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(
            "UPDATE dbo.MD_Oven SET " +
            "OvenName=@N,LineID=@L,ZoneCount=@ZC,TargetTemp=@TT,Tolerance=@TOL," +
            "DwellSec=@DS,ConveyorSpeed=@CS,MaxLoadKg=@ML,Status=@ST," +
            "ModifiedTS=SYSDATETIME(),ModifiedBy=@MB " +
            "WHERE OvenID=@I;", conn);
        cmd.Parameters.Add("@I",   SqlDbType.VarChar,  20).Value = ovenId;
        cmd.Parameters.Add("@N",   SqlDbType.NVarChar, 50).Value = (object?)name         ?? DBNull.Value;
        cmd.Parameters.Add("@L",   SqlDbType.VarChar,  20).Value = (object?)lineId        ?? DBNull.Value;
        cmd.Parameters.Add("@ZC",  SqlDbType.Int).Value          = (object?)zoneCount     ?? DBNull.Value;
        cmd.Parameters.Add("@TT",  SqlDbType.Int).Value          = (object?)targetTemp    ?? DBNull.Value;
        cmd.Parameters.Add("@TOL", SqlDbType.Int).Value          = (object?)tolerance     ?? DBNull.Value;
        cmd.Parameters.Add("@DS",  SqlDbType.Int).Value          = (object?)dwellSec      ?? DBNull.Value;
        cmd.Parameters.Add("@CS",  SqlDbType.Decimal).Value      = (object?)conveyorSpeed ?? DBNull.Value;
        cmd.Parameters["@CS"].Precision = 6; cmd.Parameters["@CS"].Scale = 2;
        cmd.Parameters.Add("@ML",  SqlDbType.Decimal).Value      = (object?)maxLoadKg     ?? DBNull.Value;
        cmd.Parameters["@ML"].Precision = 8; cmd.Parameters["@ML"].Scale = 1;
        cmd.Parameters.Add("@ST",  SqlDbType.VarChar,   8).Value = (object?)status        ?? DBNull.Value;
        cmd.Parameters.Add("@MB",  SqlDbType.VarChar,   20).Value = modifiedBy;
        cmd.ExecuteNonQuery();
    }

    // 옛 도장(PNT) 기록 테이블은 10-22 화면 삭제 뒤 읽는 코드가 없지만 데이터가 남아 사용처로 본다(10-28 사용자 결정).
    // 테이블을 지우는 날 이 검사가 깨지지 않게 테이블이 있을 때만 보고, 사용처 예시는 행이 남은 테이블 이름이다.
    const string OvenUsageSql = """
        IF NOT EXISTS (SELECT 1 FROM dbo.MD_Oven WITH (UPDLOCK, HOLDLOCK) WHERE OvenID = @K) RETURN;
        IF OBJECT_ID('dbo.PNT_DailyPlan')        IS NOT NULL INSERT @r SELECT TOP 1 'PNT', 'PNT_DailyPlan'        FROM dbo.PNT_DailyPlan        WHERE OvenID = @K;
        IF OBJECT_ID('dbo.PNT_OvenLog')          IS NOT NULL INSERT @r SELECT TOP 1 'PNT', 'PNT_OvenLog'          FROM dbo.PNT_OvenLog          WHERE OvenID = @K;
        IF OBJECT_ID('dbo.PNT_OvenDeviationLog') IS NOT NULL INSERT @r SELECT TOP 1 'PNT', 'PNT_OvenDeviationLog' FROM dbo.PNT_OvenDeviationLog WHERE OvenID = @K;
        IF OBJECT_ID('dbo.PNT_OvenSpikeLog')     IS NOT NULL INSERT @r SELECT TOP 1 'PNT', 'PNT_OvenSpikeLog'     FROM dbo.PNT_OvenSpikeLog     WHERE OvenID = @K;
        IF OBJECT_ID('dbo.PNT_OvenTempSample')   IS NOT NULL INSERT @r SELECT TOP 1 'PNT', 'PNT_OvenTempSample'   FROM dbo.PNT_OvenTempSample   WHERE OvenID = @K;
        """;

    public List<UsageRef> OvenUsages(string ovenId) => UsagesOf(OvenUsageSql, ovenId);

    public List<UsageRef> DeleteOven(string ovenId)
        => DeleteIfUnused(OvenUsageSql, "DELETE dbo.MD_Oven WHERE OvenID = @K;", ovenId);

    // ── MD_Jig ───────────────────────────────────────────────────────
    public record JigRow(
        string JigID, string? JigName, int? HangerCount,
        int? RatedCycle, int? CycleCount, decimal? ReadFailRate,
        string? HealthStatus, DateOnly? LastServiceDate, DateTime? LastUsedTS,
        bool ActiveFlag,
        string? CreatedBy, DateTime? CreatedTS, string? ModifiedBy, DateTime? ModifiedTS);

    public List<JigRow> ListJigs()
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(
            "SELECT JigID,JigName,HangerCount,RatedCycle,CycleCount,ReadFailRate," +
            "HealthStatus,LastServiceDate,LastUsedTS,ISNULL(ActiveFlag,1)," +
            "CreatedBy,CreatedTS,ModifiedBy,ModifiedTS " +
            "FROM dbo.MD_Jig ORDER BY JigID;", conn);
        using var rdr = cmd.ExecuteReader();
        var list = new List<JigRow>();
        while (rdr.Read())
            list.Add(new JigRow(
                rdr.GetString(0),
                rdr.IsDBNull(1)  ? null : rdr.GetString(1),
                rdr.IsDBNull(2)  ? null : rdr.GetInt32(2),
                rdr.IsDBNull(3)  ? null : rdr.GetInt32(3),
                rdr.IsDBNull(4)  ? null : rdr.GetInt32(4),
                rdr.IsDBNull(5)  ? null : rdr.GetDecimal(5),
                rdr.IsDBNull(6)  ? null : rdr.GetString(6),
                rdr.IsDBNull(7)  ? null : DateOnly.FromDateTime(rdr.GetDateTime(7)),
                rdr.IsDBNull(8)  ? null : rdr.GetDateTime(8),
                rdr.GetBoolean(9),
                rdr.IsDBNull(10) ? null : rdr.GetString(10),
                rdr.IsDBNull(11) ? null : rdr.GetDateTime(11),
                rdr.IsDBNull(12) ? null : rdr.GetString(12),
                rdr.IsDBNull(13) ? null : rdr.GetDateTime(13)));
        return list;
    }

    public bool JigExists(string id)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(
            "SELECT 1 FROM dbo.MD_Jig WHERE JigID=@I;", conn);
        cmd.Parameters.Add("@I", SqlDbType.VarChar, 20).Value = id;
        return cmd.ExecuteScalar() is not null;
    }

    public void InsertJig(
        string jigId, string? name, int? hangerCount,
        int? ratedCycle, int? cycleCount, decimal? readFailRate,
        string? healthStatus, DateOnly? lastServiceDate,
        bool activeFlag, string createdBy)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(
            "INSERT INTO dbo.MD_Jig" +
            "(JigID,JigName,HangerCount,RatedCycle,CycleCount,ReadFailRate," +
            "HealthStatus,LastServiceDate,ActiveFlag,CreatedBy)" +
            " VALUES(@I,@N,@HC,@RC,@CC,@RF,@HS,@LS,@AF,@CB);", conn);
        cmd.Parameters.Add("@I",  SqlDbType.VarChar,  20).Value = jigId;
        cmd.Parameters.Add("@N",  SqlDbType.NVarChar, 50).Value = (object?)name          ?? DBNull.Value;
        cmd.Parameters.Add("@HC", SqlDbType.Int).Value          = (object?)hangerCount    ?? DBNull.Value;
        cmd.Parameters.Add("@RC", SqlDbType.Int).Value          = (object?)ratedCycle     ?? DBNull.Value;
        cmd.Parameters.Add("@CC", SqlDbType.Int).Value          = (object?)cycleCount     ?? DBNull.Value;
        cmd.Parameters.Add("@RF", SqlDbType.Decimal).Value      = (object?)readFailRate   ?? DBNull.Value;
        cmd.Parameters["@RF"].Precision = 5; cmd.Parameters["@RF"].Scale = 2;
        cmd.Parameters.Add("@HS", SqlDbType.VarChar,   8).Value = (object?)healthStatus   ?? DBNull.Value;
        cmd.Parameters.Add("@LS", SqlDbType.Date).Value         = lastServiceDate.HasValue ? (object)lastServiceDate.Value.ToDateTime(TimeOnly.MinValue) : DBNull.Value;
        cmd.Parameters.Add("@AF", SqlDbType.Bit).Value          = activeFlag;
        cmd.Parameters.Add("@CB", SqlDbType.VarChar,  20).Value = createdBy;
        cmd.ExecuteNonQuery();
    }

    public void UpdateJig(
        string jigId, string? name, int? hangerCount,
        int? ratedCycle, int? cycleCount, decimal? readFailRate,
        string? healthStatus, DateOnly? lastServiceDate,
        bool activeFlag, string modifiedBy)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(
            "UPDATE dbo.MD_Jig SET " +
            "JigName=@N,HangerCount=@HC,RatedCycle=@RC,CycleCount=@CC," +
            "ReadFailRate=@RF,HealthStatus=@HS,LastServiceDate=@LS," +
            "ActiveFlag=@AF,ModifiedTS=SYSDATETIME(),ModifiedBy=@MB " +
            "WHERE JigID=@I;", conn);
        cmd.Parameters.Add("@I",  SqlDbType.VarChar,   20).Value = jigId;
        cmd.Parameters.Add("@N",  SqlDbType.NVarChar,  50).Value = (object?)name          ?? DBNull.Value;
        cmd.Parameters.Add("@HC", SqlDbType.Int).Value           = (object?)hangerCount    ?? DBNull.Value;
        cmd.Parameters.Add("@RC", SqlDbType.Int).Value           = (object?)ratedCycle     ?? DBNull.Value;
        cmd.Parameters.Add("@CC", SqlDbType.Int).Value           = (object?)cycleCount     ?? DBNull.Value;
        cmd.Parameters.Add("@RF", SqlDbType.Decimal).Value       = (object?)readFailRate   ?? DBNull.Value;
        cmd.Parameters["@RF"].Precision = 5; cmd.Parameters["@RF"].Scale = 2;
        cmd.Parameters.Add("@HS", SqlDbType.VarChar,    8).Value = (object?)healthStatus   ?? DBNull.Value;
        cmd.Parameters.Add("@LS", SqlDbType.Date).Value          = lastServiceDate.HasValue ? (object)lastServiceDate.Value.ToDateTime(TimeOnly.MinValue) : DBNull.Value;
        cmd.Parameters.Add("@AF", SqlDbType.Bit).Value           = activeFlag;
        cmd.Parameters.Add("@MB", SqlDbType.VarChar,   20).Value = modifiedBy;
        cmd.ExecuteNonQuery();
    }

    const string JigUsageSql = """
        IF NOT EXISTS (SELECT 1 FROM dbo.MD_Jig WITH (UPDLOCK, HOLDLOCK) WHERE JigID = @K) RETURN;
        INSERT @r SELECT 'RFIDTAG', TagID FROM dbo.MD_RfidTag WHERE JigID = @K;
        IF OBJECT_ID('dbo.PNT_JigBindingLog') IS NOT NULL INSERT @r SELECT TOP 1 'PNT', 'PNT_JigBindingLog' FROM dbo.PNT_JigBindingLog WHERE JigID = @K;
        IF OBJECT_ID('dbo.PNT_JigLoad')       IS NOT NULL INSERT @r SELECT TOP 1 'PNT', 'PNT_JigLoad'       FROM dbo.PNT_JigLoad       WHERE JigID = @K;
        IF OBJECT_ID('dbo.PNT_JigUnload')     IS NOT NULL INSERT @r SELECT TOP 1 'PNT', 'PNT_JigUnload'     FROM dbo.PNT_JigUnload     WHERE JigID = @K;
        IF OBJECT_ID('dbo.PNT_LineEvent')     IS NOT NULL INSERT @r SELECT TOP 1 'PNT', 'PNT_LineEvent'     FROM dbo.PNT_LineEvent     WHERE JigID = @K;
        IF OBJECT_ID('dbo.PNT_OvenLog')       IS NOT NULL INSERT @r SELECT TOP 1 'PNT', 'PNT_OvenLog'       FROM dbo.PNT_OvenLog       WHERE JigID = @K;
        IF OBJECT_ID('dbo.PNT_VirtualLot')    IS NOT NULL INSERT @r SELECT TOP 1 'PNT', 'PNT_VirtualLot'    FROM dbo.PNT_VirtualLot    WHERE JigID = @K;
        """;

    public List<UsageRef> JigUsages(string jigId) => UsagesOf(JigUsageSql, jigId);

    /// <summary>RFID 태그가 붙어 있거나 옛 도장 기록에 남은 지그는 지우지 않고 그 목록을 돌려준다.</summary>
    public List<UsageRef> DeleteJig(string jigId)
        => DeleteIfUnused(JigUsageSql, "DELETE dbo.MD_Jig WHERE JigID = @K;", jigId);

    // ── MD_InspectionStandard ────────────────────────────────────────
    public record InspectionStandardRow(
        string InspStdID, string? ItemID, string? ProcessCode, string? InspType,
        string? CharName, decimal? SpecNominal, decimal? SpecLSL, decimal? SpecUSL,
        string? UOM, string? SamplingPlan, string? InspMethod, bool IsCTQ,
        DateOnly? EffectiveDate, bool ActiveFlag,
        string? CreatedBy, DateTime? CreatedTS, string? ModifiedBy, DateTime? ModifiedTS);

    public List<InspectionStandardRow> ListInspectionStandards()
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(
            "SELECT InspStdID,ItemID,ProcessCode,InspType,CharName," +
            "SpecNominal,SpecLSL,SpecUSL,UOM,SamplingPlan,InspMethod," +
            "ISNULL(IsCTQ,0),EffectiveDate,ISNULL(ActiveFlag,1) AS ActiveFlag," +
            "CreatedBy,CreatedTS,ModifiedBy,ModifiedTS " +
            "FROM dbo.MD_InspectionStandard ORDER BY InspStdID;", conn);
        using var rdr = cmd.ExecuteReader();
        var list = new List<InspectionStandardRow>();
        while (rdr.Read())
            list.Add(new InspectionStandardRow(
                rdr.GetString(0),
                rdr.IsDBNull(1)  ? null : rdr.GetString(1),
                rdr.IsDBNull(2)  ? null : rdr.GetString(2),
                rdr.IsDBNull(3)  ? null : rdr.GetString(3),
                rdr.IsDBNull(4)  ? null : rdr.GetString(4),
                rdr.IsDBNull(5)  ? null : rdr.GetDecimal(5),
                rdr.IsDBNull(6)  ? null : rdr.GetDecimal(6),
                rdr.IsDBNull(7)  ? null : rdr.GetDecimal(7),
                rdr.IsDBNull(8)  ? null : rdr.GetString(8),
                rdr.IsDBNull(9)  ? null : rdr.GetString(9),
                rdr.IsDBNull(10) ? null : rdr.GetString(10),
                rdr.GetBoolean(11),
                rdr.IsDBNull(12) ? null : DateOnly.FromDateTime(rdr.GetDateTime(12)),
                rdr.GetBoolean(13),
                rdr.IsDBNull(14) ? null : rdr.GetString(14),
                rdr.IsDBNull(15) ? null : rdr.GetDateTime(15),
                rdr.IsDBNull(16) ? null : rdr.GetString(16),
                rdr.IsDBNull(17) ? null : rdr.GetDateTime(17)));
        return list;
    }

    public bool InspectionStandardExists(string id)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(
            "SELECT 1 FROM dbo.MD_InspectionStandard WHERE InspStdID=@I;", conn);
        cmd.Parameters.Add("@I", SqlDbType.VarChar, 20).Value = id;
        return cmd.ExecuteScalar() is not null;
    }

    static void ValidateInspectionSpec(decimal? nominal, decimal? lsl, decimal? usl)
        => MdValueRules.Throw(MdValueRules.InspectionSpec(nominal, lsl, usl));

    public void InsertInspectionStandard(
        string id, string? itemId, string? processCode, string? inspType,
        string? charName, decimal? specNominal, decimal? specLsl, decimal? specUsl,
        string? uom, string? samplingPlan, string? inspMethod, bool isCTQ,
        DateOnly? effectiveDate, bool activeFlag, string createdBy)
    {
        ValidateInspectionSpec(specNominal, specLsl, specUsl);
        Exec("INSERT INTO dbo.MD_InspectionStandard" +
            "(InspStdID,ItemID,ProcessCode,InspType,CharName," +
            "SpecNominal,SpecLSL,SpecUSL,UOM,SamplingPlan,InspMethod," +
            "IsCTQ,EffectiveDate,ActiveFlag,CreatedBy)" +
            " VALUES(@I,@ITEM,@PC,@IT,@CN,@SN,@LSL,@USL,@UOM,@SP,@IM,@CTQ,@ED,@AF,@CB);",
            ("@I",    "MD_InspectionStandard.InspStdID",     id),
            ("@ITEM", "MD_InspectionStandard.ItemID",        itemId),
            ("@PC",   "MD_InspectionStandard.ProcessCode",   processCode),
            ("@IT",   "MD_InspectionStandard.InspType",      inspType),
            ("@CN",   "MD_InspectionStandard.CharName",      charName),
            ("@SN",   "MD_InspectionStandard.SpecNominal",   specNominal),
            ("@LSL",  "MD_InspectionStandard.SpecLSL",       specLsl),
            ("@USL",  "MD_InspectionStandard.SpecUSL",       specUsl),
            ("@UOM",  "MD_InspectionStandard.UOM",           uom),
            ("@SP",   "MD_InspectionStandard.SamplingPlan",  samplingPlan),
            ("@IM",   "MD_InspectionStandard.InspMethod",    inspMethod),
            ("@CTQ",  "MD_InspectionStandard.IsCTQ",         isCTQ),
            ("@ED",   "MD_InspectionStandard.EffectiveDate", effectiveDate),
            ("@AF",   "MD_InspectionStandard.ActiveFlag",    activeFlag),
            ("@CB",   "MD_InspectionStandard.CreatedBy",     createdBy));
    }

    public void UpdateInspectionStandard(
        string id, string? itemId, string? processCode, string? inspType,
        string? charName, decimal? specNominal, decimal? specLsl, decimal? specUsl,
        string? uom, string? samplingPlan, string? inspMethod, bool isCTQ,
        DateOnly? effectiveDate, bool activeFlag, string modifiedBy)
    {
        ValidateInspectionSpec(specNominal, specLsl, specUsl);
        Exec("UPDATE dbo.MD_InspectionStandard SET " +
            "ItemID=@ITEM,ProcessCode=@PC,InspType=@IT,CharName=@CN," +
            "SpecNominal=@SN,SpecLSL=@LSL,SpecUSL=@USL,UOM=@UOM," +
            "SamplingPlan=@SP,InspMethod=@IM,IsCTQ=@CTQ," +
            "EffectiveDate=@ED,ActiveFlag=@AF," +
            "ModifiedTS=SYSDATETIME(),ModifiedBy=@MB " +
            "WHERE InspStdID=@I;",
            ("@I",    "MD_InspectionStandard.InspStdID",     id),
            ("@ITEM", "MD_InspectionStandard.ItemID",        itemId),
            ("@PC",   "MD_InspectionStandard.ProcessCode",   processCode),
            ("@IT",   "MD_InspectionStandard.InspType",      inspType),
            ("@CN",   "MD_InspectionStandard.CharName",      charName),
            ("@SN",   "MD_InspectionStandard.SpecNominal",   specNominal),
            ("@LSL",  "MD_InspectionStandard.SpecLSL",       specLsl),
            ("@USL",  "MD_InspectionStandard.SpecUSL",       specUsl),
            ("@UOM",  "MD_InspectionStandard.UOM",           uom),
            ("@SP",   "MD_InspectionStandard.SamplingPlan",  samplingPlan),
            ("@IM",   "MD_InspectionStandard.InspMethod",    inspMethod),
            ("@CTQ",  "MD_InspectionStandard.IsCTQ",         isCTQ),
            ("@ED",   "MD_InspectionStandard.EffectiveDate", effectiveDate),
            ("@AF",   "MD_InspectionStandard.ActiveFlag",    activeFlag),
            ("@MB",   "MD_InspectionStandard.ModifiedBy",    modifiedBy));
    }

    // 사용처 = QC 검사 기준을 연결한 BOP 단계(MD_Bop.InspStdID — MD-005 에서 QC 필수 단계에 지정).
    const string InspectionStandardUsageSql = """
        IF NOT EXISTS (SELECT 1 FROM dbo.MD_InspectionStandard WITH (UPDLOCK, HOLDLOCK) WHERE InspStdID = @K) RETURN;
        INSERT @r SELECT 'BOP', b.ItemNo + N' (BOP ' + ISNULL(b.RoutingType, '') + N' ' + ISNULL(CAST(b.StepSeq AS varchar(10)), '') + N')'
            FROM dbo.MD_Bop b WHERE b.InspStdID = @K;
        """;

    public List<UsageRef> InspectionStandardUsages(string id) => UsagesOf(InspectionStandardUsageSql, id, 20);

    /// <summary>BOP 단계가 QC 검사 기준으로 쓰는 검사 기준은 지우지 않고 그 목록을 돌려준다.</summary>
    public List<UsageRef> DeleteInspectionStandard(string id)
        => DeleteIfUnused(InspectionStandardUsageSql, "DELETE dbo.MD_InspectionStandard WHERE InspStdID = @K;", id, keyLength: 20);

    // ── MD_Location ──────────────────────────────────────────────────
    // 10-22 2단계 — 1차(1) = SAP 수신(SAPFlag 1) 또는 MES 등록, 재고 없이 하위 상세를 묶는다 · 상세(2) = 재고 위치, 상위는 1차만
    public const byte LocationLevelPrimary = 1;
    public const byte LocationLevelDetail  = 2;

    public record LocationRow(
        string LocationID, string? LocationName, string WhCode, string AreaCode, string? ZoneCode,
        string? Aisle, string? Bay, string? Slot,
        decimal? Capacity, string? LocationType, string? PlantCode, bool ActiveFlag,
        string? CreatedBy, DateTime? CreatedTS, string? ModifiedBy, DateTime? ModifiedTS, bool SAPFlag = false, string? LineId = null, string? PartNo = null, decimal? MinimumQty = null,string? LineName = null,
        string? ParentLocationID = null, byte LocationLevel = LocationLevelDetail, int ChildCount = 0);

    public List<LocationRow> ListLocations()
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(
            "SELECT LocationID,LocationName,WhCode,AreaCode,ZoneCode,Aisle,Bay,Slot," +
            "Capacity,LocationType,PlantCode,ISNULL(ActiveFlag,1)," +
            "CreatedBy,CreatedTS,ModifiedBy,ModifiedTS,SAPFlag,LineID,PartNo,MinimumQty," +
            "(SELECT M.LineNameEn FROM dbo.MD_Line M WHERE M.LineID=MD_Location.LineID) LineName," +
            "ParentLocationID,LocationLevel," +
            "(SELECT COUNT(*) FROM dbo.MD_Location C WHERE C.ParentLocationID=MD_Location.LocationID) ChildCount " +
            "FROM dbo.MD_Location ORDER BY LocationID;", conn);
        using var rdr = cmd.ExecuteReader();
        var list = new List<LocationRow>();
        while (rdr.Read())
            list.Add(new LocationRow(
                rdr.GetString(0),
                rdr.IsDBNull(1)  ? null : rdr.GetString(1),
                rdr.GetString(2),
                rdr.GetString(3),
                rdr.IsDBNull(4)  ? null : rdr.GetString(4),
                rdr.IsDBNull(5)  ? null : rdr.GetString(5),
                rdr.IsDBNull(6)  ? null : rdr.GetString(6),
                rdr.IsDBNull(7)  ? null : rdr.GetString(7),
                rdr.IsDBNull(8)  ? null : rdr.GetDecimal(8),
                rdr.IsDBNull(9)  ? null : rdr.GetString(9),
                rdr.IsDBNull(10) ? null : rdr.GetString(10),
                rdr.GetBoolean(11),
                rdr.IsDBNull(12) ? null : rdr.GetString(12),
                rdr.IsDBNull(13) ? null : rdr.GetDateTime(13),
                rdr.IsDBNull(14) ? null : rdr.GetString(14),
                rdr.IsDBNull(15) ? null : rdr.GetDateTime(15),
                rdr.GetBoolean(16),rdr.IsDBNull(17)?null:rdr.GetString(17),rdr.IsDBNull(18)?null:rdr.GetString(18),rdr.IsDBNull(19)?null:rdr.GetDecimal(19),rdr.IsDBNull(20)?null:rdr.GetString(20),
                rdr.IsDBNull(21) ? null : rdr.GetString(21), rdr.GetByte(22), rdr.GetInt32(23)));
        return list;
    }

    public bool LocationExists(string id)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(
            "SELECT 1 FROM dbo.MD_Location WHERE LocationID=@I;", conn);
        cmd.Parameters.Add("@I", SqlDbType.VarChar, 20).Value = id;
        return cmd.ExecuteScalar() is not null;
    }

    public void InsertLocation(
        string locationId, string? name, string whCode, string areaCode, string? zoneCode,
        string? aisle, string? bay, string? slot,
        decimal? capacity, string? locationType, string? plantCode,
        bool activeFlag, string createdBy, string? assignedPartNo = null)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(
            "INSERT INTO dbo.MD_Location" +
            "(LocationID,LocationName,WhCode,AreaCode,ZoneCode,Aisle,Bay,Slot," +
            "Capacity,LocationType,PlantCode,ActiveFlag,CreatedBy,PartNo)" +
            " VALUES(@I,@N,@WH,@AR,@Z,@A,@B,@S,@CAP,CASE WHEN UPPER(@AR)='FG_AREA' THEN 'FG' ELSE @LT END,@PL,@AF,@CB,@Part);", conn);
        AddLocationPart(cmd,assignedPartNo);
        cmd.Parameters.Add("@I",   SqlDbType.VarChar,   20).Value = locationId;
        cmd.Parameters.Add("@N",   SqlDbType.NVarChar,  60).Value = (object?)name         ?? DBNull.Value;
        cmd.Parameters.Add("@WH",  SqlDbType.VarChar,   20).Value = whCode;
        cmd.Parameters.Add("@AR",  SqlDbType.VarChar,   20).Value = areaCode;
        cmd.Parameters.Add("@Z",   SqlDbType.VarChar,   20).Value = (object?)zoneCode      ?? DBNull.Value;
        cmd.Parameters.Add("@A",   SqlDbType.VarChar,    5).Value = (object?)aisle         ?? DBNull.Value;
        cmd.Parameters.Add("@B",   SqlDbType.VarChar,    5).Value = (object?)bay           ?? DBNull.Value;
        cmd.Parameters.Add("@S",   SqlDbType.VarChar,    5).Value = (object?)slot          ?? DBNull.Value;
        cmd.Parameters.Add("@CAP", SqlDbType.Decimal).Value       = (object?)capacity      ?? DBNull.Value;
        cmd.Parameters["@CAP"].Precision = 10; cmd.Parameters["@CAP"].Scale = 3;
        cmd.Parameters.Add("@LT",  SqlDbType.VarChar,   20).Value = (object?)locationType  ?? DBNull.Value;
        cmd.Parameters.Add("@PL",  SqlDbType.VarChar,   20).Value = (object?)plantCode     ?? DBNull.Value;
        cmd.Parameters.Add("@AF",  SqlDbType.Bit).Value           = activeFlag;
        cmd.Parameters.Add("@CB",  SqlDbType.VarChar,   20).Value = createdBy;
        cmd.ExecuteNonQuery();
    }

    /// <summary>MES 에서 1차 로케이션을 등록한다(SAPFlag 0). 1차는 재고를 두지 않으므로 위치 칸·용량·지정 품번이 없다.</summary>
    public void InsertPrimaryLocation(string locationId, string? name, string whCode, string areaCode, string? plantCode, string createdBy)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(
            "INSERT INTO dbo.MD_Location(LocationID,LocationName,WhCode,AreaCode,PlantCode,LocationLevel,ActiveFlag,CreatedBy)" +
            " VALUES(@I,@N,@WH,@AR,@PL,@Lv,1,@CB);", conn);
        cmd.Parameters.Add("@I",  SqlDbType.VarChar,  20).Value = locationId;
        cmd.Parameters.Add("@N",  SqlDbType.NVarChar, 60).Value = (object?)name      ?? DBNull.Value;
        cmd.Parameters.Add("@WH", SqlDbType.VarChar,  20).Value = whCode;
        cmd.Parameters.Add("@AR", SqlDbType.VarChar,  20).Value = areaCode;
        cmd.Parameters.Add("@PL", SqlDbType.VarChar,  20).Value = (object?)plantCode ?? DBNull.Value;
        cmd.Parameters.Add("@Lv", SqlDbType.TinyInt).Value      = LocationLevelPrimary;
        cmd.Parameters.Add("@CB", SqlDbType.VarChar,  20).Value = createdBy;
        cmd.ExecuteNonQuery();
    }

    /// <summary>상위 로케이션 아래에 하위 로케이션(재고 위치)을 등록한다 — 창고·구역·공장은 상위를 따른다.
    /// 상위는 상위 로케이션(LocationLevel 1)만(52073), 재고가 있는 로케이션은 상위가 될 수 없다(52075), 지정 품번은 활성 품목만(51050 — 수정과 같은 번호).</summary>
    public void InsertChildLocation(string locationId, string? name, string parentLocationId, decimal? capacity, string createdBy, string? assignedPartNo = null)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand("""
            SET XACT_ABORT ON;
            BEGIN TRANSACTION;
            DECLARE @WH varchar(20), @AR varchar(20), @PL varchar(20), @Lv tinyint;
            SELECT @WH = WhCode, @AR = AreaCode, @PL = PlantCode, @Lv = LocationLevel
            FROM dbo.MD_Location WITH (UPDLOCK, HOLDLOCK) WHERE LocationID = @Parent;
            IF @Lv IS NULL OR @Lv <> 1
                THROW 52073, 'The parent must be a primary location.', 1;
            IF EXISTS (SELECT 1 FROM dbo.WH_Inventory WITH (UPDLOCK, HOLDLOCK) WHERE LocationNo = @Parent AND Qty <> 0)
                THROW 52075, 'A location that holds stock cannot be a parent.', 1;
            IF @Part IS NOT NULL AND NOT EXISTS (SELECT 1 FROM dbo.MD_Item WITH (HOLDLOCK) WHERE ItemNo = @Part AND COALESCE(ActiveFlag, 1) = 1)
                THROW 51050, 'Select an active part.', 1;
            INSERT INTO dbo.MD_Location (LocationID, LocationName, WhCode, AreaCode, PlantCode, Capacity, LocationType,
                                         ParentLocationID, LocationLevel, PartNo, ActiveFlag, CreatedBy)
            VALUES (@I, @N, @WH, @AR, @PL, @CAP, CASE WHEN UPPER(@AR) = 'FG_AREA' THEN 'FG' END, @Parent, @Lv2, @Part, 1, @CB);
            COMMIT TRANSACTION;
            """, conn);
        cmd.Parameters.Add("@I",      SqlDbType.VarChar,  20).Value = locationId;
        cmd.Parameters.Add("@N",      SqlDbType.NVarChar, 60).Value = (object?)name ?? DBNull.Value;
        cmd.Parameters.Add("@Parent", SqlDbType.VarChar,  20).Value = parentLocationId;
        cmd.Parameters.Add("@CAP",    SqlDbType.Decimal).Value      = (object?)capacity ?? DBNull.Value;
        cmd.Parameters["@CAP"].Precision = 10; cmd.Parameters["@CAP"].Scale = 3;
        cmd.Parameters.Add("@Lv2",    SqlDbType.TinyInt).Value      = LocationLevelDetail;
        if (assignedPartNo?.Length > 20) throw new ArgumentException("Part number must contain at most 20 characters.");
        cmd.Parameters.Add("@Part",   SqlDbType.VarChar,  20).Value = string.IsNullOrWhiteSpace(assignedPartNo) ? DBNull.Value : assignedPartNo.Trim();
        cmd.Parameters.Add("@CB",     SqlDbType.VarChar,  20).Value = createdBy;
        cmd.ExecuteNonQuery();
    }

    // setParent 가 true 일 때만 상위를 바꾼다(null = 상위 해제) — 다른 저장 경로가 상위를 지우지 않게.
    // 상위는 1차만(52073), 1차에는 상위를 둘 수 없고(52074), 재고가 있는 로케이션은 상위가 될 수 없다(52075)
    public void UpdateLocation(
        string locationId, string? name, string whCode, string areaCode, string? zoneCode,
        string? aisle, string? bay, string? slot,
        decimal? capacity, string? locationType, string? plantCode,
        bool activeFlag, string modifiedBy, string? assignedPartNo = null,
        bool setParent = false, string? parentLocationId = null, decimal? minimumQty = null,
        IReadOnlyList<WarehouseRepository.LocationPartSetting>? assignedParts = null)
    {
        if (minimumQty is { } minimum && (minimum < 0 || minimum > 99999999999m || minimum != decimal.Truncate(minimum)))
            throw new ArgumentException("Minimum qty must be a whole number from 0 to 99,999,999,999.", nameof(minimumQty));
        using var conn = _factory.OpenConnection();
        using var tx = assignedParts is null ? null : conn.BeginTransaction(IsolationLevel.Serializable);
        if (tx is not null) WarehouseRepository.LockLinePicking(conn,tx);
        using var cmd = new SqlCommand(
            "IF @Min IS NOT NULL AND NOT EXISTS(SELECT 1 FROM dbo.MD_Location WITH(UPDLOCK,HOLDLOCK) " +
            "WHERE LocationID=@I AND LocationLevel=2) " +
            "THROW 52077,'Minimum qty can only be changed for a detail location.',1; " +
            "IF @SetParent=1 AND @Parent IS NOT NULL BEGIN " +
            "IF @Parent=@I OR NOT EXISTS(SELECT 1 FROM dbo.MD_Location WITH(UPDLOCK,HOLDLOCK) WHERE LocationID=@Parent AND LocationLevel=1) " +
            "THROW 52073,'The parent must be a primary location.',1; " +
            "IF EXISTS(SELECT 1 FROM dbo.MD_Location WITH(UPDLOCK) WHERE LocationID=@I AND LocationLevel=1) " +
            "THROW 52074,'A primary location cannot have a parent.',1; " +
            "IF EXISTS(SELECT 1 FROM dbo.WH_Inventory WITH(UPDLOCK,HOLDLOCK) WHERE LocationNo=@Parent AND Qty<>0) " +
            "THROW 52075,'A location that holds stock cannot be a parent.',1; END; " +
            "UPDATE dbo.MD_Location SET " +
            "LocationName=@N,WhCode=@WH,AreaCode=@AR,ZoneCode=@Z,Aisle=@A,Bay=@B,Slot=@S," +
            "Capacity=@CAP,LocationType=CASE WHEN UPPER(@AR)='FG_AREA' THEN 'FG' ELSE @LT END,PlantCode=@PL,ActiveFlag=@AF," +
            "ModifiedTS=SYSDATETIME(),ModifiedBy=@MB,PartNo=COALESCE(@Part,PartNo),MinimumQty=COALESCE(@Min,MinimumQty)," +
            "ParentLocationID=CASE WHEN @SetParent=1 THEN @Parent ELSE ParentLocationID END " +
            "WHERE LocationID=@I;", conn,tx);
        if (assignedParts is null) AddLocationPart(cmd,assignedPartNo);
        else cmd.Parameters.Add("@Part",SqlDbType.VarChar,20).Value=DBNull.Value;
        var minimumParameter = cmd.Parameters.Add("@Min", SqlDbType.Decimal);
        minimumParameter.Precision = 18; minimumParameter.Scale = 3;
        minimumParameter.Value = (object?)minimumQty ?? DBNull.Value;
        cmd.Parameters.Add("@SetParent", SqlDbType.Bit).Value = setParent;
        cmd.Parameters.Add("@Parent", SqlDbType.VarChar, 20).Value = string.IsNullOrWhiteSpace(parentLocationId) ? DBNull.Value : parentLocationId.Trim();
        cmd.Parameters.Add("@I",   SqlDbType.VarChar,   20).Value = locationId;
        cmd.Parameters.Add("@N",   SqlDbType.NVarChar,  60).Value = (object?)name         ?? DBNull.Value;
        cmd.Parameters.Add("@WH",  SqlDbType.VarChar,   20).Value = whCode;
        cmd.Parameters.Add("@AR",  SqlDbType.VarChar,   20).Value = areaCode;
        cmd.Parameters.Add("@Z",   SqlDbType.VarChar,   20).Value = (object?)zoneCode      ?? DBNull.Value;
        cmd.Parameters.Add("@A",   SqlDbType.VarChar,    5).Value = (object?)aisle         ?? DBNull.Value;
        cmd.Parameters.Add("@B",   SqlDbType.VarChar,    5).Value = (object?)bay           ?? DBNull.Value;
        cmd.Parameters.Add("@S",   SqlDbType.VarChar,    5).Value = (object?)slot          ?? DBNull.Value;
        cmd.Parameters.Add("@CAP", SqlDbType.Decimal).Value       = (object?)capacity      ?? DBNull.Value;
        cmd.Parameters["@CAP"].Precision = 10; cmd.Parameters["@CAP"].Scale = 3;
        cmd.Parameters.Add("@LT",  SqlDbType.VarChar,   20).Value = (object?)locationType  ?? DBNull.Value;
        cmd.Parameters.Add("@PL",  SqlDbType.VarChar,   20).Value = (object?)plantCode     ?? DBNull.Value;
        cmd.Parameters.Add("@AF",  SqlDbType.Bit).Value           = activeFlag;
        cmd.Parameters.Add("@MB",  SqlDbType.VarChar,   20).Value = modifiedBy;
        cmd.ExecuteNonQuery();
        if (tx is not null)
        {
            WarehouseRepository.SaveLocationParts(conn,tx,locationId,assignedParts!,modifiedBy);
            tx.Commit();
        }
    }

    private static void AddLocationPart(SqlCommand command,string? partNo)
    {
        if(partNo?.Length>20)throw new ArgumentException("Part number must contain at most 20 characters.");
        command.Parameters.Add("@Part",SqlDbType.VarChar,20).Value=string.IsNullOrWhiteSpace(partNo)?DBNull.Value:partNo.Trim();
        command.CommandText="""
            SET XACT_ABORT ON; SET QUOTED_IDENTIFIER ON; SET ANSI_NULLS ON;
            BEGIN TRANSACTION;
            IF @Part IS NOT NULL AND (
                NOT EXISTS(SELECT 1 FROM dbo.MD_Item WITH(HOLDLOCK) WHERE ItemNo=@Part AND COALESCE(ActiveFlag,1)=1)
                OR EXISTS(SELECT 1 FROM dbo.WH_Inventory WITH(UPDLOCK,HOLDLOCK) WHERE LocationNo=@I AND Qty>0 AND PartNo<>@Part)
                OR EXISTS(SELECT 1 FROM dbo.WH_PickSlip WITH(UPDLOCK,HOLDLOCK) WHERE ReqLocation=@I AND ItemNo<>@Part AND CloseDate IS NULL
                    AND UPPER(COALESCE(Status,'OPEN')) NOT IN('CLOSED','RELEASED','CANCELLED','CANCELED')))
                THROW 51050,'Select an active part. Move different stock or close outstanding picking orders before reassignment.',1;
            """+command.CommandText+" COMMIT TRANSACTION;";
    }

    public void DeleteLocation(string locationId)
    {
        using var conn = _factory.OpenConnection();
        using var tx = conn.BeginTransaction(IsolationLevel.Serializable);
        WarehouseRepository.LockLinePicking(conn,tx);
        using var cmd = new SqlCommand("""
            IF EXISTS
            (
                SELECT 1 FROM dbo.WH_Inventory WITH(UPDLOCK,HOLDLOCK)
                WHERE LocationNo COLLATE DATABASE_DEFAULT = @I COLLATE DATABASE_DEFAULT AND Qty<>0
            )
                THROW 52071, 'The location cannot be deleted while inventory exists.', 1;
            IF EXISTS (SELECT 1 FROM dbo.MD_Location WHERE ParentLocationID = @I)
                THROW 52076, 'The location cannot be deleted while detail locations belong to it.', 1;
            """, conn,tx);
        cmd.Parameters.Add("@I", SqlDbType.VarChar, 20).Value = locationId;
        cmd.ExecuteNonQuery();
        WarehouseRepository.DeleteLocationParts(conn,tx,locationId);
        cmd.CommandText="DELETE FROM dbo.MD_Location WHERE LocationID=@I;";
        cmd.ExecuteNonQuery();
        tx.Commit();
    }

    // ── MD_PaintFabric ───────────────────────────────────────────────
    public record PaintFabricRow(
        string MatLotID, string? MatCode, string? MatName, string? MatType,
        string? LotNo, string? SupplierID, string? UOM,
        decimal? QtyOnHand, DateOnly? ReceiptDate, DateOnly? ExpDate,
        string? StorageReq, string? Status,
        string? CreatedBy, DateTime? CreatedTS, string? ModifiedBy, DateTime? ModifiedTS);

    public List<PaintFabricRow> ListPaintFabrics()
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(
            "SELECT MatLotID,MatCode,MatName,MatType,LotNo,SupplierID,UOM," +
            "QtyOnHand,ReceiptDate,ExpDate,StorageReq,Status," +
            "CreatedBy,CreatedTS,ModifiedBy,ModifiedTS " +
            "FROM dbo.MD_PaintFabric ORDER BY MatLotID;", conn);
        using var rdr = cmd.ExecuteReader();
        var list = new List<PaintFabricRow>();
        while (rdr.Read())
            list.Add(new PaintFabricRow(
                rdr.GetString(0),
                rdr.IsDBNull(1)  ? null : rdr.GetString(1),
                rdr.IsDBNull(2)  ? null : rdr.GetString(2),
                rdr.IsDBNull(3)  ? null : rdr.GetString(3),
                rdr.IsDBNull(4)  ? null : rdr.GetString(4),
                rdr.IsDBNull(5)  ? null : rdr.GetString(5),
                rdr.IsDBNull(6)  ? null : rdr.GetString(6),
                rdr.IsDBNull(7)  ? null : rdr.GetDecimal(7),
                rdr.IsDBNull(8)  ? null : DateOnly.FromDateTime(rdr.GetDateTime(8)),
                rdr.IsDBNull(9)  ? null : DateOnly.FromDateTime(rdr.GetDateTime(9)),
                rdr.IsDBNull(10) ? null : rdr.GetString(10),
                rdr.IsDBNull(11) ? null : rdr.GetString(11),
                rdr.IsDBNull(12) ? null : rdr.GetString(12),
                rdr.IsDBNull(13) ? null : rdr.GetDateTime(13),
                rdr.IsDBNull(14) ? null : rdr.GetString(14),
                rdr.IsDBNull(15) ? null : rdr.GetDateTime(15)));
        return list;
    }

    public bool PaintFabricExists(string id)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(
            "SELECT 1 FROM dbo.MD_PaintFabric WHERE MatLotID=@I;", conn);
        cmd.Parameters.Add("@I", SqlDbType.VarChar, 24).Value = id;
        return cmd.ExecuteScalar() is not null;
    }

    public void InsertPaintFabric(
        string matLotId, string? matCode, string? matName, string? matType,
        string? lotNo, string? supplierId, string? uom,
        decimal? qtyOnHand, DateOnly? receiptDate, DateOnly? expDate,
        string? storageReq, string? status, string createdBy)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(
            "INSERT INTO dbo.MD_PaintFabric" +
            "(MatLotID,MatCode,MatName,MatType,LotNo,SupplierID,UOM," +
            "QtyOnHand,ReceiptDate,ExpDate,StorageReq,Status,CreatedBy)" +
            " VALUES(@I,@MC,@MN,@MT,@LN,@SID,@UOM,@QTY,@RD,@ED,@SR,@ST,@CB);", conn);
        cmd.Parameters.Add("@I",   SqlDbType.VarChar,   24).Value = matLotId;
        cmd.Parameters.Add("@MC",  SqlDbType.VarChar,   20).Value = (object?)matCode    ?? DBNull.Value;
        cmd.Parameters.Add("@MN",  SqlDbType.NVarChar,  60).Value = (object?)matName    ?? DBNull.Value;
        cmd.Parameters.Add("@MT",  SqlDbType.VarChar,   14).Value = (object?)matType    ?? DBNull.Value;
        cmd.Parameters.Add("@LN",  SqlDbType.NVarChar,  50).Value = (object?)lotNo      ?? DBNull.Value;
        cmd.Parameters.Add("@SID", SqlDbType.VarChar,   20).Value = (object?)supplierId ?? DBNull.Value;
        cmd.Parameters.Add("@UOM", SqlDbType.VarChar,   10).Value = (object?)uom        ?? DBNull.Value;
        cmd.Parameters.Add("@QTY", SqlDbType.Decimal).Value       = (object?)qtyOnHand  ?? DBNull.Value;
        cmd.Parameters["@QTY"].Precision = 12; cmd.Parameters["@QTY"].Scale = 3;
        cmd.Parameters.Add("@RD",  SqlDbType.Date).Value          = receiptDate.HasValue ? (object)receiptDate.Value.ToDateTime(TimeOnly.MinValue) : DBNull.Value;
        cmd.Parameters.Add("@ED",  SqlDbType.Date).Value          = expDate.HasValue     ? (object)expDate.Value.ToDateTime(TimeOnly.MinValue)     : DBNull.Value;
        cmd.Parameters.Add("@SR",  SqlDbType.NVarChar,  40).Value = (object?)storageReq ?? DBNull.Value;
        cmd.Parameters.Add("@ST",  SqlDbType.VarChar,   10).Value = (object?)status     ?? DBNull.Value;
        cmd.Parameters.Add("@CB",  SqlDbType.VarChar,   20).Value = createdBy;
        cmd.ExecuteNonQuery();
    }

    public void UpdatePaintFabric(
        string matLotId, string? matCode, string? matName, string? matType,
        string? lotNo, string? supplierId, string? uom,
        decimal? qtyOnHand, DateOnly? receiptDate, DateOnly? expDate,
        string? storageReq, string? status, string modifiedBy)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(
            "UPDATE dbo.MD_PaintFabric SET " +
            "MatCode=@MC,MatName=@MN,MatType=@MT,LotNo=@LN,SupplierID=@SID,UOM=@UOM," +
            "QtyOnHand=@QTY,ReceiptDate=@RD,ExpDate=@ED,StorageReq=@SR,Status=@ST," +
            "ModifiedTS=SYSDATETIME(),ModifiedBy=@MB " +
            "WHERE MatLotID=@I;", conn);
        cmd.Parameters.Add("@I",   SqlDbType.VarChar,   24).Value = matLotId;
        cmd.Parameters.Add("@MC",  SqlDbType.VarChar,   20).Value = (object?)matCode    ?? DBNull.Value;
        cmd.Parameters.Add("@MN",  SqlDbType.NVarChar,  60).Value = (object?)matName    ?? DBNull.Value;
        cmd.Parameters.Add("@MT",  SqlDbType.VarChar,   14).Value = (object?)matType    ?? DBNull.Value;
        cmd.Parameters.Add("@LN",  SqlDbType.NVarChar,  50).Value = (object?)lotNo      ?? DBNull.Value;
        cmd.Parameters.Add("@SID", SqlDbType.VarChar,   20).Value = (object?)supplierId ?? DBNull.Value;
        cmd.Parameters.Add("@UOM", SqlDbType.VarChar,   10).Value = (object?)uom        ?? DBNull.Value;
        cmd.Parameters.Add("@QTY", SqlDbType.Decimal).Value       = (object?)qtyOnHand  ?? DBNull.Value;
        cmd.Parameters["@QTY"].Precision = 12; cmd.Parameters["@QTY"].Scale = 3;
        cmd.Parameters.Add("@RD",  SqlDbType.Date).Value          = receiptDate.HasValue ? (object)receiptDate.Value.ToDateTime(TimeOnly.MinValue) : DBNull.Value;
        cmd.Parameters.Add("@ED",  SqlDbType.Date).Value          = expDate.HasValue     ? (object)expDate.Value.ToDateTime(TimeOnly.MinValue)     : DBNull.Value;
        cmd.Parameters.Add("@SR",  SqlDbType.NVarChar,  40).Value = (object?)storageReq ?? DBNull.Value;
        cmd.Parameters.Add("@ST",  SqlDbType.VarChar,   10).Value = (object?)status     ?? DBNull.Value;
        cmd.Parameters.Add("@MB",  SqlDbType.VarChar,   20).Value = modifiedBy;
        cmd.ExecuteNonQuery();
    }

    public void DeletePaintFabric(string matLotId)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(
            "DELETE FROM dbo.MD_PaintFabric WHERE MatLotID=@I;", conn);
        cmd.Parameters.Add("@I", SqlDbType.VarChar, 24).Value = matLotId;
        cmd.ExecuteNonQuery();
    }

    // ── MD_Uom ───────────────────────────────────────────────────────
    public record UomRow(
        string UOMCode, string? UOMName, string? UOMCategory,
        bool BaseFlag, string? BaseUOM, decimal? ConvFactor,
        int? DecimalPrec, string? Symbol, bool ActiveFlag,
        string? CreatedBy, DateTime? CreatedTS, string? ModifiedBy, DateTime? ModifiedTS,
        bool SAPFlag);

    // BOX·PLT·PALLET은 선택 콤보에서 빼지만 MD-019 관리·과거 단위 표시는 포함한다(includeRetired). SH는 수량 단위로 유지한다.
    public List<UomRow> ListUoms(bool includeRetired = false) => Query("""
        SELECT UOMCode, UOMName, UOMCategory,
               ISNULL(BaseFlag,0) AS BaseFlag, BaseUOM, ConvFactor,
               DecimalPrec, Symbol, ISNULL(ActiveFlag,1) AS ActiveFlag,
               CreatedBy, CreatedTS, ModifiedBy, ModifiedTS, SAPFlag
        FROM dbo.MD_Uom
        WHERE @All = 1 OR UPPER(LTRIM(RTRIM(UOMCode))) NOT IN ('BOX','PLT','PALLET')
        ORDER BY UOMCode
        """, r => new UomRow(
            r.GetString("UOMCode"),
            r["UOMName"]     as string,
            r["UOMCategory"] as string,
            (bool)r["BaseFlag"],
            r["BaseUOM"]     as string,
            r["ConvFactor"]  is decimal cf  ? cf  : null,
            r["DecimalPrec"] is int    dp   ? dp  : null,
            r["Symbol"]      as string,
            (bool)r["ActiveFlag"],
            r["CreatedBy"]   as string,
            r["CreatedTS"]   is DateTime ct ? ct  : null,
            r["ModifiedBy"]  as string,
            r["ModifiedTS"]  is DateTime mt ? mt  : null,
            (bool)r["SAPFlag"]),
        ("@All", null, includeRetired));

    // ── MD_RfidTag ───────────────────────────────────────────────────
    public record RfidTagRow(
        string TagID, string? EPC, string? JigID, string? TagRole,
        int? HeatRating, string? MountPos,
        DateOnly? InstallDate, int? CycleCount, DateOnly? ReplaceSchedule, string? Status,
        string? CreatedBy, DateTime? CreatedTS, string? ModifiedBy, DateTime? ModifiedTS);

    public List<RfidTagRow> ListRfidTags() => Query("""
        SELECT TagID, EPC, JigID, TagRole,
               HeatRating, MountPos, InstallDate,
               CycleCount, ReplaceSchedule, Status,
               CreatedBy, CreatedTS, ModifiedBy, ModifiedTS
        FROM dbo.MD_RfidTag ORDER BY TagID
        """, r => new RfidTagRow(
            r.GetString("TagID"),
            r["EPC"]             as string,
            r["JigID"]           as string,
            r["TagRole"]         as string,
            r["HeatRating"]      is int    hr  ? hr  : null,
            r["MountPos"]        as string,
            r["InstallDate"]     is DateTime id1 ? DateOnly.FromDateTime(id1) : null,
            r["CycleCount"]      is int    cc  ? cc  : null,
            r["ReplaceSchedule"] is DateTime rs  ? DateOnly.FromDateTime(rs) : null,
            r["Status"]          as string,
            r["CreatedBy"]       as string,
            r["CreatedTS"]       is DateTime ct  ? ct  : null,
            r["ModifiedBy"]      as string,
            r["ModifiedTS"]      is DateTime mt  ? mt  : null));

    // ── MD_RalColor ──────────────────────────────────────────────────
    public record RalColorRow(
        string RALCode, string? ColorName, string? HexValue,
        string? CurrentPowderLot, int? CureTemp, int? CureDuration,
        int? ElectroV, decimal? ParticleUm, bool ActiveFlag,
        string? CreatedBy, DateTime? CreatedTS, string? ModifiedBy, DateTime? ModifiedTS);

    public List<RalColorRow> ListRalColors() => Query("""
        SELECT RALCode, ColorName, HexValue,
               CurrentPowderLot, CureTemp, CureDuration,
               ElectroV, ParticleUm, ISNULL(ActiveFlag,1) AS ActiveFlag,
               CreatedBy, CreatedTS, ModifiedBy, ModifiedTS
        FROM dbo.MD_RalColor ORDER BY RALCode
        """, r => new RalColorRow(
            r.GetString("RALCode"),
            r["ColorName"]        as string,
            r["HexValue"]         as string,
            r["CurrentPowderLot"] as string,
            r["CureTemp"]         is int     tmp ? tmp : null,
            r["CureDuration"]     is int     cdu ? cdu : null,
            r["ElectroV"]         is int     ev  ? ev  : null,
            r["ParticleUm"]       is decimal pu  ? pu  : null,
            (bool)r["ActiveFlag"],
            r["CreatedBy"]        as string,
            r["CreatedTS"]        is DateTime ct  ? ct  : null,
            r["ModifiedBy"]       as string,
            r["ModifiedTS"]       is DateTime mt  ? mt  : null));

    // ── MD_RfidReader ────────────────────────────────────────────────
    public record RfidReaderRow(
        string ReaderID, string? ReaderName, string? GateLocation, string? LineID,
        int? AntennaCount, int? PowerDbm, bool PeTriggerFlag, int? WindowMs,
        string? IpAddress, string? FirmwareVer, string? Status,
        string? CreatedBy, DateTime? CreatedTS, string? ModifiedBy, DateTime? ModifiedTS);

    public List<RfidReaderRow> ListRfidReaders() => Query("""
        SELECT ReaderID, ReaderName, GateLocation, LineID,
               AntennaCount, PowerDbm, ISNULL(PeTriggerFlag,0) AS PeTriggerFlag,
               WindowMs, IpAddress, FirmwareVer, Status,
               CreatedBy, CreatedTS, ModifiedBy, ModifiedTS
        FROM dbo.MD_RfidReader ORDER BY ReaderID
        """, r => new RfidReaderRow(
            r.GetString("ReaderID"),
            r["ReaderName"]    as string,
            r["GateLocation"]  as string,
            r["LineID"]        as string,
            r["AntennaCount"]  is int ac  ? ac  : null,
            r["PowerDbm"]      is int pdb ? pdb : null,
            (bool)r["PeTriggerFlag"],
            r["WindowMs"]      is int wm  ? wm  : null,
            r["IpAddress"]     as string,
            r["FirmwareVer"]   as string,
            r["Status"]        as string,
            r["CreatedBy"]     as string,
            r["CreatedTS"]     is DateTime ct ? ct : null,
            r["ModifiedBy"]    as string,
            r["ModifiedTS"]    is DateTime mt ? mt : null));

    // ── MD_PackagingSpec ─────────────────────────────────────────────
    public record PackagingSpecRow(
        string PackSpecID, string? ItemID, string? PackType,
        int? QtyPerInner, int? InnerPerOuter, int? OuterPerPallet,
        decimal? NetWeightKg, decimal? GrossWeightKg, string? DimLxWxH,
        bool ReturnableFlag, string? LabelTemplateID, bool ActiveFlag,
        string? CreatedBy, DateTime? CreatedTS, string? ModifiedBy, DateTime? ModifiedTS);

    public List<PackagingSpecRow> ListPackagingSpecs() => Query("""
        SELECT PackSpecID, ItemID, PackType,
               QtyPerInner, InnerPerOuter, OuterPerPallet,
               NetWeightKg, GrossWeightKg, DimLxWxH,
               ISNULL(ReturnableFlag,0) AS ReturnableFlag,
               LabelTemplateID, ISNULL(ActiveFlag,1) AS ActiveFlag,
               CreatedBy, CreatedTS, ModifiedBy, ModifiedTS
        FROM dbo.MD_PackagingSpec ORDER BY PackSpecID
        """, r => new PackagingSpecRow(
            r.GetString("PackSpecID"),
            r["ItemID"]          as string,
            r["PackType"]        as string,
            r["QtyPerInner"]     is int     qi  ? qi  : null,
            r["InnerPerOuter"]   is int     io2 ? io2 : null,
            r["OuterPerPallet"]  is int     op2 ? op2 : null,
            r["NetWeightKg"]     is decimal nw  ? nw  : null,
            r["GrossWeightKg"]   is decimal gw  ? gw  : null,
            r["DimLxWxH"]        as string,
            (bool)r["ReturnableFlag"],
            r["LabelTemplateID"] as string,
            (bool)r["ActiveFlag"],
            r["CreatedBy"]       as string,
            r["CreatedTS"]       is DateTime ct ? ct : null,
            r["ModifiedBy"]      as string,
            r["ModifiedTS"]      is DateTime mt ? mt : null));

    // ── MD_LabelTemplate ─────────────────────────────────────────────
    public record LabelTemplateRow(
        string LabelTemplateID, string? TemplateName, string? LabelType,
        string? PaperSize, string? BarcodeType, string? CustomerID,
        int? Version, string? PrinterModel, bool ActiveFlag,
        string? CreatedBy, DateTime? CreatedTS, string? ModifiedBy, DateTime? ModifiedTS);

    public List<LabelTemplateRow> ListLabelTemplates() => Query("""
        SELECT LabelTemplateID, TemplateName, LabelType,
               PaperSize, BarcodeType, CustomerID,
               Version, PrinterModel, ISNULL(ActiveFlag,1) AS ActiveFlag,
               CreatedBy, CreatedTS, ModifiedBy, ModifiedTS
        FROM dbo.MD_LabelTemplate ORDER BY LabelTemplateID
        """, r => new LabelTemplateRow(
            r.GetString("LabelTemplateID"),
            r["TemplateName"]  as string,
            r["LabelType"]     as string,
            r["PaperSize"]     as string,
            r["BarcodeType"]   as string,
            r["CustomerID"]    as string,
            r["Version"]       is int lv ? lv : null,
            r["PrinterModel"]  as string,
            (bool)r["ActiveFlag"],
            r["CreatedBy"]     as string,
            r["CreatedTS"]     is DateTime ct ? ct : null,
            r["ModifiedBy"]    as string,
            r["ModifiedTS"]    is DateTime mt ? mt : null));

    // ── MD_ReasonCode ────────────────────────────────────────────────
    public record ReasonCodeRow(
        string ReasonCode, string? ReasonName, string? ReasonType,
        string? ModuleCode, bool RequiresComment, bool PlannedFlag,
        int? DisplayOrder, string? Description, bool ActiveFlag,
        string? CreatedBy, DateTime? CreatedTS, string? ModifiedBy, DateTime? ModifiedTS);

    public List<ReasonCodeRow> ListReasonCodes() => Query("""
        SELECT ReasonCode, ReasonName, ReasonType,
               ModuleCode, ISNULL(RequiresComment,0) AS RequiresComment,
               ISNULL(PlannedFlag,0) AS PlannedFlag,
               DisplayOrder, Description, ISNULL(ActiveFlag,1) AS ActiveFlag,
               CreatedBy, CreatedTS, ModifiedBy, ModifiedTS
        FROM dbo.MD_ReasonCode ORDER BY ISNULL(DisplayOrder,9999), ReasonCode
        """, r => new ReasonCodeRow(
            r.GetString("ReasonCode"),
            r["ReasonName"]       as string,
            r["ReasonType"]       as string,
            r["ModuleCode"]       as string,
            (bool)r["RequiresComment"],
            (bool)r["PlannedFlag"],
            r["DisplayOrder"]     is int dord ? dord : null,
            r["Description"]      as string,
            (bool)r["ActiveFlag"],
            r["CreatedBy"]        as string,
            r["CreatedTS"]        is DateTime ct ? ct : null,
            r["ModifiedBy"]       as string,
            r["ModifiedTS"]       is DateTime mt ? mt : null));

    // ── MD_SparePart (마스터) ────────────────────────────────────────
    /// <summary>구역 SP_EXTRA 는 칸이 EX 로 고정되고, ExtraLocation(자유 입력 위치)은 그 구역에서만 쓴다.</summary>
    public const string SpareZoneExtra = "SP_EXTRA";
    public const string SpareSlotExtra = "EX";

    /// <summary>화면이 무엇을 보내든 저장 직전에 위 규칙으로 맞춘다 — PDA 는 위치를 (ZoneCode, Slot) 으로 MD_Location 과 맞춘다.</summary>
    public static (string? Slot, string? ExtraLocation) NormalizeSpareLocation(string? zoneCode, string? slot, string? extraLocation)
    {
        if (string.Equals(zoneCode, SpareZoneExtra, StringComparison.OrdinalIgnoreCase))
            return (SpareSlotExtra, string.IsNullOrWhiteSpace(extraLocation) ? null : extraLocation.Trim());
        return (string.Equals(slot, SpareSlotExtra, StringComparison.OrdinalIgnoreCase) ? null : slot, null);
    }

    public record SparePartMasterRow(
        string SparePartNo, string PartNo, string? PartName, string? Category, string? ApplicableEquip,
        decimal? UnitCost, string? UOM, int OnHandQty,
        int? SafetyStock, int? ReorderPoint, int? ReorderQty, int? LeadTimeDays,
        string? SupplierID, bool ActiveFlag,
        string? CreatedBy, DateTime? CreatedTS, string? ModifiedBy, DateTime? ModifiedTS,
        bool HasImage = false,    // 이미지 바이트는 목록에 싣지 않는다 — GetSparePartImage 로 건별 조회
        string? ZoneCode = null, string? Slot = null,    // 보관 구역·칸: 공통코드 MNT_ZONE · MNT_SLOT (구 StorageLoc 대체)
        string? Maker = null,                            // 제조사(자유 입력)
        string? ExtraLocation = null);                   // 구역 SP_EXTRA 일 때만 쓰는 자유 입력 위치

    public List<SparePartMasterRow> ListSparePartMasters() => Query("""
        SELECT SparePartNo, PartNo, PartName, Category, ApplicableEquip,
               UnitCost, UOM, OnHandQty,
               SafetyStock, ReorderPoint, ReorderQty, LeadTimeDays,
               SupplierID, ISNULL(ActiveFlag,1) AS ActiveFlag,
               CreatedBy, CreatedTS, ModifiedBy, ModifiedTS,
               CAST(CASE WHEN SparePartImage IS NULL THEN 0 ELSE 1 END AS bit) AS HasImage,
               ZoneCode, Slot, Maker, ExtraLocation
        FROM dbo.MD_SparePart ORDER BY SparePartNo
        """, r => new SparePartMasterRow(
            r.GetString("SparePartNo"),
            r.GetString("PartNo"),
            r["PartName"]     as string,
            r["Category"]     as string,
            r["ApplicableEquip"] as string,
            r["UnitCost"]     is decimal uc  ? uc  : null,
            r["UOM"]          as string,
            r["OnHandQty"]    is int     oh  ? oh  : 0,
            r["SafetyStock"]  is int     ss2 ? ss2 : null,
            r["ReorderPoint"] is int     rpo ? rpo : null,
            r["ReorderQty"]   is int     rq2 ? rq2 : null,
            r["LeadTimeDays"] is int     ltd ? ltd : null,
            r["SupplierID"]   as string,
            (bool)r["ActiveFlag"],
            r["CreatedBy"]    as string,
            r["CreatedTS"]    is DateTime ct ? ct : null,
            r["ModifiedBy"]   as string,
            r["ModifiedTS"]   is DateTime mt ? mt : null,
            r["HasImage"]     is bool hi && hi,
            r["ZoneCode"]     as string,
            r["Slot"]         as string,
            r["Maker"]        as string,
            r["ExtraLocation"] as string));

    /// <summary>부품 이미지 바이트(없으면 null). 목록에는 싣지 않고 상세·썸네일 요청 때만 읽는다.</summary>
    public byte[]? GetSparePartImage(string sparePartNo)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand("SELECT SparePartImage FROM dbo.MD_SparePart WHERE SparePartNo=@P;", conn);
        cmd.Parameters.Add("@P", SqlDbType.VarChar, 16).Value = sparePartNo;
        return cmd.ExecuteScalar() as byte[];
    }

    // ── MD_PmTemplate ────────────────────────────────────────────────
    public record PmTemplateRow(
        string PMTemplateID, string? TemplateName, string? EquipType,
        string? CycleBasis, int? IntervalValue, string? IntervalUnit,
        int? StdDurationMin, bool SafetyLOTOFlag, bool ActiveFlag,
        string? CreatedBy, DateTime? CreatedTS, string? ModifiedBy, DateTime? ModifiedTS);

    public List<PmTemplateRow> ListPmTemplates() => Query("""
        SELECT PMTemplateID, TemplateName, EquipType,
               CycleBasis, IntervalValue, IntervalUnit,
               StdDurationMin, ISNULL(SafetyLOTOFlag,0) AS SafetyLOTOFlag,
               ISNULL(ActiveFlag,1) AS ActiveFlag,
               CreatedBy, CreatedTS, ModifiedBy, ModifiedTS
        FROM dbo.MD_PmTemplate ORDER BY PMTemplateID
        """, r => new PmTemplateRow(
            r.GetString("PMTemplateID"),
            r["TemplateName"]    as string,
            r["EquipType"]       as string,
            r["CycleBasis"]      as string,
            r["IntervalValue"]   is int ivl ? ivl : null,
            r["IntervalUnit"]    as string,
            r["StdDurationMin"]  is int sdm ? sdm : null,
            (bool)r["SafetyLOTOFlag"],
            (bool)r["ActiveFlag"],
            r["CreatedBy"]       as string,
            r["CreatedTS"]       is DateTime ct ? ct : null,
            r["ModifiedBy"]      as string,
            r["ModifiedTS"]      is DateTime mt ? mt : null));

    /// <summary>PM 템플릿 점검 단계. 필요 부품은 예비품 마스터(MD_SparePart.SparePartNo)로 연결된다(10-15) — PartNo·PartName 은 표시용 조인.</summary>
    public record PmTemplateStepRow(
        string PMStepID, string? PMTemplateID, int? StepSeq,
        string? StepDescription, string? AcceptanceCriteria,
        string? RequiredSparePartNo, int? RequiredQty, int? StepDurationMin,
        string? CreatedBy, DateTime? CreatedTS,
        string? RequiredPartNo = null, string? RequiredPartName = null);

    public List<PmTemplateStepRow> ListPmTemplateSteps(string templateId) => Query("""
        SELECT s.PMStepID, s.PMTemplateID, s.StepSeq,
               s.StepDescription, s.AcceptanceCriteria,
               s.RequiredSparePartNo, s.RequiredQty, s.StepDurationMin,
               s.CreatedBy, s.CreatedTS, p.PartNo, p.PartName
        FROM dbo.MD_PmTemplateStep s
        LEFT JOIN dbo.MD_SparePart p ON p.SparePartNo = s.RequiredSparePartNo
        WHERE s.PMTemplateID = @T ORDER BY ISNULL(s.StepSeq,9999)
        """, r => new PmTemplateStepRow(
            r.GetString("PMStepID"),
            r["PMTemplateID"]        as string,
            r["StepSeq"]             is int     sq2 ? sq2 : null,
            r["StepDescription"]     as string,
            r["AcceptanceCriteria"]  as string,
            r["RequiredSparePartNo"] as string,
            r["RequiredQty"]         is int     rq3 ? rq3 : null,
            r["StepDurationMin"]     is int     sds ? sds : null,
            r["CreatedBy"]           as string,
            r["CreatedTS"]           is DateTime ct  ? ct  : null,
            r["PartNo"]              as string,
            r["PartName"]            as string),
        ("@T", "MD_PmTemplateStep.PMTemplateID", (object?)templateId));

    /// <summary>점검 단계의 필요 부품 규칙 — 예비품을 고르면 수량 1 이상 필수, 고르지 않으면 수량도 비운다.</summary>
    public static (string? SparePartNo, int? Qty) NormalizeStepPart(string? sparePartNo, int? qty)
    {
        var no = string.IsNullOrWhiteSpace(sparePartNo) ? null : sparePartNo.Trim();
        if (no is null) return (null, null);
        if (qty is not > 0) throw new ArgumentException("Required quantity must be 1 or more when a spare part is selected.");
        return (no, qty);
    }

    // ── MD_LineTimePattern ───────────────────────────────────────────
    public record LineTimePatternRow(
        string PatternID, string? LineID, string? PatternName,
        string? DayType, string? ShiftPattern,
        DateOnly? EffectiveFrom, DateOnly? EffectiveTo,
        int? TotalOperatingMin, int? TotalPlannedDownMin,
        string? TimeZone, string? Status,
        string? CreatedBy, DateTime? CreatedTS, string? ModifiedBy, DateTime? ModifiedTS);

    // 공통(전역, LineID NULL) 패턴이 먼저, 그다음 라인 공정 순
    public List<LineTimePatternRow> ListLineTimePatterns() => Query($"""
        SELECT PatternID, LineID, PatternName,
               DayType, ShiftPattern, EffectiveFrom, EffectiveTo,
               TotalOperatingMin, TotalPlannedDownMin,
               TimeZone, Status,
               CreatedBy, CreatedTS, ModifiedBy, ModifiedTS
        FROM dbo.MD_LineTimePattern p
        ORDER BY CASE WHEN p.LineID IS NULL THEN 0 ELSE 1 END, {LineOrder.RankSql("p.LineID")}, p.LineID, p.PatternID
        """, r => new LineTimePatternRow(
            r.GetString("PatternID"),
            r["LineID"]              as string,
            r["PatternName"]         as string,
            r["DayType"]             as string,
            r["ShiftPattern"]          as string,
            r["EffectiveFrom"]       is DateTime ef  ? DateOnly.FromDateTime(ef)  : null,
            r["EffectiveTo"]         is DateTime eto ? DateOnly.FromDateTime(eto) : null,
            r["TotalOperatingMin"]   is int     tom ? tom : null,
            r["TotalPlannedDownMin"] is int     tpd ? tpd : null,
            r["TimeZone"]            as string,
            r["Status"]              as string,
            r["CreatedBy"]           as string,
            r["CreatedTS"]           is DateTime ct  ? ct  : null,
            r["ModifiedBy"]          as string,
            r["ModifiedTS"]          is DateTime mt  ? mt  : null));

    public record LineTimeSegmentRow(
        string SegmentID, string? PatternID, int? SeqNo,
        int? StartMin, int? EndMin, string? SegmentState,
        string? ReasonCode, string? ShiftCode, string? Description,
        string? CreatedBy, DateTime? CreatedTS);

    public List<LineTimeSegmentRow> ListLineTimeSegments(string patternId) => Query("""
        SELECT SegmentID, PatternID, SeqNo,
               StartMin, EndMin, SegmentState,
               ReasonCode, ShiftCode, Description,
               CreatedBy, CreatedTS
        FROM dbo.MD_LineTimeSegment WHERE PatternID = @P ORDER BY ISNULL(SeqNo,9999)
        """, r => new LineTimeSegmentRow(
            r.GetString("SegmentID"),
            r["PatternID"]    as string,
            r["SeqNo"]        is int     sno ? sno : null,
            r["StartMin"]     is short   sm1 ? (int)sm1 : (int?)null,
            r["EndMin"]       is short   em1 ? (int)em1 : (int?)null,
            r["SegmentState"] as string,
            r["ReasonCode"]   as string,
            r["ShiftCode"]    as string,
            r["Description"]  as string,
            r["CreatedBy"]    as string,
            r["CreatedTS"]    is DateTime ct ? ct : null),
        ("@P", "MD_LineTimeSegment.PatternID", (object?)patternId));

    // 목록 요약용: 전체 패턴의 세그먼트 (PatternID·SeqNo 순)
    public List<LineTimeSegmentRow> ListAllLineTimeSegments() => Query("""
        SELECT SegmentID, PatternID, SeqNo,
               StartMin, EndMin, SegmentState,
               ReasonCode, ShiftCode, Description,
               CreatedBy, CreatedTS
        FROM dbo.MD_LineTimeSegment ORDER BY PatternID, ISNULL(SeqNo,9999)
        """, r => new LineTimeSegmentRow(
            r.GetString("SegmentID"),
            r["PatternID"]    as string,
            r["SeqNo"]        is int     sno ? sno : null,
            r["StartMin"]     is short   sm1 ? (int)sm1 : (int?)null,
            r["EndMin"]       is short   em1 ? (int)em1 : (int?)null,
            r["SegmentState"] as string,
            r["ReasonCode"]   as string,
            r["ShiftCode"]    as string,
            r["Description"]  as string,
            r["CreatedBy"]    as string,
            r["CreatedTS"]    is DateTime ct ? ct : null));

    // ── MD_Recipe ────────────────────────────────────────────────────
    public record RecipeRow(
        string RecipeID, string? RecipeName, string? RecipeType,
        string? ItemNo, int? CycleTime,
        string? Version, DateOnly? EffectiveDate, string? Status,
        string? CreatedBy, DateTime? CreatedTS, string? ModifiedBy, DateTime? ModifiedTS);

    public List<RecipeRow> ListRecipes() => Query("""
        SELECT RecipeID, RecipeName, RecipeType,
               ItemNo, CycleTime,
               Version, EffectiveDate, Status,
               CreatedBy, CreatedTS, ModifiedBy, ModifiedTS
        FROM dbo.MD_Recipe ORDER BY RecipeID
        """, r2 => new RecipeRow(
            r2.GetString("RecipeID"),
            r2["RecipeName"]    as string,
            r2["RecipeType"]    as string,
            r2["ItemNo"]        as string,
            r2["CycleTime"]     is int     ctm ? ctm : null,
            r2["Version"]       as string,
            r2["EffectiveDate"] is DateTime erd ? DateOnly.FromDateTime(erd) : null,
            r2["Status"]        as string,
            r2["CreatedBy"]     as string,
            r2["CreatedTS"]     is DateTime ct  ? ct  : null,
            r2["ModifiedBy"]    as string,
            r2["ModifiedTS"]    is DateTime mt  ? mt  : null));

    // ── MD_Uom CRUD ──────────────────────────────────────────────────
    public bool UomExists(string code)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand("SELECT 1 FROM dbo.MD_Uom WHERE UOMCode=@C;", conn);
        cmd.Parameters.Add("@C", SqlDbType.VarChar, 10).Value = code;
        return cmd.ExecuteScalar() is not null;
    }

    // 소수 자릿수는 컬럼과 같게 반올림해서 보낸다 — 매개변수 Scale 만 맞추면 SqlClient 가 남는 자리를 버린다(반올림 아님)
    static decimal? RoundTo(decimal? v, int scale) => v is { } d ? Math.Round(d, scale, MidpointRounding.AwayFromZero) : null;

    public void InsertUom(string uomCode, string? uomName, string? uomCategory,
        bool baseFlag, string? baseUOM, decimal? convFactor,
        int? decimalPrec, string? symbol, bool activeFlag, string createdBy)
    {
        ValidateQuantityUnit(uomCode);
        ValidateQuantityUnit(baseUOM);
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(
            "INSERT INTO dbo.MD_Uom(UOMCode,UOMName,UOMCategory,BaseFlag,BaseUOM," +
            "ConvFactor,DecimalPrec,Symbol,ActiveFlag,CreatedBy)" +
            " VALUES(@C,@N,@CAT,@BF,@BU,@CF,@DP,@SY,@AF,@CB);", conn);
        cmd.Parameters.Add("@C",   SqlDbType.VarChar,  10).Value = uomCode;
        cmd.Parameters.Add("@N",   SqlDbType.NVarChar, 30).Value = (object?)uomName      ?? DBNull.Value;
        cmd.Parameters.Add("@CAT", SqlDbType.VarChar,  10).Value = (object?)uomCategory  ?? DBNull.Value;
        cmd.Parameters.Add("@BF",  SqlDbType.Bit).Value          = baseFlag;
        cmd.Parameters.Add("@BU",  SqlDbType.VarChar,  10).Value = (object?)baseUOM      ?? DBNull.Value;
        cmd.Parameters.Add("@CF",  SqlDbType.Decimal).Value      = (object?)RoundTo(convFactor, 8) ?? DBNull.Value;
        if (convFactor.HasValue) { cmd.Parameters["@CF"].Precision = 18; cmd.Parameters["@CF"].Scale = 8; }
        cmd.Parameters.Add("@DP",  SqlDbType.Int).Value          = (object?)decimalPrec  ?? DBNull.Value;
        cmd.Parameters.Add("@SY",  SqlDbType.NVarChar,  8).Value = (object?)symbol       ?? DBNull.Value;
        cmd.Parameters.Add("@AF",  SqlDbType.Bit).Value          = activeFlag;
        cmd.Parameters.Add("@CB",  SqlDbType.VarChar,  20).Value = createdBy;
        cmd.ExecuteNonQuery();
    }

    public void UpdateUom(string uomCode, string? uomName, string? uomCategory,
        bool baseFlag, string? baseUOM, decimal? convFactor,
        int? decimalPrec, string? symbol, bool activeFlag, string modifiedBy)
    {
        ValidateQuantityUnit(uomCode);
        ValidateQuantityUnit(baseUOM);
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(
            "UPDATE dbo.MD_Uom SET UOMName=@N,UOMCategory=@CAT,BaseFlag=@BF,BaseUOM=@BU," +
            "ConvFactor=@CF,DecimalPrec=@DP,Symbol=@SY,ActiveFlag=@AF," +
            "ModifiedTS=SYSDATETIME(),ModifiedBy=@MB WHERE UOMCode=@C;", conn);
        cmd.Parameters.Add("@C",   SqlDbType.VarChar,  10).Value  = uomCode;
        cmd.Parameters.Add("@N",   SqlDbType.NVarChar, 30).Value  = (object?)uomName     ?? DBNull.Value;
        cmd.Parameters.Add("@CAT", SqlDbType.VarChar,  10).Value  = (object?)uomCategory ?? DBNull.Value;
        cmd.Parameters.Add("@BF",  SqlDbType.Bit).Value           = baseFlag;
        cmd.Parameters.Add("@BU",  SqlDbType.VarChar,  10).Value  = (object?)baseUOM     ?? DBNull.Value;
        cmd.Parameters.Add("@CF",  SqlDbType.Decimal).Value       = (object?)RoundTo(convFactor, 8) ?? DBNull.Value;
        if (convFactor.HasValue) { cmd.Parameters["@CF"].Precision = 18; cmd.Parameters["@CF"].Scale = 8; }
        cmd.Parameters.Add("@DP",  SqlDbType.Int).Value           = (object?)decimalPrec ?? DBNull.Value;
        cmd.Parameters.Add("@SY",  SqlDbType.NVarChar,  8).Value  = (object?)symbol      ?? DBNull.Value;
        cmd.Parameters.Add("@AF",  SqlDbType.Bit).Value           = activeFlag;
        cmd.Parameters.Add("@MB",  SqlDbType.VarChar,   20).Value = modifiedBy;
        cmd.ExecuteNonQuery();
    }

    const string UomUsageSql = """
        IF NOT EXISTS (SELECT 1 FROM dbo.MD_Uom WITH (UPDLOCK, HOLDLOCK) WHERE UOMCode = @K) RETURN;
        INSERT @r SELECT 'ITEM',   ItemNo      FROM dbo.MD_Item               WHERE DefaultUOM = @K;
        INSERT @r SELECT 'BOM',    ISNULL(VersionID, BOMID) + ' ' + ISNULL(CompItemNo, '') FROM dbo.MD_Bom WHERE UOM = @K;
        INSERT @r SELECT 'QCSTD',  InspStdID   FROM dbo.MD_InspectionStandard WHERE UOM = @K;
        INSERT @r SELECT 'FABRIC', MatLotID    FROM dbo.MD_PaintFabric        WHERE UOM = @K;
        INSERT @r SELECT 'SPARE',  SparePartNo FROM dbo.MD_SparePart          WHERE UOM = @K;
        INSERT @r SELECT 'UOM',    UOMCode     FROM dbo.MD_Uom                WHERE BaseUOM = @K AND UOMCode <> @K;
        """;

    public List<UsageRef> UomUsages(string uomCode) => UsagesOf(UomUsageSql, uomCode, 10);

    /// <summary>품목·BOM·검사기준·원단 LOT·예비품의 단위이거나 다른 단위의 기준 단위인 단위는 지우지 않고 그 목록을 돌려준다.</summary>
    public List<UsageRef> DeleteUom(string uomCode)
        => DeleteIfUnused(UomUsageSql, "DELETE dbo.MD_Uom WHERE UOMCode = @K;", uomCode, keyLength: 10);

    // ── MD_RfidTag CRUD ──────────────────────────────────────────────
    public bool RfidTagExists(string tagId)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand("SELECT 1 FROM dbo.MD_RfidTag WHERE TagID=@I;", conn);
        cmd.Parameters.Add("@I", SqlDbType.VarChar, 24).Value = tagId;
        return cmd.ExecuteScalar() is not null;
    }

    public void InsertRfidTag(string tagId, string? epc, string? jigId, string? tagRole,
        int? heatRating, string? mountPos,
        DateOnly? installDate, int? cycleCount, DateOnly? replaceSchedule,
        string? status, string createdBy)
    {
        MdValueRules.Throw(MdValueRules.RfidHeatRating(heatRating));
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(
            "INSERT INTO dbo.MD_RfidTag(TagID,EPC,JigID,TagRole,HeatRating,MountPos," +
            "InstallDate,CycleCount,ReplaceSchedule,Status,CreatedBy)" +
            " VALUES(@I,@EP,@JI,@TR,@HR,@MP,@ID,@CC,@RS,@ST,@CB);", conn);
        cmd.Parameters.Add("@I",  SqlDbType.VarChar,  24).Value = tagId;
        cmd.Parameters.Add("@EP", SqlDbType.VarChar,  32).Value = (object?)epc            ?? DBNull.Value;
        cmd.Parameters.Add("@JI", SqlDbType.VarChar,  20).Value = (object?)jigId          ?? DBNull.Value;
        cmd.Parameters.Add("@TR", SqlDbType.VarChar,   6).Value = (object?)tagRole        ?? DBNull.Value;
        cmd.Parameters.Add("@HR", SqlDbType.Int).Value          = (object?)heatRating     ?? DBNull.Value;
        cmd.Parameters.Add("@MP", SqlDbType.NVarChar,  20).Value = (object?)mountPos       ?? DBNull.Value;
        cmd.Parameters.Add("@ID", SqlDbType.Date).Value         = installDate.HasValue    ? (object)installDate.Value.ToDateTime(TimeOnly.MinValue) : DBNull.Value;
        cmd.Parameters.Add("@CC", SqlDbType.Int).Value          = (object?)cycleCount     ?? DBNull.Value;
        cmd.Parameters.Add("@RS", SqlDbType.Date).Value         = replaceSchedule.HasValue ? (object)replaceSchedule.Value.ToDateTime(TimeOnly.MinValue) : DBNull.Value;
        cmd.Parameters.Add("@ST", SqlDbType.VarChar,  10).Value = (object?)status         ?? DBNull.Value;
        cmd.Parameters.Add("@CB", SqlDbType.VarChar,  20).Value = createdBy;
        cmd.ExecuteNonQuery();
    }

    public void UpdateRfidTag(string tagId, string? epc, string? jigId, string? tagRole,
        int? heatRating, string? mountPos,
        DateOnly? installDate, int? cycleCount, DateOnly? replaceSchedule,
        string? status, string modifiedBy)
    {
        MdValueRules.Throw(MdValueRules.RfidHeatRating(heatRating));
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(
            "UPDATE dbo.MD_RfidTag SET EPC=@EP,JigID=@JI,TagRole=@TR,HeatRating=@HR," +
            "MountPos=@MP,InstallDate=@ID,CycleCount=@CC,ReplaceSchedule=@RS,Status=@ST," +
            "ModifiedTS=SYSDATETIME(),ModifiedBy=@MB WHERE TagID=@I;", conn);
        cmd.Parameters.Add("@I",  SqlDbType.VarChar,  24).Value  = tagId;
        cmd.Parameters.Add("@EP", SqlDbType.VarChar,  32).Value  = (object?)epc            ?? DBNull.Value;
        cmd.Parameters.Add("@JI", SqlDbType.VarChar,  20).Value  = (object?)jigId          ?? DBNull.Value;
        cmd.Parameters.Add("@TR", SqlDbType.VarChar,   6).Value  = (object?)tagRole        ?? DBNull.Value;
        cmd.Parameters.Add("@HR", SqlDbType.Int).Value           = (object?)heatRating     ?? DBNull.Value;
        cmd.Parameters.Add("@MP", SqlDbType.NVarChar,  20).Value  = (object?)mountPos       ?? DBNull.Value;
        cmd.Parameters.Add("@ID", SqlDbType.Date).Value          = installDate.HasValue    ? (object)installDate.Value.ToDateTime(TimeOnly.MinValue) : DBNull.Value;
        cmd.Parameters.Add("@CC", SqlDbType.Int).Value           = (object?)cycleCount     ?? DBNull.Value;
        cmd.Parameters.Add("@RS", SqlDbType.Date).Value          = replaceSchedule.HasValue ? (object)replaceSchedule.Value.ToDateTime(TimeOnly.MinValue) : DBNull.Value;
        cmd.Parameters.Add("@ST", SqlDbType.VarChar,  10).Value  = (object?)status         ?? DBNull.Value;
        cmd.Parameters.Add("@MB", SqlDbType.VarChar,   20).Value = modifiedBy;
        cmd.ExecuteNonQuery();
    }

    const string RfidTagUsageSql = """
        IF NOT EXISTS (SELECT 1 FROM dbo.MD_RfidTag WITH (UPDLOCK, HOLDLOCK) WHERE TagID = @K) RETURN;
        IF OBJECT_ID('dbo.PNT_LineEvent')     IS NOT NULL INSERT @r SELECT TOP 1 'PNT', 'PNT_LineEvent'     FROM dbo.PNT_LineEvent     WHERE TagID = @K;
        IF OBJECT_ID('dbo.PNT_TagFailureLog') IS NOT NULL INSERT @r SELECT TOP 1 'PNT', 'PNT_TagFailureLog' FROM dbo.PNT_TagFailureLog WHERE TagID = @K;
        """;

    public List<UsageRef> RfidTagUsages(string tagId) => UsagesOf(RfidTagUsageSql, tagId, 24);

    public List<UsageRef> DeleteRfidTag(string tagId)
        => DeleteIfUnused(RfidTagUsageSql, "DELETE dbo.MD_RfidTag WHERE TagID = @K;", tagId, keyLength: 24);

    // ── MD_RalColor CRUD ─────────────────────────────────────────────
    public bool RalColorExists(string ralCode)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand("SELECT 1 FROM dbo.MD_RalColor WHERE RALCode=@C;", conn);
        cmd.Parameters.Add("@C", SqlDbType.VarChar, 12).Value = ralCode;
        return cmd.ExecuteScalar() is not null;
    }

    public void InsertRalColor(string ralCode, string? colorName, string? hexValue,
        string? currentPowderLot, int? cureTemp, int? cureDuration,
        int? electroV, decimal? particleUm, bool activeFlag, string createdBy)
    {
        MdValueRules.Throw(MdValueRules.RalCure(cureTemp, cureDuration, electroV));
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(
            "INSERT INTO dbo.MD_RalColor(RALCode,ColorName,HexValue,CurrentPowderLot," +
            "CureTemp,CureDuration,ElectroV,ParticleUm,ActiveFlag,CreatedBy)" +
            " VALUES(@C,@CN,@HV,@PL,@CT,@CD,@EV,@PU,@AF,@CB);", conn);
        cmd.Parameters.Add("@C",  SqlDbType.VarChar,   12).Value = ralCode;
        cmd.Parameters.Add("@CN", SqlDbType.NVarChar,  40).Value = (object?)colorName        ?? DBNull.Value;
        cmd.Parameters.Add("@HV", SqlDbType.VarChar,   7).Value  = (object?)hexValue         ?? DBNull.Value;
        cmd.Parameters.Add("@PL", SqlDbType.VarChar,  24).Value  = (object?)currentPowderLot ?? DBNull.Value;
        cmd.Parameters.Add("@CT", SqlDbType.Int).Value           = (object?)cureTemp         ?? DBNull.Value;
        cmd.Parameters.Add("@CD", SqlDbType.Int).Value           = (object?)cureDuration     ?? DBNull.Value;
        cmd.Parameters.Add("@EV", SqlDbType.Int).Value           = (object?)electroV         ?? DBNull.Value;
        cmd.Parameters.Add("@PU", SqlDbType.Decimal).Value       = (object?)RoundTo(particleUm, 1) ?? DBNull.Value;
        if (particleUm.HasValue) { cmd.Parameters["@PU"].Precision = 5; cmd.Parameters["@PU"].Scale = 1; }
        cmd.Parameters.Add("@AF", SqlDbType.Bit).Value           = activeFlag;
        cmd.Parameters.Add("@CB", SqlDbType.VarChar,  20).Value  = createdBy;
        cmd.ExecuteNonQuery();
    }

    public void UpdateRalColor(string ralCode, string? colorName, string? hexValue,
        string? currentPowderLot, int? cureTemp, int? cureDuration,
        int? electroV, decimal? particleUm, bool activeFlag, string modifiedBy)
    {
        MdValueRules.Throw(MdValueRules.RalCure(cureTemp, cureDuration, electroV));
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(
            "UPDATE dbo.MD_RalColor SET ColorName=@CN,HexValue=@HV,CurrentPowderLot=@PL," +
            "CureTemp=@CT,CureDuration=@CD,ElectroV=@EV,ParticleUm=@PU,ActiveFlag=@AF," +
            "ModifiedTS=SYSDATETIME(),ModifiedBy=@MB WHERE RALCode=@C;", conn);
        cmd.Parameters.Add("@C",  SqlDbType.VarChar,   12).Value  = ralCode;
        cmd.Parameters.Add("@CN", SqlDbType.NVarChar,  40).Value  = (object?)colorName        ?? DBNull.Value;
        cmd.Parameters.Add("@HV", SqlDbType.VarChar,   7).Value   = (object?)hexValue         ?? DBNull.Value;
        cmd.Parameters.Add("@PL", SqlDbType.VarChar,  24).Value   = (object?)currentPowderLot ?? DBNull.Value;
        cmd.Parameters.Add("@CT", SqlDbType.Int).Value            = (object?)cureTemp         ?? DBNull.Value;
        cmd.Parameters.Add("@CD", SqlDbType.Int).Value            = (object?)cureDuration     ?? DBNull.Value;
        cmd.Parameters.Add("@EV", SqlDbType.Int).Value            = (object?)electroV         ?? DBNull.Value;
        cmd.Parameters.Add("@PU", SqlDbType.Decimal).Value        = (object?)RoundTo(particleUm, 1) ?? DBNull.Value;
        if (particleUm.HasValue) { cmd.Parameters["@PU"].Precision = 5; cmd.Parameters["@PU"].Scale = 1; }
        cmd.Parameters.Add("@AF", SqlDbType.Bit).Value            = activeFlag;
        cmd.Parameters.Add("@MB", SqlDbType.VarChar,   20).Value  = modifiedBy;
        cmd.ExecuteNonQuery();
    }

    const string RalColorUsageSql = """
        IF NOT EXISTS (SELECT 1 FROM dbo.MD_RalColor WITH (UPDLOCK, HOLDLOCK) WHERE RALCode = @K) RETURN;
        IF OBJECT_ID('dbo.PNT_DailyPlan')           IS NOT NULL INSERT @r SELECT TOP 1 'PNT', 'PNT_DailyPlan'           FROM dbo.PNT_DailyPlan           WHERE RalColor = @K;
        IF OBJECT_ID('dbo.PNT_ShiftReportLineItem') IS NOT NULL INSERT @r SELECT TOP 1 'PNT', 'PNT_ShiftReportLineItem' FROM dbo.PNT_ShiftReportLineItem WHERE RalColor = @K;
        IF OBJECT_ID('dbo.PNT_VirtualLot')          IS NOT NULL INSERT @r SELECT TOP 1 'PNT', 'PNT_VirtualLot'          FROM dbo.PNT_VirtualLot          WHERE RalColor = @K;
        """;

    public List<UsageRef> RalColorUsages(string ralCode) => UsagesOf(RalColorUsageSql, ralCode, 12);

    public List<UsageRef> DeleteRalColor(string ralCode)
        => DeleteIfUnused(RalColorUsageSql, "DELETE dbo.MD_RalColor WHERE RALCode = @K;", ralCode, keyLength: 12);

    // ── MD_RfidReader CRUD ───────────────────────────────────────────
    public bool RfidReaderExists(string readerId)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand("SELECT 1 FROM dbo.MD_RfidReader WHERE ReaderID=@I;", conn);
        cmd.Parameters.Add("@I", SqlDbType.VarChar, 20).Value = readerId;
        return cmd.ExecuteScalar() is not null;
    }

    public void InsertRfidReader(string readerId, string? readerName, string? gateLocation,
        string? lineId, int? antennaCount, int? powerDbm, bool peTrigger,
        int? windowMs, string? ipAddress, string? firmwareVer, string? status, string createdBy)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(
            "INSERT INTO dbo.MD_RfidReader(ReaderID,ReaderName,GateLocation,LineID," +
            "AntennaCount,PowerDbm,PeTriggerFlag,WindowMs,IpAddress,FirmwareVer,Status,CreatedBy)" +
            " VALUES(@I,@RN,@GL,@LI,@AC,@PD,@PT,@WM,@IP,@FW,@ST,@CB);", conn);
        cmd.Parameters.Add("@I",  SqlDbType.VarChar,  20).Value = readerId;
        cmd.Parameters.Add("@RN", SqlDbType.NVarChar, 50).Value = (object?)readerName   ?? DBNull.Value;
        cmd.Parameters.Add("@GL", SqlDbType.VarChar,   4).Value = (object?)gateLocation ?? DBNull.Value;
        cmd.Parameters.Add("@LI", SqlDbType.VarChar,  20).Value = (object?)lineId       ?? DBNull.Value;
        cmd.Parameters.Add("@AC", SqlDbType.Int).Value          = (object?)antennaCount ?? DBNull.Value;
        cmd.Parameters.Add("@PD", SqlDbType.Int).Value          = (object?)powerDbm     ?? DBNull.Value;
        cmd.Parameters.Add("@PT", SqlDbType.Bit).Value          = peTrigger;
        cmd.Parameters.Add("@WM", SqlDbType.Int).Value          = (object?)windowMs     ?? DBNull.Value;
        cmd.Parameters.Add("@IP", SqlDbType.VarChar,  45).Value = (object?)ipAddress    ?? DBNull.Value;
        cmd.Parameters.Add("@FW", SqlDbType.VarChar,  16).Value = (object?)firmwareVer  ?? DBNull.Value;
        cmd.Parameters.Add("@ST", SqlDbType.VarChar,   8).Value = (object?)status       ?? DBNull.Value;
        cmd.Parameters.Add("@CB", SqlDbType.VarChar,  20).Value = createdBy;
        cmd.ExecuteNonQuery();
    }

    public void UpdateRfidReader(string readerId, string? readerName, string? gateLocation,
        string? lineId, int? antennaCount, int? powerDbm, bool peTrigger,
        int? windowMs, string? ipAddress, string? firmwareVer, string? status, string modifiedBy)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(
            "UPDATE dbo.MD_RfidReader SET ReaderName=@RN,GateLocation=@GL,LineID=@LI," +
            "AntennaCount=@AC,PowerDbm=@PD,PeTriggerFlag=@PT,WindowMs=@WM," +
            "IpAddress=@IP,FirmwareVer=@FW,Status=@ST," +
            "ModifiedTS=SYSDATETIME(),ModifiedBy=@MB WHERE ReaderID=@I;", conn);
        cmd.Parameters.Add("@I",  SqlDbType.VarChar,   20).Value  = readerId;
        cmd.Parameters.Add("@RN", SqlDbType.NVarChar,  50).Value  = (object?)readerName   ?? DBNull.Value;
        cmd.Parameters.Add("@GL", SqlDbType.VarChar,    4).Value  = (object?)gateLocation ?? DBNull.Value;
        cmd.Parameters.Add("@LI", SqlDbType.VarChar,   20).Value  = (object?)lineId       ?? DBNull.Value;
        cmd.Parameters.Add("@AC", SqlDbType.Int).Value            = (object?)antennaCount ?? DBNull.Value;
        cmd.Parameters.Add("@PD", SqlDbType.Int).Value            = (object?)powerDbm     ?? DBNull.Value;
        cmd.Parameters.Add("@PT", SqlDbType.Bit).Value            = peTrigger;
        cmd.Parameters.Add("@WM", SqlDbType.Int).Value            = (object?)windowMs     ?? DBNull.Value;
        cmd.Parameters.Add("@IP", SqlDbType.VarChar,   45).Value  = (object?)ipAddress    ?? DBNull.Value;
        cmd.Parameters.Add("@FW", SqlDbType.VarChar,   16).Value  = (object?)firmwareVer  ?? DBNull.Value;
        cmd.Parameters.Add("@ST", SqlDbType.VarChar,    8).Value  = (object?)status       ?? DBNull.Value;
        cmd.Parameters.Add("@MB", SqlDbType.VarChar,   20).Value  = modifiedBy;
        cmd.ExecuteNonQuery();
    }

    const string RfidReaderUsageSql = """
        IF NOT EXISTS (SELECT 1 FROM dbo.MD_RfidReader WITH (UPDLOCK, HOLDLOCK) WHERE ReaderID = @K) RETURN;
        IF OBJECT_ID('dbo.PNT_LineEvent')     IS NOT NULL INSERT @r SELECT TOP 1 'PNT', 'PNT_LineEvent'     FROM dbo.PNT_LineEvent     WHERE ReaderID = @K;
        IF OBJECT_ID('dbo.PNT_TagFailureLog') IS NOT NULL INSERT @r SELECT TOP 1 'PNT', 'PNT_TagFailureLog' FROM dbo.PNT_TagFailureLog WHERE ReaderID = @K;
        """;

    public List<UsageRef> RfidReaderUsages(string readerId) => UsagesOf(RfidReaderUsageSql, readerId);

    public List<UsageRef> DeleteRfidReader(string readerId)
        => DeleteIfUnused(RfidReaderUsageSql, "DELETE dbo.MD_RfidReader WHERE ReaderID = @K;", readerId);

    // ── MD_PackagingSpec CRUD ────────────────────────────────────────
    public bool PackagingSpecExists(string packSpecId)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand("SELECT 1 FROM dbo.MD_PackagingSpec WHERE PackSpecID=@I;", conn);
        cmd.Parameters.Add("@I", SqlDbType.VarChar, 20).Value = packSpecId;
        return cmd.ExecuteScalar() is not null;
    }

    public void InsertPackagingSpec(string packSpecId, string? itemId, string? packType,
        int? qtyPerInner, int? innerPerOuter, int? outerPerPallet,
        decimal? netWeightKg, decimal? grossWeightKg, string? dimLxWxH,
        bool returnableFlag, string? labelTemplateId, bool activeFlag, string createdBy)
    {
        MdValueRules.Throw(MdValueRules.Packaging(qtyPerInner, innerPerOuter, outerPerPallet, netWeightKg, grossWeightKg));
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(
            "INSERT INTO dbo.MD_PackagingSpec(PackSpecID,ItemID,PackType," +
            "QtyPerInner,InnerPerOuter,OuterPerPallet,NetWeightKg,GrossWeightKg," +
            "DimLxWxH,ReturnableFlag,LabelTemplateID,ActiveFlag,CreatedBy)" +
            " VALUES(@I,@II,@PT,@QI,@IO,@OP,@NW,@GW,@DIM,@RF,@LT,@AF,@CB);", conn);
        cmd.Parameters.Add("@I",   SqlDbType.VarChar,  20).Value = packSpecId;
        cmd.Parameters.Add("@II",  SqlDbType.VarChar,  20).Value = (object?)itemId          ?? DBNull.Value;
        cmd.Parameters.Add("@PT",  SqlDbType.VarChar,  12).Value = (object?)packType        ?? DBNull.Value;
        cmd.Parameters.Add("@QI",  SqlDbType.Int).Value          = (object?)qtyPerInner     ?? DBNull.Value;
        cmd.Parameters.Add("@IO",  SqlDbType.Int).Value          = (object?)innerPerOuter   ?? DBNull.Value;
        cmd.Parameters.Add("@OP",  SqlDbType.Int).Value          = (object?)outerPerPallet  ?? DBNull.Value;
        cmd.Parameters.Add("@NW",  SqlDbType.Decimal).Value      = (object?)netWeightKg     ?? DBNull.Value;
        if (netWeightKg.HasValue)   { cmd.Parameters["@NW"].Precision = 8; cmd.Parameters["@NW"].Scale = 3; }
        cmd.Parameters.Add("@GW",  SqlDbType.Decimal).Value      = (object?)grossWeightKg  ?? DBNull.Value;
        if (grossWeightKg.HasValue) { cmd.Parameters["@GW"].Precision = 8; cmd.Parameters["@GW"].Scale = 3; }
        cmd.Parameters.Add("@DIM", SqlDbType.VarChar,  30).Value = (object?)dimLxWxH       ?? DBNull.Value;
        cmd.Parameters.Add("@RF",  SqlDbType.Bit).Value          = returnableFlag;
        cmd.Parameters.Add("@LT",  SqlDbType.VarChar,  20).Value = (object?)labelTemplateId ?? DBNull.Value;
        cmd.Parameters.Add("@AF",  SqlDbType.Bit).Value          = activeFlag;
        cmd.Parameters.Add("@CB",  SqlDbType.VarChar,  20).Value = createdBy;
        cmd.ExecuteNonQuery();
    }

    public void UpdatePackagingSpec(string packSpecId, string? itemId, string? packType,
        int? qtyPerInner, int? innerPerOuter, int? outerPerPallet,
        decimal? netWeightKg, decimal? grossWeightKg, string? dimLxWxH,
        bool returnableFlag, string? labelTemplateId, bool activeFlag, string modifiedBy)
    {
        MdValueRules.Throw(MdValueRules.Packaging(qtyPerInner, innerPerOuter, outerPerPallet, netWeightKg, grossWeightKg));
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(
            "UPDATE dbo.MD_PackagingSpec SET ItemID=@II,PackType=@PT," +
            "QtyPerInner=@QI,InnerPerOuter=@IO,OuterPerPallet=@OP," +
            "NetWeightKg=@NW,GrossWeightKg=@GW,DimLxWxH=@DIM," +
            "ReturnableFlag=@RF,LabelTemplateID=@LT,ActiveFlag=@AF," +
            "ModifiedTS=SYSDATETIME(),ModifiedBy=@MB WHERE PackSpecID=@I;", conn);
        cmd.Parameters.Add("@I",   SqlDbType.VarChar,   20).Value  = packSpecId;
        cmd.Parameters.Add("@II",  SqlDbType.VarChar,   20).Value  = (object?)itemId          ?? DBNull.Value;
        cmd.Parameters.Add("@PT",  SqlDbType.VarChar,   12).Value  = (object?)packType        ?? DBNull.Value;
        cmd.Parameters.Add("@QI",  SqlDbType.Int).Value            = (object?)qtyPerInner     ?? DBNull.Value;
        cmd.Parameters.Add("@IO",  SqlDbType.Int).Value            = (object?)innerPerOuter   ?? DBNull.Value;
        cmd.Parameters.Add("@OP",  SqlDbType.Int).Value            = (object?)outerPerPallet  ?? DBNull.Value;
        cmd.Parameters.Add("@NW",  SqlDbType.Decimal).Value        = (object?)netWeightKg     ?? DBNull.Value;
        if (netWeightKg.HasValue)   { cmd.Parameters["@NW"].Precision = 8; cmd.Parameters["@NW"].Scale = 3; }
        cmd.Parameters.Add("@GW",  SqlDbType.Decimal).Value        = (object?)grossWeightKg  ?? DBNull.Value;
        if (grossWeightKg.HasValue) { cmd.Parameters["@GW"].Precision = 8; cmd.Parameters["@GW"].Scale = 3; }
        cmd.Parameters.Add("@DIM", SqlDbType.VarChar,   30).Value  = (object?)dimLxWxH       ?? DBNull.Value;
        cmd.Parameters.Add("@RF",  SqlDbType.Bit).Value            = returnableFlag;
        cmd.Parameters.Add("@LT",  SqlDbType.VarChar,   20).Value  = (object?)labelTemplateId ?? DBNull.Value;
        cmd.Parameters.Add("@AF",  SqlDbType.Bit).Value            = activeFlag;
        cmd.Parameters.Add("@MB",  SqlDbType.VarChar,   20).Value  = modifiedBy;
        cmd.ExecuteNonQuery();
    }

    public void DeletePackagingSpec(string packSpecId)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand("DELETE FROM dbo.MD_PackagingSpec WHERE PackSpecID=@I;", conn);
        cmd.Parameters.Add("@I", SqlDbType.VarChar, 20).Value = packSpecId;
        cmd.ExecuteNonQuery();
    }

    // ── MD_LabelTemplate CRUD ────────────────────────────────────────
    public bool LabelTemplateExists(string id)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand("SELECT 1 FROM dbo.MD_LabelTemplate WHERE LabelTemplateID=@I;", conn);
        cmd.Parameters.Add("@I", SqlDbType.VarChar, 20).Value = id;
        return cmd.ExecuteScalar() is not null;
    }

    public void InsertLabelTemplate(string id, string? templateName, string? labelType,
        string? paperSize, string? barcodeType, string? customerId,
        int? version, string? printerModel, bool activeFlag, string createdBy)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(
            "INSERT INTO dbo.MD_LabelTemplate(LabelTemplateID,TemplateName,LabelType," +
            "PaperSize,BarcodeType,CustomerID,Version,PrinterModel,ActiveFlag,CreatedBy)" +
            " VALUES(@I,@TN,@LT,@PS,@BT,@CI,@VER,@PM,@AF,@CB);", conn);
        cmd.Parameters.Add("@I",   SqlDbType.VarChar,   20).Value = id;
        cmd.Parameters.Add("@TN",  SqlDbType.NVarChar,  60).Value = (object?)templateName ?? DBNull.Value;
        cmd.Parameters.Add("@LT",  SqlDbType.VarChar,   12).Value = (object?)labelType    ?? DBNull.Value;
        cmd.Parameters.Add("@PS",  SqlDbType.VarChar,   12).Value = (object?)paperSize    ?? DBNull.Value;
        cmd.Parameters.Add("@BT",  SqlDbType.VarChar,   12).Value = (object?)barcodeType  ?? DBNull.Value;
        cmd.Parameters.Add("@CI",  SqlDbType.VarChar,   20).Value = (object?)customerId   ?? DBNull.Value;
        cmd.Parameters.Add("@VER", SqlDbType.Int).Value           = (object?)version      ?? DBNull.Value;
        cmd.Parameters.Add("@PM",  SqlDbType.VarChar,   30).Value = (object?)printerModel ?? DBNull.Value;
        cmd.Parameters.Add("@AF",  SqlDbType.Bit).Value           = activeFlag;
        cmd.Parameters.Add("@CB",  SqlDbType.VarChar,   20).Value = createdBy;
        cmd.ExecuteNonQuery();
    }

    public void UpdateLabelTemplate(string id, string? templateName, string? labelType,
        string? paperSize, string? barcodeType, string? customerId,
        int? version, string? printerModel, bool activeFlag, string modifiedBy)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(
            "UPDATE dbo.MD_LabelTemplate SET TemplateName=@TN,LabelType=@LT," +
            "PaperSize=@PS,BarcodeType=@BT,CustomerID=@CI,Version=@VER," +
            "PrinterModel=@PM,ActiveFlag=@AF," +
            "ModifiedTS=SYSDATETIME(),ModifiedBy=@MB WHERE LabelTemplateID=@I;", conn);
        cmd.Parameters.Add("@I",   SqlDbType.VarChar,   20).Value  = id;
        cmd.Parameters.Add("@TN",  SqlDbType.NVarChar,  60).Value  = (object?)templateName ?? DBNull.Value;
        cmd.Parameters.Add("@LT",  SqlDbType.VarChar,   12).Value  = (object?)labelType    ?? DBNull.Value;
        cmd.Parameters.Add("@PS",  SqlDbType.VarChar,   12).Value  = (object?)paperSize    ?? DBNull.Value;
        cmd.Parameters.Add("@BT",  SqlDbType.VarChar,   12).Value  = (object?)barcodeType  ?? DBNull.Value;
        cmd.Parameters.Add("@CI",  SqlDbType.VarChar,   20).Value  = (object?)customerId   ?? DBNull.Value;
        cmd.Parameters.Add("@VER", SqlDbType.Int).Value            = (object?)version      ?? DBNull.Value;
        cmd.Parameters.Add("@PM",  SqlDbType.VarChar,   30).Value  = (object?)printerModel ?? DBNull.Value;
        cmd.Parameters.Add("@AF",  SqlDbType.Bit).Value            = activeFlag;
        cmd.Parameters.Add("@MB",  SqlDbType.VarChar,   20).Value  = modifiedBy;
        cmd.ExecuteNonQuery();
    }

    const string LabelTemplateUsageSql = """
        IF NOT EXISTS (SELECT 1 FROM dbo.MD_LabelTemplate WITH (UPDLOCK, HOLDLOCK) WHERE LabelTemplateID = @K) RETURN;
        INSERT @r SELECT 'PACKSPEC', PackSpecID FROM dbo.MD_PackagingSpec WHERE LabelTemplateID = @K;
        """;

    public List<UsageRef> LabelTemplateUsages(string id) => UsagesOf(LabelTemplateUsageSql, id);

    public List<UsageRef> DeleteLabelTemplate(string id)
        => DeleteIfUnused(LabelTemplateUsageSql, "DELETE dbo.MD_LabelTemplate WHERE LabelTemplateID = @K;", id);

    // ── MD_ReasonCode CRUD ───────────────────────────────────────────
    public bool ReasonCodeExists(string code)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand("SELECT 1 FROM dbo.MD_ReasonCode WHERE ReasonCode=@C;", conn);
        cmd.Parameters.Add("@C", SqlDbType.VarChar, 16).Value = code;
        return cmd.ExecuteScalar() is not null;
    }

    public void InsertReasonCode(string code, string? reasonName, string? reasonType,
        string? moduleCode, bool requiresComment, bool plannedFlag,
        int? displayOrder, string? description, bool activeFlag, string createdBy)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(
            "INSERT INTO dbo.MD_ReasonCode(ReasonCode,ReasonName,ReasonType," +
            "ModuleCode,RequiresComment,PlannedFlag,DisplayOrder,Description,ActiveFlag,CreatedBy)" +
            " VALUES(@C,@RN,@RT,@AM,@RC2,@PF,@DO,@DESC,@AF,@CB);", conn);
        cmd.Parameters.Add("@C",    SqlDbType.VarChar,   16).Value = code;
        cmd.Parameters.Add("@RN",   SqlDbType.NVarChar,  60).Value = (object?)reasonName      ?? DBNull.Value;
        cmd.Parameters.Add("@RT",   SqlDbType.VarChar,   12).Value = (object?)reasonType      ?? DBNull.Value;
        cmd.Parameters.Add("@AM",   SqlDbType.VarChar,   10).Value = (object?)moduleCode ?? DBNull.Value;
        cmd.Parameters.Add("@RC2",  SqlDbType.Bit).Value           = requiresComment;
        cmd.Parameters.Add("@PF",   SqlDbType.Bit).Value           = plannedFlag;
        cmd.Parameters.Add("@DO",   SqlDbType.Int).Value           = (object?)displayOrder   ?? DBNull.Value;
        cmd.Parameters.Add("@DESC", SqlDbType.NVarChar, 120).Value = (object?)description    ?? DBNull.Value;
        cmd.Parameters.Add("@AF",   SqlDbType.Bit).Value           = activeFlag;
        cmd.Parameters.Add("@CB",   SqlDbType.VarChar,   20).Value = createdBy;
        cmd.ExecuteNonQuery();
    }

    public void UpdateReasonCode(string code, string? reasonName, string? reasonType,
        string? moduleCode, bool requiresComment, bool plannedFlag,
        int? displayOrder, string? description, bool activeFlag, string modifiedBy)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(
            "UPDATE dbo.MD_ReasonCode SET ReasonName=@RN,ReasonType=@RT," +
            "ModuleCode=@AM,RequiresComment=@RC2,PlannedFlag=@PF," +
            "DisplayOrder=@DO,Description=@DESC,ActiveFlag=@AF," +
            "ModifiedTS=SYSDATETIME(),ModifiedBy=@MB WHERE ReasonCode=@C;", conn);
        cmd.Parameters.Add("@C",    SqlDbType.VarChar,   16).Value  = code;
        cmd.Parameters.Add("@RN",   SqlDbType.NVarChar,  60).Value  = (object?)reasonName      ?? DBNull.Value;
        cmd.Parameters.Add("@RT",   SqlDbType.VarChar,   12).Value  = (object?)reasonType      ?? DBNull.Value;
        cmd.Parameters.Add("@AM",   SqlDbType.VarChar,   10).Value  = (object?)moduleCode ?? DBNull.Value;
        cmd.Parameters.Add("@RC2",  SqlDbType.Bit).Value            = requiresComment;
        cmd.Parameters.Add("@PF",   SqlDbType.Bit).Value            = plannedFlag;
        cmd.Parameters.Add("@DO",   SqlDbType.Int).Value            = (object?)displayOrder   ?? DBNull.Value;
        cmd.Parameters.Add("@DESC", SqlDbType.NVarChar, 120).Value  = (object?)description    ?? DBNull.Value;
        cmd.Parameters.Add("@AF",   SqlDbType.Bit).Value            = activeFlag;
        cmd.Parameters.Add("@MB",   SqlDbType.VarChar,   20).Value  = modifiedBy;
        cmd.ExecuteNonQuery();
    }

    // 사유 코드를 읽는 곳 — MD-028 시간 패턴 구간 사유, PP-DTL 비가동 원인(CauseCode)
    const string ReasonCodeUsageSql = """
        IF NOT EXISTS (SELECT 1 FROM dbo.MD_ReasonCode WITH (UPDLOCK, HOLDLOCK) WHERE ReasonCode = @K) RETURN;
        INSERT @r SELECT DISTINCT 'PATTERN', PatternID FROM dbo.MD_LineTimeSegment WHERE ReasonCode = @K;
        INSERT @r SELECT 'DOWNTIME', ISNULL(LineID, '-') + ' ' + CONVERT(varchar(16), StartTS, 120)
            FROM dbo.PP_LineDowntimeLog WHERE CauseCode = @K;
        """;

    public List<UsageRef> ReasonCodeUsages(string code) => UsagesOf(ReasonCodeUsageSql, code, 16);

    public List<UsageRef> DeleteReasonCode(string code)
        => DeleteIfUnused(ReasonCodeUsageSql, "DELETE dbo.MD_ReasonCode WHERE ReasonCode = @K;", code, keyLength: 16);

    // ── MD_SparePart CRUD ────────────────────────────────────────────
    public bool SparePartExists(string partNo)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand("SELECT 1 FROM dbo.MD_SparePart WHERE PartNo=@P;", conn);
        cmd.Parameters.Add("@P", SqlDbType.VarChar, 20).Value = partNo;
        return cmd.ExecuteScalar() is not null;
    }

    /// <summary>예비품번호 채번 규칙: EOS-SP-{분류}{적용설비}-{yy}{순번4}. 분류·적용설비·연도별로 0001 부터.</summary>
    private static string SparePartNoPrefix(string category, string applicableEquip) =>
        $"EOS-SP-{category}{applicableEquip}-{DbClock.Today:yy}";

    // 순번 9999 는 PDA 테스트 고정 데이터(PDA_SCHEMA.sql 이 EOS-SP-K9-269999 를 시드)라 MAX 에서 뺀다 — 포함하면 다음 순번이 10000 이 되어
    // 17자 번호가 VARCHAR(16) 파라미터에서 조용히 잘려 'EOS-SP-K9-261000' 같은 깨진 번호가 등록됐다(2026-09-16 실제 발생).
    private const string NextSparePartSeqSql = """
        SELECT ISNULL(MAX(TRY_CAST(RIGHT(SparePartNo, 4) AS int)), 0) + 1
        FROM   dbo.MD_SparePart {0}
        WHERE  SparePartNo LIKE @Pfx + '%' AND LEN(SparePartNo) = 16 AND RIGHT(SparePartNo, 4) <> '9999';
        """;

    private const int SparePartSeqMax = 9998;

    /// <summary>순번을 4자리로 — 범위를 넘으면 잘린 번호를 만들지 않고 막는다.</summary>
    private static string SparePartNoOf(string pfx, int seq) =>
        seq is >= 1 and <= SparePartSeqMax ? pfx + seq.ToString("D4")
        : throw new InvalidOperationException($"SparePartNo sequence exhausted for {pfx} (max {SparePartSeqMax}).");

    /// <summary>다음 예비품번호 미리보기(잠금 없음). 실제 번호는 InsertSparePart 가 트랜잭션 안에서 다시 정한다.</summary>
    public string NextSparePartNo(string category, string applicableEquip)
    {
        var pfx = SparePartNoPrefix(category, applicableEquip);
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(string.Format(NextSparePartSeqSql, ""), conn);
        cmd.Parameters.Add("@Pfx", SqlDbType.VarChar, 16).Value = pfx;
        return SparePartNoOf(pfx, Convert.ToInt32(cmd.ExecuteScalar()));
    }

    /// <summary>
    /// 예비품 등록. SparePartNo 는 같은 트랜잭션에서 채번(UPDLOCK/HOLDLOCK 으로 동시 등록 시 중복 방지)해 돌려준다.
    /// 분류·적용설비는 번호의 일부라 필수.
    /// </summary>
    public string InsertSparePart(string partNo, string? partName, string? category, string? applicableEquip,
        decimal? unitCost, string? uom,
        int? safetyStock, int? reorderPoint, int? reorderQty, int? leadTimeDays,
        string? supplierId, bool activeFlag, string createdBy, byte[]? image = null,
        string? zoneCode = null, string? slot = null, string? maker = null, string? extraLocation = null,
        int initialQty = 0, string? initialNote = null)
    {
        (slot, extraLocation) = NormalizeSpareLocation(zoneCode, slot, extraLocation);
        if (initialQty < 0) throw new ArgumentException("Initial stock cannot be negative.");
        if (category is not { Length: 1 } || applicableEquip is not { Length: 1 })
            throw new ArgumentException("Category and ApplicableEquip must be single-character codes to generate SparePartNo.");
        var pfx = SparePartNoPrefix(category, applicableEquip);

        using var conn = _factory.OpenConnection();
        using var tx   = conn.BeginTransaction();
        try
        {
            string spNo;
            using (var seq = new SqlCommand(string.Format(NextSparePartSeqSql, "WITH (UPDLOCK, HOLDLOCK)"), conn, tx))
            {
                seq.Parameters.Add("@Pfx", SqlDbType.VarChar, 16).Value = pfx;
                spNo = SparePartNoOf(pfx, Convert.ToInt32(seq.ExecuteScalar()));
            }

            using var cmd = new SqlCommand(
                "INSERT INTO dbo.MD_SparePart(SparePartNo,PartNo,PartName,Category,ApplicableEquip,UnitCost,SparePartImage,UOM," +
                "SafetyStock,ReorderPoint,ReorderQty,LeadTimeDays,Maker,SupplierID,ActiveFlag,CreatedBy,ZoneCode,Slot,ExtraLocation)" +
                " VALUES(@SP,@P,@PN,@CAT,@EQ,@UC,@IMG,@UOM,@SS,@RP,@RQ,@LT,@MK,@SI,@AF,@CB,@ZC,@SLT,@XL);", conn, tx);
            cmd.Parameters.Add("@XL",  SqlDbType.NVarChar,  60).Value = (object?)extraLocation ?? DBNull.Value;
            cmd.Parameters.Add("@IMG", SqlDbType.VarBinary, -1).Value = (object?)image ?? DBNull.Value;
            cmd.Parameters.Add("@MK",  SqlDbType.NVarChar, 100).Value = (object?)maker ?? DBNull.Value;
            cmd.Parameters.Add("@ZC",  SqlDbType.VarChar,   20).Value = (object?)zoneCode ?? DBNull.Value;
            cmd.Parameters.Add("@SLT", SqlDbType.VarChar,    5).Value = (object?)slot     ?? DBNull.Value;
            cmd.Parameters.Add("@SP",  SqlDbType.VarChar,   16).Value = spNo;
            cmd.Parameters.Add("@P",   SqlDbType.VarChar,   20).Value = partNo;
            cmd.Parameters.Add("@PN",  SqlDbType.NVarChar,  60).Value = (object?)partName    ?? DBNull.Value;
            cmd.Parameters.Add("@CAT", SqlDbType.VarChar,    1).Value = category;
            cmd.Parameters.Add("@EQ",  SqlDbType.VarChar,    1).Value = applicableEquip;
        cmd.Parameters.Add("@UC",  SqlDbType.Decimal).Value       = (object?)unitCost    ?? DBNull.Value;
        if (unitCost.HasValue) { cmd.Parameters["@UC"].Precision = 12; cmd.Parameters["@UC"].Scale = 2; }
        cmd.Parameters.Add("@UOM", SqlDbType.VarChar,   10).Value = (object?)uom         ?? DBNull.Value;
        cmd.Parameters.Add("@SS",  SqlDbType.Int).Value           = (object?)safetyStock ?? DBNull.Value;
        cmd.Parameters.Add("@RP",  SqlDbType.Int).Value           = (object?)reorderPoint ?? DBNull.Value;
        cmd.Parameters.Add("@RQ",  SqlDbType.Int).Value           = (object?)reorderQty  ?? DBNull.Value;
        cmd.Parameters.Add("@LT",  SqlDbType.Int).Value           = (object?)leadTimeDays ?? DBNull.Value;
        cmd.Parameters.Add("@SI",  SqlDbType.VarChar,   20).Value = (object?)supplierId  ?? DBNull.Value;
            cmd.Parameters.Add("@AF",  SqlDbType.Bit).Value           = activeFlag;
            cmd.Parameters.Add("@CB",  SqlDbType.VarChar,   20).Value = createdBy;
            cmd.ExecuteNonQuery();

            // 초기 재고는 마스터에 바로 쓰지 않고 입고(IN) 이력과 같이 남긴다 — MntRepository.AdjustSparePartStock 과 같은 행 모양.
            // 같은 트랜잭션이라 이력이 실패하면 부품도 등록되지 않는다(10-12 — 전에는 따로 커밋돼 재고 0 인 부품만 남을 수 있었다)
            if (initialQty > 0)
            {
                using var stock = new SqlCommand("""
                    UPDATE dbo.MD_SparePart SET OnHandQty = @Q WHERE SparePartNo = @SP;
                    INSERT INTO dbo.MNT_SparePartsTxn (SparePartNo, MoveType, Qty, BalanceBefore, BalanceAfter, RefType, RefID, Note, TxnAt, ActorID, CreatedBy, CreatedTS)
                    VALUES (@SP, 'IN', @Q, 0, @Q, 'ADJ', NULL, @Note, SYSDATETIME(), @Actor, @By, SYSDATETIME());
                    """, conn, tx);
                stock.Parameters.Add("@SP",    SqlDbType.VarChar,   16).Value = spNo;
                stock.Parameters.Add("@Q",     SqlDbType.Int).Value           = initialQty;
                stock.Parameters.Add("@Note",  SqlDbType.NVarChar, 500).Value = (object?)initialNote ?? DBNull.Value;
                stock.Parameters.Add("@Actor", SqlDbType.NVarChar, 450).Value = createdBy;
                stock.Parameters.Add("@By",    SqlDbType.VarChar,   20).Value = createdBy;
                stock.ExecuteNonQuery();
            }
            tx.Commit();
            return spNo;
        }
        catch { tx.Rollback(); throw; }
    }

    /// <summary>
    /// 키는 SparePartNo. PartNo 는 속성이라 수정 대상이 아니고(고유 인덱스), 현재고(OnHandQty)는 입출고로만 바뀐다.
    /// 분류·적용설비도 바꾸지 않는다 — 예비품번호 EOS-SP-{분류}{적용설비}-… 에 들어간 값이라 바꾸면 번호와 어긋난다.
    /// 이미지는 imageChanged 일 때만 같은 UPDATE 에서 바꾼다(null 이면 제거) — 매 수정마다 바이트를 보내지 않으면서 한 번에 저장되게(10-12).
    /// </summary>
    public void UpdateSparePart(string sparePartNo, string? partName,
        decimal? unitCost, string? uom,
        int? safetyStock, int? reorderPoint, int? reorderQty, int? leadTimeDays,
        string? supplierId, bool activeFlag, string modifiedBy,
        string? zoneCode = null, string? slot = null, string? maker = null, string? extraLocation = null,
        bool imageChanged = false, byte[]? image = null)
    {
        (slot, extraLocation) = NormalizeSpareLocation(zoneCode, slot, extraLocation);
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(
            "UPDATE dbo.MD_SparePart SET PartName=@PN,UnitCost=@UC,UOM=@UOM," +
            "SafetyStock=@SS,ReorderPoint=@RP,ReorderQty=@RQ,LeadTimeDays=@LT,Maker=@MK," +
            "SupplierID=@SI,ActiveFlag=@AF,ZoneCode=@ZC,Slot=@SLT,ExtraLocation=@XL," +
            "SparePartImage=CASE WHEN @IC=1 THEN @IMG ELSE SparePartImage END," +
            "ModifiedTS=SYSDATETIME(),ModifiedBy=@MB WHERE SparePartNo=@P;", conn);
        cmd.Parameters.Add("@IC",  SqlDbType.Bit).Value            = imageChanged;
        cmd.Parameters.Add("@IMG", SqlDbType.VarBinary, -1).Value  = imageChanged && image is not null ? image : DBNull.Value;
        cmd.Parameters.Add("@P",   SqlDbType.VarChar,   16).Value  = sparePartNo;
        cmd.Parameters.Add("@XL",  SqlDbType.NVarChar,  60).Value  = (object?)extraLocation ?? DBNull.Value;
        cmd.Parameters.Add("@MK",  SqlDbType.NVarChar, 100).Value  = (object?)maker ?? DBNull.Value;
        cmd.Parameters.Add("@ZC",  SqlDbType.VarChar,   20).Value  = (object?)zoneCode ?? DBNull.Value;
        cmd.Parameters.Add("@SLT", SqlDbType.VarChar,    5).Value  = (object?)slot     ?? DBNull.Value;
        cmd.Parameters.Add("@PN",  SqlDbType.NVarChar,  60).Value  = (object?)partName    ?? DBNull.Value;
        cmd.Parameters.Add("@UC",  SqlDbType.Decimal).Value        = (object?)unitCost    ?? DBNull.Value;
        if (unitCost.HasValue) { cmd.Parameters["@UC"].Precision = 12; cmd.Parameters["@UC"].Scale = 2; }
        cmd.Parameters.Add("@UOM", SqlDbType.VarChar,   10).Value  = (object?)uom         ?? DBNull.Value;
        cmd.Parameters.Add("@SS",  SqlDbType.Int).Value            = (object?)safetyStock ?? DBNull.Value;
        cmd.Parameters.Add("@RP",  SqlDbType.Int).Value            = (object?)reorderPoint ?? DBNull.Value;
        cmd.Parameters.Add("@RQ",  SqlDbType.Int).Value            = (object?)reorderQty  ?? DBNull.Value;
        cmd.Parameters.Add("@LT",  SqlDbType.Int).Value            = (object?)leadTimeDays ?? DBNull.Value;
        cmd.Parameters.Add("@SI",  SqlDbType.VarChar,   20).Value  = (object?)supplierId  ?? DBNull.Value;
        cmd.Parameters.Add("@AF",  SqlDbType.Bit).Value            = activeFlag;
        cmd.Parameters.Add("@MB",  SqlDbType.VarChar,   20).Value  = modifiedBy;
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// 입출고 이력(MNT_SparePartsTxn)이 있으면 InvalidOperationException — 화면은 비활성 처리를 안내한다.
    /// MNT_SparePartsTxn.SparePartNo 는 FK 없는 논리 참조라 고아 이력을 막는 책임이 여기 있다.
    /// </summary>
    public void DeleteSparePart(string sparePartNo)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand("""
            IF EXISTS (SELECT 1 FROM dbo.MNT_SparePartsTxn WHERE SparePartNo = @P)
                SELECT 1;
            ELSE IF EXISTS (SELECT 1 FROM dbo.MD_PmTemplateStep WHERE RequiredSparePartNo = @P)
                SELECT 2;
            ELSE
            BEGIN
                DELETE FROM dbo.MD_SparePart WHERE SparePartNo = @P;
                SELECT 0;
            END
            """, conn);
        cmd.Parameters.Add("@P", SqlDbType.VarChar, 16).Value = sparePartNo;
        switch (Convert.ToInt32(cmd.ExecuteScalar()))
        {
            case 1: throw new InvalidOperationException($"{sparePartNo} has stock transactions and cannot be deleted.");
            case 2: throw new InvalidOperationException($"{sparePartNo} is used by a PM template step (MD-027) and cannot be deleted.");
        }
    }

    // ── MD_PmTemplate CRUD ───────────────────────────────────────────
    public bool PmTemplateExists(string id)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand("SELECT 1 FROM dbo.MD_PmTemplate WHERE PMTemplateID=@I;", conn);
        cmd.Parameters.Add("@I", SqlDbType.VarChar, 20).Value = id;
        return cmd.ExecuteScalar() is not null;
    }

    public void InsertPmTemplate(string id, string? templateName, string? equipType,
        string? cycleBasis, int? intervalValue, string? intervalUnit,
        int? stdDurationMin, bool safetyLoto, bool activeFlag, string createdBy)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(
            "INSERT INTO dbo.MD_PmTemplate(PMTemplateID,TemplateName,EquipType," +
            "CycleBasis,IntervalValue,IntervalUnit,StdDurationMin,SafetyLOTOFlag,ActiveFlag,CreatedBy)" +
            " VALUES(@I,@TN,@ET,@CB2,@IV,@IU,@SD,@SL,@AF,@CB);", conn);
        cmd.Parameters.Add("@I",   SqlDbType.VarChar,   20).Value = id;
        cmd.Parameters.Add("@TN",  SqlDbType.NVarChar,  60).Value = (object?)templateName  ?? DBNull.Value;
        cmd.Parameters.Add("@ET",  SqlDbType.VarChar,   16).Value = (object?)equipType     ?? DBNull.Value;
        cmd.Parameters.Add("@CB2", SqlDbType.VarChar,   10).Value = (object?)cycleBasis    ?? DBNull.Value;
        cmd.Parameters.Add("@IV",  SqlDbType.Int).Value           = (object?)intervalValue ?? DBNull.Value;
        cmd.Parameters.Add("@IU",  SqlDbType.VarChar,    8).Value = (object?)intervalUnit  ?? DBNull.Value;
        cmd.Parameters.Add("@SD",  SqlDbType.Int).Value           = (object?)stdDurationMin ?? DBNull.Value;
        cmd.Parameters.Add("@SL",  SqlDbType.Bit).Value           = safetyLoto;
        cmd.Parameters.Add("@AF",  SqlDbType.Bit).Value           = activeFlag;
        cmd.Parameters.Add("@CB",  SqlDbType.VarChar,   20).Value = createdBy;
        cmd.ExecuteNonQuery();
    }

    public void UpdatePmTemplate(string id, string? templateName, string? equipType,
        string? cycleBasis, int? intervalValue, string? intervalUnit,
        int? stdDurationMin, bool safetyLoto, bool activeFlag, string modifiedBy)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(
            "UPDATE dbo.MD_PmTemplate SET TemplateName=@TN,EquipType=@ET," +
            "CycleBasis=@CB2,IntervalValue=@IV,IntervalUnit=@IU," +
            "StdDurationMin=@SD,SafetyLOTOFlag=@SL,ActiveFlag=@AF," +
            "ModifiedTS=SYSDATETIME(),ModifiedBy=@MB WHERE PMTemplateID=@I;", conn);
        cmd.Parameters.Add("@I",   SqlDbType.VarChar,   20).Value  = id;
        cmd.Parameters.Add("@TN",  SqlDbType.NVarChar,  60).Value  = (object?)templateName  ?? DBNull.Value;
        cmd.Parameters.Add("@ET",  SqlDbType.VarChar,   16).Value  = (object?)equipType     ?? DBNull.Value;
        cmd.Parameters.Add("@CB2", SqlDbType.VarChar,   10).Value  = (object?)cycleBasis    ?? DBNull.Value;
        cmd.Parameters.Add("@IV",  SqlDbType.Int).Value            = (object?)intervalValue ?? DBNull.Value;
        cmd.Parameters.Add("@IU",  SqlDbType.VarChar,    8).Value  = (object?)intervalUnit  ?? DBNull.Value;
        cmd.Parameters.Add("@SD",  SqlDbType.Int).Value            = (object?)stdDurationMin ?? DBNull.Value;
        cmd.Parameters.Add("@SL",  SqlDbType.Bit).Value            = safetyLoto;
        cmd.Parameters.Add("@AF",  SqlDbType.Bit).Value            = activeFlag;
        cmd.Parameters.Add("@MB",  SqlDbType.VarChar,   20).Value  = modifiedBy;
        cmd.ExecuteNonQuery();
    }

    public int PmTemplateStepCount(string id)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand("SELECT COUNT(*) FROM dbo.MD_PmTemplateStep WHERE PMTemplateID = @I;", conn);
        cmd.Parameters.Add("@I", SqlDbType.VarChar, 20).Value = id;
        return (int)cmd.ExecuteScalar()!;
    }

    /// <summary>템플릿을 참조하는 곳은 자기 점검 단계뿐이라 단계와 함께 한 트랜잭션으로 지운다(FK 가 없어 단계가 고아로 남던 것).</summary>
    // 사용처 = 취소되지 않은 PM 일정·끝나지 않은 보전 작업지시. 끝난 작업지시는 점검 항목을 발행 때 복사해 두어 템플릿이 없어도 된다
    const string PmTemplateUsageSql = """
        IF NOT EXISTS (SELECT 1 FROM dbo.MD_PmTemplate WITH (UPDLOCK, HOLDLOCK) WHERE PMTemplateID = @K) RETURN;
        INSERT @r SELECT 'PM',  ISNULL(PMPlanNumber, CAST(PMScheduleID AS varchar(20))) FROM dbo.MNT_PMSchedule
            WHERE ChecklistID = @K AND ISNULL(Status, '') <> 'CANCELLED';
        INSERT @r SELECT 'MWO', ISNULL(WoNumber, CAST(WorkOrderID AS varchar(20))) FROM dbo.MNT_WorkOrder
            WHERE ChecklistID = @K AND Status NOT IN ('COMPLETED', 'CLOSED');
        """;

    public List<UsageRef> PmTemplateUsages(string id) => UsagesOf(PmTemplateUsageSql, id);

    /// <summary>쓰이지 않으면 점검 단계와 함께 지우고 빈 목록, 쓰이면 지우지 않고 그 목록을 돌려준다.</summary>
    public List<UsageRef> DeletePmTemplate(string id)
        => DeleteIfUnused(PmTemplateUsageSql, """
            DELETE dbo.MD_PmTemplateStep WHERE PMTemplateID = @K;
            DELETE dbo.MD_PmTemplate     WHERE PMTemplateID = @K;
            """, id);

    // ── MD_PmTemplateStep CRUD ───────────────────────────────────────
    // 필요 예비품이 마스터에 없으면 0행 — 호출자가 거부 메시지를 낸다(FK 없음, 정합성은 저장소 책임)
    public string InsertPmTemplateStep(string templateId, int? stepSeq, string? stepDescription,
        string? acceptanceCriteria, string? requiredSparePartNo, int? requiredQty, int? stepDurationMin, string createdBy)
    {
        var (part, qty) = NormalizeStepPart(requiredSparePartNo, requiredQty);
        var id = "PMS" + Guid.NewGuid().ToString("N")[..21];
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(
            "INSERT INTO dbo.MD_PmTemplateStep(PMStepID,PMTemplateID,StepSeq,StepDescription," +
            "AcceptanceCriteria,RequiredSparePartNo,RequiredQty,StepDurationMin,CreatedBy)" +
            " SELECT @Id,@T,@Sq,@SD,@AC,@RP,@RQ,@DM,@CB" +
            " WHERE @RP IS NULL OR EXISTS (SELECT 1 FROM dbo.MD_SparePart WHERE SparePartNo=@RP);", conn);
        cmd.Parameters.Add("@Id", SqlDbType.VarChar,  24).Value = id;
        cmd.Parameters.Add("@T",  SqlDbType.VarChar,  20).Value = templateId;
        cmd.Parameters.Add("@Sq", SqlDbType.Int).Value            = (object?)stepSeq            ?? DBNull.Value;
        cmd.Parameters.Add("@SD", SqlDbType.NVarChar,200).Value = (object?)stepDescription    ?? DBNull.Value;
        cmd.Parameters.Add("@AC", SqlDbType.NVarChar,200).Value = (object?)acceptanceCriteria ?? DBNull.Value;
        cmd.Parameters.Add("@RP", SqlDbType.VarChar,  16).Value = (object?)part               ?? DBNull.Value;
        cmd.Parameters.Add("@RQ", SqlDbType.Int).Value            = (object?)qty                ?? DBNull.Value;
        cmd.Parameters.Add("@DM", SqlDbType.Int).Value            = (object?)stepDurationMin    ?? DBNull.Value;
        cmd.Parameters.Add("@CB", SqlDbType.VarChar,  20).Value = createdBy;
        if (cmd.ExecuteNonQuery() == 0) throw new InvalidOperationException($"Spare part {part} does not exist.");
        return id;
    }

    public void UpdatePmTemplateStep(string stepId, int? stepSeq, string? stepDescription,
        string? acceptanceCriteria, string? requiredSparePartNo, int? requiredQty, int? stepDurationMin, string modifiedBy)
    {
        var (part, qty) = NormalizeStepPart(requiredSparePartNo, requiredQty);
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(
            "UPDATE dbo.MD_PmTemplateStep SET StepSeq=@Sq,StepDescription=@SD," +
            "AcceptanceCriteria=@AC,RequiredSparePartNo=@RP,RequiredQty=@RQ,StepDurationMin=@DM," +
            "ModifiedTS=SYSDATETIME(),ModifiedBy=@MB WHERE PMStepID=@Id" +
            " AND (@RP IS NULL OR EXISTS (SELECT 1 FROM dbo.MD_SparePart WHERE SparePartNo=@RP));" +
            " SELECT CASE WHEN @@ROWCOUNT > 0 THEN 1 WHEN @RP IS NOT NULL AND NOT EXISTS (SELECT 1 FROM dbo.MD_SparePart WHERE SparePartNo=@RP) THEN -1 ELSE 0 END;", conn);
        cmd.Parameters.Add("@Id", SqlDbType.VarChar,  24).Value = stepId;
        cmd.Parameters.Add("@Sq", SqlDbType.Int).Value            = (object?)stepSeq            ?? DBNull.Value;
        cmd.Parameters.Add("@SD", SqlDbType.NVarChar,200).Value = (object?)stepDescription    ?? DBNull.Value;
        cmd.Parameters.Add("@AC", SqlDbType.NVarChar,200).Value = (object?)acceptanceCriteria ?? DBNull.Value;
        cmd.Parameters.Add("@RP", SqlDbType.VarChar,  16).Value = (object?)part               ?? DBNull.Value;
        cmd.Parameters.Add("@RQ", SqlDbType.Int).Value            = (object?)qty                ?? DBNull.Value;
        cmd.Parameters.Add("@DM", SqlDbType.Int).Value            = (object?)stepDurationMin    ?? DBNull.Value;
        cmd.Parameters.Add("@MB", SqlDbType.VarChar, 20).Value = modifiedBy;
        if (Convert.ToInt32(cmd.ExecuteScalar()) == -1) throw new InvalidOperationException($"Spare part {part} does not exist.");
    }

    // 점검 단계는 템플릿을 쓰는 곳(취소 아닌 PM 일정·끝나지 않은 보전 작업지시)이 있으면 지우지 않는다 — 템플릿 삭제와 같은 기준.
    const string PmTemplateStepUsageSql = """
        DECLARE @T varchar(20) = (SELECT PMTemplateID FROM dbo.MD_PmTemplateStep WITH (UPDLOCK, HOLDLOCK) WHERE PMStepID = @K);
        IF @T IS NULL RETURN;
        INSERT @r SELECT 'PM',  ISNULL(PMPlanNumber, CAST(PMScheduleID AS varchar(20))) FROM dbo.MNT_PMSchedule
            WHERE ChecklistID = @T AND ISNULL(Status, '') <> 'CANCELLED';
        INSERT @r SELECT 'MWO', ISNULL(WoNumber, CAST(WorkOrderID AS varchar(20))) FROM dbo.MNT_WorkOrder
            WHERE ChecklistID = @T AND Status NOT IN ('COMPLETED', 'CLOSED');
        """;

    /// <summary>삭제 전 확인용 — 이 단계의 템플릿이 쓰이는 곳(없으면 빈 목록).</summary>
    public List<UsageRef> PmTemplateStepUsages(string stepId)
        => DeleteIfUnused(PmTemplateStepUsageSql, "", stepId, checkOnly: true, keyLength: 24);

    /// <summary>템플릿이 쓰이지 않으면 단계를 지우고 빈 목록, 쓰이면 지우지 않고 그 목록을 돌려준다.</summary>
    public List<UsageRef> DeletePmTemplateStep(string stepId)
        => DeleteIfUnused(PmTemplateStepUsageSql, "DELETE dbo.MD_PmTemplateStep WHERE PMStepID = @K;", stepId, keyLength: 24);

    // ── MD_LineTimePattern CRUD ──────────────────────────────────────
    public bool LineTimePatternExists(string patternId)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand("SELECT 1 FROM dbo.MD_LineTimePattern WHERE PatternID=@I;", conn);
        cmd.Parameters.Add("@I", SqlDbType.VarChar, 20).Value = patternId;
        return cmd.ExecuteScalar() is not null;
    }

    public void InsertLineTimePattern(string patternId, string? lineId, string? patternName,
        string? dayType, string? shiftPattern,
        DateOnly? effectiveFrom, DateOnly? effectiveTo,
        int? totalOperatingMin, int? totalPlannedDownMin,
        string? timeZone, string? status, string createdBy)
    {
        MdValueRules.Throw(MdValueRules.Period(effectiveFrom, effectiveTo));
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(
            "INSERT INTO dbo.MD_LineTimePattern(PatternID,LineID,PatternName," +
            "DayType,ShiftPattern,EffectiveFrom,EffectiveTo," +
            "TotalOperatingMin,TotalPlannedDownMin,TimeZone,Status,CreatedBy)" +
            " VALUES(@I,@LI,@PN,@DT,@SM,@EF,@ET,@TOM,@TPD,@TZ,@ST,@CB);", conn);
        cmd.Parameters.Add("@I",   SqlDbType.VarChar,   20).Value = patternId;
        cmd.Parameters.Add("@LI",  SqlDbType.VarChar,   20).Value = (object?)lineId           ?? DBNull.Value;
        cmd.Parameters.Add("@PN",  SqlDbType.NVarChar,  50).Value = (object?)patternName      ?? DBNull.Value;
        cmd.Parameters.Add("@DT",  SqlDbType.VarChar,   10).Value = (object?)dayType          ?? DBNull.Value;
        cmd.Parameters.Add("@SM",  SqlDbType.VarChar,   20).Value = (object?)shiftPattern       ?? DBNull.Value;
        cmd.Parameters.Add("@EF",  SqlDbType.Date).Value          = effectiveFrom.HasValue    ? (object)effectiveFrom.Value.ToDateTime(TimeOnly.MinValue) : DBNull.Value;
        cmd.Parameters.Add("@ET",  SqlDbType.Date).Value          = effectiveTo.HasValue      ? (object)effectiveTo.Value.ToDateTime(TimeOnly.MinValue)   : DBNull.Value;
        cmd.Parameters.Add("@TOM", SqlDbType.Int).Value           = (object?)totalOperatingMin   ?? DBNull.Value;
        cmd.Parameters.Add("@TPD", SqlDbType.Int).Value           = (object?)totalPlannedDownMin  ?? DBNull.Value;
        cmd.Parameters.Add("@TZ",  SqlDbType.VarChar,   20).Value = (object?)timeZone         ?? DBNull.Value;
        cmd.Parameters.Add("@ST",  SqlDbType.VarChar,    8).Value = (object?)status           ?? DBNull.Value;
        cmd.Parameters.Add("@CB",  SqlDbType.VarChar,   20).Value = createdBy;
        cmd.ExecuteNonQuery();
    }

    public void UpdateLineTimePattern(string patternId, string? lineId, string? patternName,
        string? dayType, string? shiftPattern,
        DateOnly? effectiveFrom, DateOnly? effectiveTo,
        int? totalOperatingMin, int? totalPlannedDownMin,
        string? timeZone, string? status, string modifiedBy)
    {
        MdValueRules.Throw(MdValueRules.Period(effectiveFrom, effectiveTo));
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(
            "UPDATE dbo.MD_LineTimePattern SET LineID=@LI,PatternName=@PN," +
            "DayType=@DT,ShiftPattern=@SM,EffectiveFrom=@EF,EffectiveTo=@ET," +
            "TotalOperatingMin=@TOM,TotalPlannedDownMin=@TPD,TimeZone=@TZ,Status=@ST," +
            "ModifiedTS=SYSDATETIME(),ModifiedBy=@MB WHERE PatternID=@I;", conn);
        cmd.Parameters.Add("@I",   SqlDbType.VarChar,   20).Value  = patternId;
        cmd.Parameters.Add("@LI",  SqlDbType.VarChar,   20).Value  = (object?)lineId           ?? DBNull.Value;
        cmd.Parameters.Add("@PN",  SqlDbType.NVarChar,  50).Value  = (object?)patternName      ?? DBNull.Value;
        cmd.Parameters.Add("@DT",  SqlDbType.VarChar,   10).Value  = (object?)dayType          ?? DBNull.Value;
        cmd.Parameters.Add("@SM",  SqlDbType.VarChar,   20).Value  = (object?)shiftPattern       ?? DBNull.Value;
        cmd.Parameters.Add("@EF",  SqlDbType.Date).Value           = effectiveFrom.HasValue    ? (object)effectiveFrom.Value.ToDateTime(TimeOnly.MinValue) : DBNull.Value;
        cmd.Parameters.Add("@ET",  SqlDbType.Date).Value           = effectiveTo.HasValue      ? (object)effectiveTo.Value.ToDateTime(TimeOnly.MinValue)   : DBNull.Value;
        cmd.Parameters.Add("@TOM", SqlDbType.Int).Value            = (object?)totalOperatingMin   ?? DBNull.Value;
        cmd.Parameters.Add("@TPD", SqlDbType.Int).Value            = (object?)totalPlannedDownMin  ?? DBNull.Value;
        cmd.Parameters.Add("@TZ",  SqlDbType.VarChar,   20).Value  = (object?)timeZone         ?? DBNull.Value;
        cmd.Parameters.Add("@ST",  SqlDbType.VarChar,    8).Value  = (object?)status           ?? DBNull.Value;
        cmd.Parameters.Add("@MB",  SqlDbType.VarChar,   20).Value  = modifiedBy;
        cmd.ExecuteNonQuery();
    }

    const string LineTimePatternUsageSql = """
        IF NOT EXISTS (SELECT 1 FROM dbo.MD_LineTimePattern WITH (UPDLOCK, HOLDLOCK) WHERE PatternID = @K) RETURN;
        INSERT @r SELECT DISTINCT 'SCHEDULE', LineID + ' ' + CONVERT(char(10), ScheduleDate, 23) FROM dbo.PP_LineSchedule WHERE PatternID = @K;
        INSERT @r SELECT 'APSLINE', LineID FROM dbo.MD_ApsLineStage WHERE PatternID = @K;
        INSERT @r SELECT 'APSDEFAULT', 'APS_SETTING.DEFAULT_PATTERN' FROM dbo.MD_CodeItem
            WHERE GroupCode = 'APS_SETTING' AND CodeValue = 'DEFAULT_PATTERN' AND Attribute1 = @K;
        """;

    public List<UsageRef> LineTimePatternUsages(string patternId) => UsagesOf(LineTimePatternUsageSql, patternId);

    /// <summary>
    /// 사용처가 없을 때만 패턴과 그 세그먼트를 지우고 빈 목록을 돌려준다. 사용처 = 라인 스케줄(PP_LineSchedule — 지난 날짜 포함)·
    /// APS 라인 설정(MD_ApsLineStage)·APS 기본 패턴(APS_SETTING.DEFAULT_PATTERN).
    /// </summary>
    public List<UsageRef> DeleteLineTimePattern(string patternId)
        => DeleteIfUnused(LineTimePatternUsageSql, """
            DELETE dbo.MD_LineTimeSegment WHERE PatternID = @K;
            DELETE dbo.MD_LineTimePattern WHERE PatternID = @K;
            """, patternId);

    // ── MD_LineTimeSegment 편집기 저장 ─────────────────────────────────
    // 편집기 드래프트 전체 저장: 기존 세그먼트 삭제 후 전달된 세그먼트로 재구성(트랜잭션).
    // 하루 00:00–24:00 을 빈틈·겹침 없이 덮어야 하며(LineTimeLayout.CoverageIssues), 아니면 아무것도 지우지 않고 거부한다.
    // 병합·SeqNo·헤더 합계·플래그는 여기서 재계산.
    public void SaveLineTimeSegments(string patternId,
        IEnumerable<(int Start, int End, string State, string? Reason, string? Shift, string? Description)> segments, string actor)
    {
        var list = segments.ToList();
        var issues = LineTimeLayout.CoverageIssues(list.Where(s => s.End > s.Start).Select(s => (s.Start, s.End)));
        if (issues.Count > 0)
            throw new InvalidOperationException(
                $"Line time segments must cover 00:00-24:00 exactly once. Gaps: [{LineTimeLayout.Describe(issues.Where(x => !x.Overlap))}] Overlaps: [{LineTimeLayout.Describe(issues.Where(x => x.Overlap))}]");
        segments = list;

        using var conn = _factory.OpenConnection();
        using var tx   = conn.BeginTransaction();
        try
        {
            using (var del = new SqlCommand("DELETE FROM dbo.MD_LineTimeSegment WHERE PatternID=@P;", conn, tx))
            { del.Parameters.Add("@P", SqlDbType.VarChar, 20).Value = patternId; del.ExecuteNonQuery(); }

            foreach (var s in segments)
            {
                if (s.End <= s.Start) continue;
                var id = "SEG" + Guid.NewGuid().ToString("N")[..21];
                using var cmd = new SqlCommand("""
                    INSERT INTO dbo.MD_LineTimeSegment
                        (SegmentID, PatternID, StartMin, EndMin, SegmentState, ReasonCode, ShiftCode, Description, CreatedBy, CreatedTS, ModifiedBy, ModifiedTS)
                    VALUES (@Id, @P, @S, @E, @St, @R, @Sh, @D, @By, SYSDATETIME(), @By, SYSDATETIME());
                    """, conn, tx);
                cmd.Parameters.Add("@Id", SqlDbType.VarChar, 24).Value = id;
                cmd.Parameters.Add("@P",  SqlDbType.VarChar, 20).Value = patternId;
                cmd.Parameters.Add("@S",  SqlDbType.SmallInt).Value    = (short)s.Start;
                cmd.Parameters.Add("@E",  SqlDbType.SmallInt).Value    = (short)s.End;
                cmd.Parameters.Add("@St", SqlDbType.VarChar, 20).Value = (object?)s.State  ?? DBNull.Value;
                cmd.Parameters.Add("@R",  SqlDbType.VarChar, 16).Value = (object?)s.Reason ?? DBNull.Value;
                cmd.Parameters.Add("@Sh", SqlDbType.VarChar, 10).Value = (object?)s.Shift  ?? DBNull.Value;
                cmd.Parameters.Add("@D",  SqlDbType.NVarChar, 60).Value = (object?)s.Description ?? DBNull.Value;
                cmd.Parameters.Add("@By", SqlDbType.VarChar, 20).Value = (object?)actor    ?? DBNull.Value;
                cmd.ExecuteNonQuery();
            }

            RenumberAndRecalc(patternId, actor, conn, tx);
            tx.Commit();
        }
        catch { tx.Rollback(); throw; }
    }

    // 인접 세그먼트 병합: 앞.End == 뒤.Start 이고 상태·Shift·사유가 같으면 하나로 합침
    private static void MergeAdjacentSegments(string patternId, string? actor, SqlConnection conn, SqlTransaction tx)
    {
        var segs = new List<(string Id, int Start, int End, string? State, string? Reason, string? Shift)>();
        using (var cmd = new SqlCommand("SELECT SegmentID, StartMin, EndMin, SegmentState, ReasonCode, ShiftCode FROM dbo.MD_LineTimeSegment WHERE PatternID=@P ORDER BY StartMin;", conn, tx))
        {
            cmd.Parameters.Add("@P", SqlDbType.VarChar, 20).Value = patternId;
            using var rdr = cmd.ExecuteReader();
            while (rdr.Read())
                segs.Add((
                    (string)rdr["SegmentID"],
                    rdr["StartMin"] is short a ? a : 0,
                    rdr["EndMin"]   is short b ? b : 0,
                    rdr["SegmentState"] as string,
                    rdr["ReasonCode"]   as string,
                    rdr["ShiftCode"]    as string));
        }
        for (int i = 0; i < segs.Count - 1; )
        {
            var cur = segs[i]; var nxt = segs[i + 1];
            if (cur.End == nxt.Start
                && string.Equals(cur.State,  nxt.State,  StringComparison.Ordinal)
                && string.Equals(cur.Shift,  nxt.Shift,  StringComparison.Ordinal)
                && string.Equals(cur.Reason, nxt.Reason, StringComparison.Ordinal))
            {
                using (var cmd = new SqlCommand("UPDATE dbo.MD_LineTimeSegment SET EndMin=@E, ModifiedBy=@By, ModifiedTS=SYSDATETIME() WHERE SegmentID=@Id;", conn, tx))
                { cmd.Parameters.Add("@Id", SqlDbType.VarChar, 24).Value = cur.Id; cmd.Parameters.Add("@E", SqlDbType.SmallInt).Value = (short)nxt.End; cmd.Parameters.Add("@By", SqlDbType.VarChar, 20).Value = (object?)actor ?? DBNull.Value; cmd.ExecuteNonQuery(); }
                using (var cmd = new SqlCommand("DELETE FROM dbo.MD_LineTimeSegment WHERE SegmentID=@Id;", conn, tx))
                { cmd.Parameters.Add("@Id", SqlDbType.VarChar, 24).Value = nxt.Id; cmd.ExecuteNonQuery(); }
                segs[i] = (cur.Id, cur.Start, nxt.End, cur.State, cur.Reason, cur.Shift);
                segs.RemoveAt(i + 1);
            }
            else i++;
        }
    }

    // 세그먼트 SeqNo 재부여(StartMin 순) + 헤더 가동/비가동 합계·수정자 갱신
    private static void RenumberAndRecalc(string patternId, string? actor, SqlConnection conn, SqlTransaction tx)
    {
        MergeAdjacentSegments(patternId, actor, conn, tx);

        using (var cmd = new SqlCommand("""
            WITH o AS (SELECT SegmentID, ROW_NUMBER() OVER (ORDER BY StartMin) AS rn
                       FROM dbo.MD_LineTimeSegment WHERE PatternID=@P)
            UPDATE s SET s.SeqNo = o.rn
            FROM dbo.MD_LineTimeSegment s JOIN o ON o.SegmentID = s.SegmentID;
            """, conn, tx))
        { cmd.Parameters.Add("@P", SqlDbType.VarChar, 20).Value = patternId; cmd.ExecuteNonQuery(); }

        using (var cmd = new SqlCommand("""
            UPDATE dbo.MD_LineTimePattern
            SET TotalOperatingMin   = (SELECT ISNULL(SUM(EndMin-StartMin),0) FROM dbo.MD_LineTimeSegment WHERE PatternID=@P AND SegmentState='OPERATING'),
                TotalPlannedDownMin = (SELECT ISNULL(SUM(EndMin-StartMin),0) FROM dbo.MD_LineTimeSegment WHERE PatternID=@P AND SegmentState<>'OPERATING'),
                ModifiedBy = @By, ModifiedTS = SYSDATETIME()
            WHERE PatternID=@P;
            """, conn, tx))
        { cmd.Parameters.Add("@P", SqlDbType.VarChar, 20).Value = patternId; cmd.Parameters.Add("@By", SqlDbType.VarChar, 20).Value = (object?)actor ?? DBNull.Value; cmd.ExecuteNonQuery(); }

        RebuildMinuteFlags(patternId, actor, conn, tx);
    }

    // 분단위(1440) 플래그 재생성 — 글자 위치 = 하루 분(0 = 00:00).
    //   세그먼트는 하루 분(0~1440, 자정을 넘는 교대는 두 조각)으로 저장되므로 그 위치에 그대로 칠한다.
    //   SEGMENT_STATE.Attribute1 = 'op:seg' 에서 ':' 앞 → OperatingFlag, ':' 뒤 → SegmentFlag. 세그먼트가 없는 분은 '0'.
    private static void RebuildMinuteFlags(string patternId, string? actor, SqlConnection conn, SqlTransaction tx)
    {
        // SEGMENT_STATE 코드 → (op, seg) 문자 맵
        var stateMap = new Dictionary<string, (char Op, char Seg)>(StringComparer.OrdinalIgnoreCase);
        using (var cmd = new SqlCommand("SELECT CodeValue, Attribute1 FROM dbo.MD_CodeItem WHERE GroupCode='SEGMENT_STATE';", conn, tx))
        using (var rdr = cmd.ExecuteReader())
            while (rdr.Read())
            {
                if (rdr["CodeValue"] as string is not { } cv) continue;
                char op = '0', sg = '0';
                if (rdr["Attribute1"] as string is { Length: > 0 } a1)
                {
                    var parts = a1.Split(':');
                    if (parts.Length > 0 && parts[0].Length > 0) op = parts[0][0];
                    if (parts.Length > 1 && parts[1].Length > 0) sg = parts[1][0];
                }
                stateMap[cv] = (op, sg);
            }

        var segs = new List<(int Start, int End, string? State)>();
        using (var cmd = new SqlCommand("SELECT StartMin, EndMin, SegmentState FROM dbo.MD_LineTimeSegment WHERE PatternID=@P;", conn, tx))
        {
            cmd.Parameters.Add("@P", SqlDbType.VarChar, 20).Value = patternId;
            using var rdr = cmd.ExecuteReader();
            while (rdr.Read())
                segs.Add((
                    rdr["StartMin"] is short a ? a : 0,
                    rdr["EndMin"]   is short b ? b : 0,
                    rdr["SegmentState"] as string));
        }

        var opArr = Enumerable.Repeat('0', 1440).ToArray();
        var sgArr = Enumerable.Repeat('0', 1440).ToArray();
        foreach (var s in segs)
        {
            if (s.State is null || !stateMap.TryGetValue(s.State, out var f)) continue;
            for (int m = Math.Max(0, s.Start); m < Math.Min(1440, s.End); m++) { opArr[m] = f.Op; sgArr[m] = f.Seg; }
        }
        string opStr = new(opArr), sgStr = new(sgArr);

        using (var cmd = new SqlCommand("UPDATE dbo.MD_LineTimePattern SET OperatingFlag=@O, SegmentFlag=@S, ModifiedBy=@By, ModifiedTS=SYSDATETIME() WHERE PatternID=@P;", conn, tx))
        {
            cmd.Parameters.Add("@O",  SqlDbType.Char, 1440).Value = opStr;
            cmd.Parameters.Add("@S",  SqlDbType.Char, 1440).Value = sgStr;
            cmd.Parameters.Add("@By", SqlDbType.VarChar, 20).Value = (object?)actor ?? DBNull.Value;
            cmd.Parameters.Add("@P",  SqlDbType.VarChar, 20).Value = patternId;
            cmd.ExecuteNonQuery();
        }
    }

    // ── MD_Recipe CRUD ───────────────────────────────────────────────
    public bool RecipeExists(string recipeId)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand("SELECT 1 FROM dbo.MD_Recipe WHERE RecipeID=@I;", conn);
        cmd.Parameters.Add("@I", SqlDbType.VarChar, 20).Value = recipeId;
        return cmd.ExecuteScalar() is not null;
    }

    public void InsertRecipe(string recipeId, string? recipeName, string? recipeType,
        string? itemNo, int? cycleTime, string? version,
        DateOnly? effectiveDate, string? status, string createdBy)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(
            "INSERT INTO dbo.MD_Recipe(RecipeID,RecipeName,RecipeType," +
            "ItemNo,CycleTime,Version,EffectiveDate,Status,CreatedBy)" +
            " VALUES(@I,@RN,@RT,@IN,@CT,@VER,@ED,@ST,@CB);", conn);
        cmd.Parameters.Add("@I",   SqlDbType.VarChar,   20).Value = recipeId;
        cmd.Parameters.Add("@RN",  SqlDbType.NVarChar,  60).Value = (object?)recipeName    ?? DBNull.Value;
        cmd.Parameters.Add("@RT",  SqlDbType.VarChar,   15).Value = (object?)recipeType    ?? DBNull.Value;
        cmd.Parameters.Add("@IN",  SqlDbType.VarChar,   20).Value = (object?)itemNo        ?? DBNull.Value;
        cmd.Parameters.Add("@CT",  SqlDbType.Int).Value           = (object?)cycleTime     ?? DBNull.Value;
        cmd.Parameters.Add("@VER", SqlDbType.VarChar,   10).Value = (object?)version       ?? DBNull.Value;
        cmd.Parameters.Add("@ED",  SqlDbType.Date).Value          = effectiveDate.HasValue  ? (object)effectiveDate.Value.ToDateTime(TimeOnly.MinValue) : DBNull.Value;
        cmd.Parameters.Add("@ST",  SqlDbType.VarChar,   10).Value = (object?)status        ?? DBNull.Value;
        cmd.Parameters.Add("@CB",  SqlDbType.VarChar,   20).Value = createdBy;
        cmd.ExecuteNonQuery();
    }

    public void UpdateRecipe(string recipeId, string? recipeName, string? recipeType,
        string? itemNo, int? cycleTime, string? version,
        DateOnly? effectiveDate, string? status, string modifiedBy)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(
            "UPDATE dbo.MD_Recipe SET RecipeName=@RN,RecipeType=@RT," +
            "ItemNo=@IN,CycleTime=@CT,Version=@VER,EffectiveDate=@ED,Status=@ST," +
            "ModifiedTS=SYSDATETIME(),ModifiedBy=@MB WHERE RecipeID=@I;", conn);
        cmd.Parameters.Add("@I",   SqlDbType.VarChar,   20).Value  = recipeId;
        cmd.Parameters.Add("@RN",  SqlDbType.NVarChar,  60).Value  = (object?)recipeName    ?? DBNull.Value;
        cmd.Parameters.Add("@RT",  SqlDbType.VarChar,   15).Value  = (object?)recipeType    ?? DBNull.Value;
        cmd.Parameters.Add("@IN",  SqlDbType.VarChar,   20).Value  = (object?)itemNo        ?? DBNull.Value;
        cmd.Parameters.Add("@CT",  SqlDbType.Int).Value            = (object?)cycleTime     ?? DBNull.Value;
        cmd.Parameters.Add("@VER", SqlDbType.VarChar,   10).Value  = (object?)version       ?? DBNull.Value;
        cmd.Parameters.Add("@ED",  SqlDbType.Date).Value           = effectiveDate.HasValue  ? (object)effectiveDate.Value.ToDateTime(TimeOnly.MinValue) : DBNull.Value;
        cmd.Parameters.Add("@ST",  SqlDbType.VarChar,   10).Value  = (object?)status        ?? DBNull.Value;
        cmd.Parameters.Add("@MB",  SqlDbType.VarChar,   20).Value  = modifiedBy;
        cmd.ExecuteNonQuery();
    }

    const string RecipeUsageSql = """
        IF NOT EXISTS (SELECT 1 FROM dbo.MD_Recipe WITH (UPDLOCK, HOLDLOCK) WHERE RecipeID = @K) RETURN;
        INSERT @r SELECT 'WO',        WoNumber FROM dbo.PP_WorkOrder WHERE RecipeID = @K;
        INSERT @r SELECT 'BONDSETUP', CAST(BondSetupID AS varchar(20)) FROM dbo.PR_BondSetup WHERE RecipeID = @K;
        """;

    public List<UsageRef> RecipeUsages(string recipeId) => UsagesOf(RecipeUsageSql, recipeId);

    public List<UsageRef> DeleteRecipe(string recipeId)
        => DeleteIfUnused(RecipeUsageSql, "DELETE dbo.MD_Recipe WHERE RecipeID = @K;", recipeId);

    // ╔══════════════════════════════════════════════════════════════════╗
    // ║  MD_Pallet (MD-034)                                              ║
    // ╚══════════════════════════════════════════════════════════════════╝

    public const string PalletInternal = "INTERNAL";
    public const string PalletExternal = "EXTERNAL";
    public const int    PalletBatchMax = 500;

    public sealed record PalletRow(
        string PalletNo, string PalletUse, string? CustomerID, string? CustomerName,
        bool ShippedFlag, DateTime? ShippedAt, string? ShippedCustomerID, string? ShippedCustomerName, DateTime? ReturnedAt,
        string? Remark, bool ActiveFlag,
        string? CreatedBy, DateTime? CreatedTS, string? ModifiedBy, DateTime? ModifiedTS);

    /// <summary>전용 고객은 외부용 팔레트만 가진다 — 내부용이면 비운다(빈 값 = 공용).</summary>
    public static string? NormalizePalletCustomer(string? palletUse, string? customerId)
        => palletUse == PalletExternal && !string.IsNullOrWhiteSpace(customerId) ? customerId.Trim() : null;

    public List<PalletRow> ListPallets()
        => Query("""
            SELECT p.PalletNo, p.PalletUse, p.CustomerID, c.CustomerName, p.ShippedFlag,
                   p.ShippedAt, p.ShippedCustomerID, sc.CustomerName AS ShippedCustomerName, p.ReturnedAt,
                   p.Remark, p.ActiveFlag, p.CreatedBy, p.CreatedTS, p.ModifiedBy, p.ModifiedTS
            FROM   dbo.MD_Pallet p
            LEFT JOIN dbo.MD_Customer c  ON c.CustomerID  = p.CustomerID
            LEFT JOIN dbo.MD_Customer sc ON sc.CustomerID = p.ShippedCustomerID
            ORDER  BY p.PalletNo DESC;
            """,
            r => new PalletRow(
                (string)r["PalletNo"], (string)r["PalletUse"], r["CustomerID"] as string, r["CustomerName"] as string,
                (bool)r["ShippedFlag"], r["ShippedAt"] as DateTime?, r["ShippedCustomerID"] as string,
                r["ShippedCustomerName"] as string, r["ReturnedAt"] as DateTime?,
                r["Remark"] as string, (bool)r["ActiveFlag"],
                r["CreatedBy"] as string, r["CreatedTS"] as DateTime?, r["ModifiedBy"] as string, r["ModifiedTS"] as DateTime?));

    /// <summary>팔레트에 지금 실려 있는 것 — 품번 × 위치 한 줄.</summary>
    /// <param name="Qty">남은 수량 합.</param>
    /// <param name="PalletQty">그 품번의 적입수량(MD_Item.PalletQty) — 없으면 null.</param>
    /// <param name="LocationNo">창고 입고로 받은 위치 — 아직 입고 전(생산 팔레트)이면 null.</param>
    public sealed record PalletLoadRow(string PalletNo, string ItemNo, string? ItemName, decimal Qty, int? PalletQty, string? LocationNo);

    /// <summary>
    /// 모든 팔레트의 현재 적재 — POP 적재 판정과 같은 기준(WH_Inventory.ParentLotNo = 팔레트 번호, Qty &gt; 0).
    /// 줄이 없는 팔레트는 비어 있다. 출고되면 수량이 0 이 되어 여기서 빠진다.
    /// </summary>
    public List<PalletLoadRow> ListPalletLoads()
        => Query("""
            SELECT p.PalletNo, ISNULL(w.PartNo, '') AS PartNo, MAX(i.ItemName) AS ItemName, SUM(w.Qty) AS Qty,
                   MAX(i.PalletQty) AS PalletQty, w.LocationNo
            FROM   dbo.MD_Pallet p
            JOIN   dbo.WH_Inventory w ON w.ParentLotNo = p.PalletNo AND w.Qty > 0
            LEFT JOIN dbo.MD_Item i ON i.ItemNo = w.PartNo
            GROUP  BY p.PalletNo, w.PartNo, w.LocationNo
            ORDER  BY p.PalletNo, w.PartNo, w.LocationNo;
            """,
            r => new PalletLoadRow(
                (string)r["PalletNo"], (string)r["PartNo"], r["ItemName"] as string, Convert.ToDecimal(r["Qty"]),
                r["PalletQty"] as int?, r["LocationNo"] as string));

    /// <summary>팔레트 번호 접두어 — EOS-PLT-yyMM-(DB 날짜 기준 그 달)</summary>
    public static string PalletNoPrefix(DateTime day) => $"EOS-PLT-{day:yyMM}-";

    /// <summary>
    /// 팔레트를 <paramref name="count"/> 개 등록하고 만든 번호를 돌려준다. 번호는 손으로 넣지 않고 항상 EOS-PLT-yyMM-nnnn 으로
    /// 발행한다(사용자 결정) — 그 달 범위를 잠그고 최대 순번 다음부터라 동시 등록이 같은 번호를 받지 않는다.
    /// </summary>
    public List<string> InsertPallets(int count, string palletUse, string? customerId,
        string? remark, bool activeFlag, string createdBy)
    {
        if (count < 1 || count > PalletBatchMax) throw new ArgumentOutOfRangeException(nameof(count));
        customerId = NormalizePalletCustomer(palletUse, customerId);

        using var conn = _factory.OpenConnection();
        using var tx   = conn.BeginTransaction();
        var numbers = new List<string>();
        var prefix  = PalletNoPrefix(DbClock.Today);
        using (var seq = new SqlCommand("""
            SELECT ISNULL(MAX(TRY_CAST(SUBSTRING(PalletNo, LEN(@P) + 1, 10) AS int)), 0)
            FROM   dbo.MD_Pallet WITH (UPDLOCK, HOLDLOCK) WHERE PalletNo LIKE @P + '%';
            """, conn, tx))
        {
            ColumnParams.AddFilter(seq, "@P", "MD_Pallet.PalletNo", prefix);
            var last = Convert.ToInt32(seq.ExecuteScalar());
            if (last + count > 9999) throw new InvalidOperationException($"No pallet numbers left after {prefix}9999 this month.");
            for (var i = 1; i <= count; i++) numbers.Add($"{prefix}{last + i:D4}");
        }
        foreach (var no in numbers)
        {
            using var cmd = new SqlCommand("""
                INSERT dbo.MD_Pallet (PalletNo, PalletUse, CustomerID, ShippedFlag, Remark, ActiveFlag, CreatedBy, CreatedTS)
                VALUES (@N, @U, @C, 0, @R, @A, @By, SYSDATETIME());
                """, conn, tx);
            ColumnParams.Add(cmd, "@N",  "MD_Pallet.PalletNo",   no);
            ColumnParams.Add(cmd, "@U",  "MD_Pallet.PalletUse",  palletUse);
            ColumnParams.Add(cmd, "@C",  "MD_Pallet.CustomerID", customerId);
            ColumnParams.Add(cmd, "@R",  "MD_Pallet.Remark",     remark);
            ColumnParams.Add(cmd, "@A",  "MD_Pallet.ActiveFlag", activeFlag);
            ColumnParams.Add(cmd, "@By", "MD_Pallet.CreatedBy",  createdBy);
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
        return numbers;
    }

    // 출고됨·출고 시각·출고 고객·회수 시각은 마스터 화면이 바꾸지 않는다 — 출고·회수 처리 쪽이 관리한다(10-17 사용자 결정)
    public void UpdatePallet(string palletNo, string palletUse, string? customerId,
        string? remark, bool activeFlag, string modifiedBy)
        => Exec("""
            UPDATE dbo.MD_Pallet SET PalletUse = @U, CustomerID = @C, Remark = @R, ActiveFlag = @A,
                   ModifiedBy = @By, ModifiedTS = SYSDATETIME()
            WHERE  PalletNo = @N;
            """,
            ("@N",  "MD_Pallet.PalletNo",    palletNo),
            ("@U",  "MD_Pallet.PalletUse",   palletUse),
            ("@C",  "MD_Pallet.CustomerID",  NormalizePalletCustomer(palletUse, customerId)),
            ("@R",  "MD_Pallet.Remark",      remark),
            ("@A",  "MD_Pallet.ActiveFlag",  activeFlag),
            ("@By", "MD_Pallet.ModifiedBy",  modifiedBy));

    // 사용처 = 수량이 남은 재고 행·출고 기록. 출고된 적이 있으면 지우지 않고 「사용 안 함」으로 돌린다
    const string PalletUsageSql = """
        IF NOT EXISTS (SELECT 1 FROM dbo.MD_Pallet WITH (UPDLOCK, HOLDLOCK) WHERE PalletNo = @K) RETURN;
        ;WITH Contents AS(
            SELECT LotNo,Qty FROM dbo.WH_Inventory WHERE PalletNo=@K OR (LotNo=@K AND UnitType='PALLET')
            UNION ALL SELECT W.LotNo,W.Qty FROM dbo.WH_Inventory W JOIN Contents C ON W.ParentLotNo=C.LotNo)
        INSERT @r SELECT DISTINCT 'LOT',LotNo FROM Contents WHERE Qty<>0 OPTION(MAXRECURSION 100);
        INSERT @r SELECT 'SHIPMENT', LotNo FROM dbo.FG_Shipment WHERE PalletNo = @K;
        """;

    public List<UsageRef> PalletUsages(string palletNo) => UsagesOf(PalletUsageSql, palletNo, 50);

    /// <summary>사용처가 없을 때만 지우고 빈 목록, 있으면 지우지 않고 그 목록.</summary>
    public List<UsageRef> DeletePallet(string palletNo)
        => DeleteIfUnused(PalletUsageSql, "DELETE dbo.MD_Pallet WHERE PalletNo = @K;", palletNo, keyLength: 50);

    // ╔══════════════════════════════════════════════════════════════════╗
    // ║  MD_InjCondItem (MD-035) — 사출 조건 항목(InjAgent 가 라인별로 읽는 PLC 주소)   ║
    // ╚══════════════════════════════════════════════════════════════════╝

    /// <summary>InjAgent(MachinePoller)가 아는 값 형식 — FLOAT 이 아니면 LONG 으로 읽는다.</summary>
    public static readonly string[] InjCondDataTypes = ["LONG", "FLOAT"];

    public sealed record InjCondItemRow(
        int CondItemID, string LineID, string ItemCode, string? ItemName,
        int? SetAddress, int? ActualAddress, string DataType, bool Enabled,
        string? CreatedBy, DateTime? CreatedTS, string? ModifiedBy, DateTime? ModifiedTS);

    public List<InjCondItemRow> ListInjCondItems()
        => Query($"""
            SELECT CondItemID, LineID, ItemCode, ItemName, SetAddress, ActualAddress, DataType, Enabled,
                   CreatedBy, CreatedTS, ModifiedBy, ModifiedTS
            FROM   dbo.MD_InjCondItem
            ORDER  BY {LineOrder.RankSql("LineID")}, LineID, ItemCode;
            """,
            r => new InjCondItemRow(
                (int)r["CondItemID"], (string)r["LineID"], (string)r["ItemCode"], r["ItemName"] as string,
                r["SetAddress"] as int?, r["ActualAddress"] as int?, (string)r["DataType"], (bool)r["Enabled"],
                r["CreatedBy"] as string, r["CreatedTS"] as DateTime?, r["ModifiedBy"] as string, r["ModifiedTS"] as DateTime?));

    public bool InjCondItemExists(string lineId, string itemCode)
        => Query("SELECT 1 AS X FROM dbo.MD_InjCondItem WHERE LineID = @L AND ItemCode = @C;", r => 1,
            ("@L", "MD_InjCondItem.LineID", lineId), ("@C", "MD_InjCondItem.ItemCode", itemCode.Trim())).Count > 0;

    public void InsertInjCondItem(string lineId, string itemCode, string? itemName, int? setAddress, int? actualAddress,
        string dataType, bool enabled, string createdBy)
        => Exec("""
            INSERT dbo.MD_InjCondItem (LineID, ItemCode, ItemName, SetAddress, ActualAddress, DataType, Enabled, CreatedBy, CreatedTS)
            VALUES (@L, @C, @Nm, @S, @A, @T, @E, @By, SYSDATETIME());
            """,
            ("@L",  "MD_InjCondItem.LineID",        lineId),
            ("@C",  "MD_InjCondItem.ItemCode",      itemCode.Trim()),
            ("@Nm", "MD_InjCondItem.ItemName",      itemName),
            ("@S",  "MD_InjCondItem.SetAddress",    setAddress),
            ("@A",  "MD_InjCondItem.ActualAddress", actualAddress),
            ("@T",  "MD_InjCondItem.DataType",      dataType),
            ("@E",  "MD_InjCondItem.Enabled",       enabled),
            ("@By", "MD_InjCondItem.CreatedBy",     createdBy));

    // 라인·항목 코드는 키라 바꾸지 않는다 — 샷별 이력(PR_InjCondLog)이 이 두 값으로 남는다
    public void UpdateInjCondItem(int condItemId, string? itemName, int? setAddress, int? actualAddress,
        string dataType, bool enabled, string modifiedBy)
        => Exec("""
            UPDATE dbo.MD_InjCondItem SET ItemName = @Nm, SetAddress = @S, ActualAddress = @A, DataType = @T, Enabled = @E,
                   ModifiedBy = @By, ModifiedTS = SYSDATETIME()
            WHERE  CondItemID = @Id;
            """,
            ("@Id", "MD_InjCondItem.CondItemID",    condItemId),
            ("@Nm", "MD_InjCondItem.ItemName",      itemName),
            ("@S",  "MD_InjCondItem.SetAddress",    setAddress),
            ("@A",  "MD_InjCondItem.ActualAddress", actualAddress),
            ("@T",  "MD_InjCondItem.DataType",      dataType),
            ("@E",  "MD_InjCondItem.Enabled",       enabled),
            ("@By", "MD_InjCondItem.ModifiedBy",    modifiedBy));

    // 수집 이력(PR_InjCondLog)은 이력이라 남긴다 — 다시 수집하려면 같은 라인·코드로 다시 등록한다
    public void DeleteInjCondItem(int condItemId)
        => Exec("DELETE dbo.MD_InjCondItem WHERE CondItemID = @Id;", ("@Id", "MD_InjCondItem.CondItemID", condItemId));
}
