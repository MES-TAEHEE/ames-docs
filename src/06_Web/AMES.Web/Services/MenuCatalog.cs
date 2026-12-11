using AMES.Data.Repositories;

namespace AMES.Web.Services;

/// <summary>
/// 웹 메뉴 카탈로그 — SYS_Screen(ModuleCode='WEB') 을 대분류(Section)·화면(Item)으로 정리한다.
/// 좌측 메뉴(NavMenu)와 홈 사이트맵(Home)이 같은 데이터를 쓰기 위해 NavMenu 에서 분리했다.
/// 권한 판정은 여기서 하지 않는다 — 호출측이 PermissionService 로 Href 별 가시성을 정한다.
/// </summary>
public sealed class MenuCatalog
{
    private readonly ScreenAccessCache _cache;
    private readonly MasterDataRepository _md;
    private bool _loaded;

    public MenuCatalog(ScreenAccessCache cache, MasterDataRepository md) { _cache = cache; _md = md; }

    public record Section(string Key, string Icon, string Ko, string En, string Es);
    public record Item(string Section, string Href, string Lid, string Ko, string En, string? Sub = null);
    public record MdGroup(string Key, string Letter, string Ko, string En, string Es, List<Item> Items);

    public List<Item> Items { get; private set; } = new();
    /// <summary>DB 로딩 실패 시 정적 목록 사용 → 권한 필터 미적용</summary>
    public bool UsingFallback { get; private set; }
    /// <summary>MD 서브그룹 정의 (SUBPROCESS 공통코드, DB 로딩)</summary>
    public List<MasterDataRepository.CodeItemRow> SubprocessItems { get; private set; } = new();

    public static readonly Section[] Sections =
    {
        new("scm", "🤝", "구매·발주 관리", "Purchasing", "Compras"),
        new("pp",  "📅", "생산 계획",   "Production Planning", "Planificación"),
        new("mnt", "🔧", "설비 보전",   "Maintenance",         "Mantenimiento"),
        new("rpt", "📊", "보고서",      "Reports",             "Informes"),
        new("wh",  "📦", "창고 관리",     "Warehouse",          "Almacén"),
        new("fg",  "🚚", "완제품 관리",   "Finished Goods",     "Producto Terminado"),
        new("md",  "🗂️", "마스터 데이터", "Master Data",         "Datos Maestros"),
        new("sys", "⚙️", "시스템",      "System",              "Sistema"),
        // 외부 개방 화면(ProcessCode PORTAL, 섹션 키 "portal")은 내부 메뉴에 내지 않는다 — PortalLayout 이 SectionItems("portal") 로만 읽는다
    };

    /// <summary>외부 개방 화면 섹션 키(SYS_Screen.ProcessCode 'PORTAL' 의 소문자).</summary>
    public const string PortalSection = "portal";

    // 메뉴 항목은 SYS_Screen(ModuleCode='WEB')에서 동적으로 로딩된다.
    // DB 조회 실패/빈 결과 시 아래 정적 목록으로 폴백(권한 필터 미적용, 서브그룹 미표시).
    List<Item> _items = new();

    static readonly Item[] FallbackItems =
    {
        new("scm", "scm/purchase-orders", "SCM-001", "구매발주 관리", "Purchase Orders"),
        new("scm", "scm/delivery-progress", "SCM-002", "납품 진행 현황", "Delivery Progress"),
        new("scm", "scm/purchase-items", "SCM-003", "발주품목 관리", "Purchase Items"),
        new("scm", "scm/portal-users", "SCM-004", "외부 사용자 관리", "Portal Users"),
        new("portal", "portal/orders", "PORTAL-001", "발주 조회", "Orders"),
        new("portal", "portal/due-orders", "PORTAL-002", "납품 생성", "Delivery Creation"),
        new("portal", "portal/deliveries", "PORTAL-002", "납품서 관리", "Delivery Management"),
        new("portal", "portal/packing-quantities", "PORTAL-003", "적입량 관리", "Packing Quantities"),
        // -- WH --
        new("wh", "wh/inventory",       "WH-01", "자재 재고조회",   "Material Inventory Search"),
        new("wh", "wh/stock-count",      "WH-02", "자재 재고 실사", "Material Stock Count"),
        new("wh", "wh/lot-tracking",    "WH-03", "창고 LOT 추적", "Warehouse LOT Tracking"),
        new("wh", "wh/picking-orders",   "WH-04", "피킹 오더", "Picking Orders"),
        new("wh", "wh/inbound-tracking", "WH-05", "입고 추적", "Inbound Tracking"),
        new("wh", "wh/local-label-print","WH-06", "로컬 라벨 인쇄", "Local Label Print"),
        new("wh", "wh/pda-system",      "WH-07", "PDA 시스템", "PDA System"),
        new("wh", "wh/log-history",      "WH-08", "이력", "History"),
        new("wh", "wh/location-map",    "WH-003", "로케이션 맵", "Location Map"),

        // -- FG --
        new("fg", "fg/inventory",       "FG-01", "완반제품 재고조회", "FG Inventory Search"),
        new("fg", "fg/stock-count",      "FG-02", "완반제품 재고 실사", "FG Stock Count"),
        new("fg", "fg/lot-tracking",    "FG-03", "완반제품 LOT 추적", "FG Lot Tracking"),
        new("fg", "fg/shipping-orders",  "FG-04", "출하", "Shipments"),
        new("fg", "fg/customer-returns", "FG-05", "고객사 리턴", "Customer Returns"),
        new("fg", "fg/pda-system",       "FG-06", "PDA 시스템", "PDA System"),
        new("fg", "fg/history",          "FG-07", "이력", "History"),

        // ── PP ──
        new("pp", "pp/forecast",         "PP-001", "수요 예측",        "Forecast"),
        new("pp", "pp/supply-plan-import", "PP-002", "공급계획 가져오기",  "Supply Plan Import"),
        new("pp", "pp/plan-confirm",     "PP-003", "계획 확정",        "Plan Confirm"),
        new("pp", "pp/work-order",       "PP-004", "작업 지시",        "Work Order"),
        new("pp", "pp/mrp",              "PP-005", "MRP",             "MRP"),
        new("pp", "pp/purchase-req",     "PP-006", "구매 요청",        "Purchase Req"),
        new("pp", "pp/aps-plan",         "PP-APS", "APS 생산계획",     "APS Production Plan"),
        new("pp", "pp/calendar",         "CAL",    "캘린더",          "Calendar"),
        new("pp", "pp/line-schedule",    "LSB",    "라인 일정",        "Line Schedule"),
        new("pp", "pp/oee",              "OEE",    "라인 OEE",        "Line OEE"),
        new("pp", "pp/downtime",         "DTL",    "비가동 이력",      "Downtime Log"),
        new("pp", "pp/downtime-monitor", "ODM",    "비가동 모니터",    "Downtime Monitor"),
        new("pp", "pp/delivery",         "OTD",    "납기 준수율",      "On-Time Delivery"),
        new("pp", "pp/lot",              "LOT",    "LOT 조회",        "LOT Lookup"),

        // ── MNT ──
        new("mnt", "mnt/equipment-card", "MNT-001", "설비 카드",   "Equipment Card"),
        new("mnt", "mnt/failure",        "MNT-002", "고장 등록",   "Failure Register"),
        new("mnt", "mnt/oee-analysis",   "MNT-003", "OEE 분석",   "OEE Analysis"),
        new("mnt", "mnt/mold",           "MNT-004", "금형 관리",   "Mold Management"),
        new("mnt", "mnt/pm-schedule",    "MNT-005", "설비 PM 일정", "Equipment PM Schedule"),
        new("mnt", "mnt/downtime",       "MNT-006", "비가동 이력", "Downtime Log"),
        new("mnt", "mnt/work-order",     "MNT-007", "작업 지시",   "Work Order"),
        new("mnt", "mnt/spare-parts",    "MNT-008", "예비 부품",   "Spare Parts"),
        new("mnt", "mnt/dashboard",      "MNT-009", "대시보드",    "Dashboard"),
        new("mnt", "mnt/maint-pm-schedule", "MNT-010", "보전 PM 일정", "Maintenance PM Schedule"),

        // ── RPT ──
        new("rpt", "rpt/dashboard",          "RPT-001", "대시보드",      "Dashboard"),
        new("rpt", "rpt/daily-production",   "RPT-002", "일별 생산 실적", "Daily Production"),
        new("rpt", "rpt/defect-pareto",      "RPT-003", "불량 파레토",    "Defect Pareto"),
        new("rpt", "rpt/daily-shipment",     "RPT-004", "일별 출하 현황", "Daily Shipment"),
        new("rpt", "rpt/on-time",            "RPT-005", "납기 준수율",    "On-Time Delivery"),
        new("rpt", "rpt/inventory",          "RPT-006", "재고 현황",      "Inventory Status"),
        new("rpt", "rpt/equipment-oee",      "RPT-007", "설비 OEE",      "Equipment OEE"),
        new("rpt", "rpt/monthly-kpi",        "RPT-008", "월간 KPI",      "Monthly KPI"),
        new("rpt", "rpt/schedule-adherence", "RPT-009", "계획 준수율",    "Schedule Adherence"),

        // ── MD (Rp/Fd/Re/Rm/Ql 서브폴더 이동 경로 반영) ──
        new("md", "md/rp/line",                "MD-001", "공장/라인 기준정보 관리", "Factory / Line Master"),
        new("md", "md/rp/station",             "MD-002", "작업 위치 관리",         "Station Master"),
        new("md", "md/fd/items",               "MD-003", "제품 기준정보 관리",     "Product Item Master"),
        new("md", "md/fd/bom",                 "MD-004", "BOM 관리",             "BOM Management"),
        new("md", "md/rp/bop",                 "MD-005", "BOP 관리",             "BOP Management"),
        new("md", "md/rp/work-center",         "MD-006", "Work Center 관리",     "Work Center Management"),
        new("md", "md/re/mold",                "MD-007", "금형 기준정보 관리",     "Mold Master"),
        new("md", "md/rm/paint-fabric",        "MD-008", "원부자재 기준정보 관리",  "Paint & Fabric Master"),
        new("md", "md/re/vendor",              "MD-009", "공급업체 기준정보 관리",  "Vendor Master"),
        new("md", "md/ql/customer",            "MD-010", "고객사 기준정보 관리",    "Customer Master"),
        new("md", "md/ql/shipment-dest",       "MD-011", "출하처 기준정보 관리",    "Shipment Destination Master"),
        new("md", "md/ql/defect-code",         "MD-012", "불량유형 기준정보 관리",  "Defect Code Master"),
        new("md", "md/ql/defect-cause",        "MD-013", "불량원인 기준정보 관리",  "Defect Cause Master"),
        new("md", "md/re/equipment",           "MD-014", "설비 기준정보 관리",     "Equipment Master"),
        new("md", "md/re/oven",                "MD-015", "건조로 기준정보 관리",    "Oven Master"),
        new("md", "md/re/jig",                 "MD-016", "지그 기준정보 관리",     "Jig Master"),
        new("md", "md/ql/inspection-standard", "MD-017", "검사기준 기준정보 관리",  "Inspection Standard Master"),
        new("md", "md/fd/location",            "MD-018", "창고/로케이션 기준정보 관리", "Warehouse Location Master"),
        new("md", "md/fd/uom",                 "MD-019", "단위 관리",             "UOM Master"),
        new("md", "md/rm/rfid-tag",            "MD-020", "RFID 태그 관리",        "RFID Tag Master"),
        new("md", "md/rm/ral-color",           "MD-021", "RAL 색상 관리",         "RAL Color Master"),
        new("md", "md/rm/rfid-reader",         "MD-022", "RFID 리더 관리",        "RFID Reader Master"),
        new("md", "md/ql/packaging-spec",      "MD-023", "포장 사양 관리",         "Packaging Spec Master"),
        new("md", "md/ql/label-template",      "MD-024", "라벨 템플릿 관리",       "Label Template Master"),
        new("md", "md/re/reason-code",         "MD-025", "사유 코드 관리",         "Reason Code Master"),
        new("md", "md/re/spare-part",          "MD-026", "예비품 마스터",          "Spare Part Master"),
        new("md", "md/rp/pm-template",         "MD-027", "PM 템플릿 관리",        "PM Template Master"),
        new("md", "md/rp/line-time-pattern",   "MD-028", "라인 시간 패턴 관리",     "Line Time Pattern Master"),
        new("md", "md/ql/recipe",              "MD-029", "레시피 관리",           "Recipe Master"),
        new("md", "md/ql/common-code",         "MD-030", "코드 기준정보 관리",     "Common Code Master"),
        new("md", "md/fd/workers",             "MD-032", "현장 작업자 관리",       "Worker Master"),
        new("md", "md/fd/line-supervisors",    "MD-033", "라인 책임자 관리",    "Line Supervisor Master"),
        new("md", "md/ql/pallet",              "MD-034", "팔레트 관리",           "Pallet Master"),
        new("md", "md/rp/inj-cond-item",       "MD-035", "사출 조건 항목 관리",    "Injection Condition Item Master"),
        new("md", "md/hr/labor-position",      "MD-036", "인력 포지션 관리",       "Labor Position Master", "HR"),
        new("md", "md/hr/staffing-plan",       "MD-037", "인력 운영계획",          "Staffing Plan", "HR"),
        new("md", "md/hr/attendance",          "MD-038", "인력 투입 현황",         "Labor Attendance", "HR"),
        new("md", "md/hr/line-uph",            "MD-039", "라인 생산성(UPH) 분석",  "Line Productivity (UPH)", "HR"),

        // ── SYS ──
        new("sys", "sys/users",         "SYS-001", "사용자 관리",         "User Management"),
        new("sys", "sys/roles",         "SYS-002", "역할 관리",           "Role Management"),
        new("sys", "sys/screens",       "SYS-003", "화면 관리",           "Screen Management"),
        new("sys", "sys/rbac",          "SYS-004", "역할/권한 관리 (RBAC)", "Role & Permission (RBAC)"),
        new("sys", "sys/calendar",      "SYS-005", "공장 캘린더",         "Factory Calendar"),
        new("sys", "sys/interfaces",    "SYS-006", "인터페이스 모니터",     "Interface Monitor"),
        new("sys", "sys/audit",         "SYS-007", "감사 로그",           "Audit Log"),
        new("sys", "sys/notifications", "SYS-008", "알림 관리",           "Notification Management"),
        new("sys", "sys/config",        "SYS-009", "시스템 설정",         "System Configuration"),
        new("sys", "sys/health",        "SYS-010", "시스템 상태",         "System Health"),
        new("sys", "sys/pda-management", "SYS-011", "PDA 관리", "PDA Management"),
        new("sys", "sys/label-printers", "SYS-012", "라벨 프린터 관리", "Label Printer Management"),
    };

    static readonly HashSet<string> HiddenItems = new(StringComparer.OrdinalIgnoreCase)
    {
        "portal/due-orders",
        "portal/delivery-notes",
        "portal/receipts",
        "wh/locations",
        "wh/location-map",
        "wh/picking-requests",
        "fg/location-map",
        "fg/shipment-plan",
        "rpt/report-center",
        "rpt/report-builder",
    };

    public static string? DisplayCode(string href) => href.Trim('/').ToLowerInvariant() switch
    {
        "scm/purchase-orders" or "scm/order-progress" => "SCM-001",
        "scm/delivery-progress" => "SCM-002",
        "scm/purchase-items" => "SCM-003",
        "scm/portal-users" => "SCM-004",
        "wh/inventory" => "WH-01",
        "wh/stock-count" => "WH-02",
        "wh/lot-tracking" => "WH-03",
        "wh/picking-orders" => "WH-04",
        "wh/inbound-tracking" => "WH-05",
        "wh/local-label-print" => "WH-06",
        "wh/pda-system" => "WH-07",
        "wh/log-history" => "WH-08",
        PdaBuildDownload.ManagementPath => "SYS-011",
        "sys/label-printers" => "SYS-012",
        "fg/inventory" => "FG-01",
        "fg/stock-count" => "FG-02",
        "fg/lot-tracking" => "FG-03",
        "fg/shipping-orders" or "fg/shipment-plan" or "fg/shipments" => "FG-04",
        "fg/customer-returns" => "FG-05",
        "fg/pda-system" => "FG-06",
        "fg/history" => "FG-07",
        "portal/orders" or "portal/due-orders" => "PORTAL-001",
        "portal/deliveries" => "PORTAL-002",
        "portal/packing-quantities" => "PORTAL-003",
        "rpt/dashboard" or "rpt/report-center" => "RPT-001",
        "rpt/daily-production" => "RPT-002",
        "rpt/defect-pareto" => "RPT-003",
        "rpt/daily-shipment" => "RPT-004",
        "rpt/on-time" => "RPT-005",
        "rpt/inventory" => "RPT-006",
        "rpt/equipment-oee" => "RPT-007",
        "rpt/monthly-kpi" => "RPT-008",
        "rpt/schedule-adherence" => "RPT-009",
        _ => null
    };

    public static bool IsHidden(string href) => HiddenItems.Contains(href.TrimStart('/'));

    public static string CanonicalPath(string href) => href.Trim().Trim('/').ToLowerInvariant() switch
    {
        "rpt/report-center" => "rpt/dashboard",
        var path => path
    };

    public static bool IsRemovedMenu(string href)
    {
        var path = href.Trim('/');
        return path.Equals("wh/inventory-setting", StringComparison.OrdinalIgnoreCase)
            || path.Equals("scm/order-progress", StringComparison.OrdinalIgnoreCase)
            || path.Equals("wh/picking-requests", StringComparison.OrdinalIgnoreCase)
            || path.Equals("fg/location-map", StringComparison.OrdinalIgnoreCase)
            || path.Equals("fg/locations", StringComparison.OrdinalIgnoreCase)
            || path.Equals("fg/shipments", StringComparison.OrdinalIgnoreCase)
            || path.Equals("rpt/report-builder", StringComparison.OrdinalIgnoreCase)
            || path.Equals("portal/shipment-plan", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>SYS-003 화면 마스터 편집 뒤 다시 읽기(ScreenCatalogNotifier 수신 측에서 호출)</summary>
    public void Reload() { _loaded = false; Load(); }

    readonly object _reloadGate = new();
    long _reloadedVersion = -1;

    /// <summary>
    /// 화면 변경 알림(ScreenCatalogNotifier.Version)마다 한 번만 다시 읽는다 — 같은 세션의 메뉴와 홈이 같은 알림을 받아도 DB 는 한 번.
    /// 알림 핸들러가 회로 밖(스레드 풀)에서 부른다. Items 는 목록을 통째로 바꿔 끼우므로 읽는 쪽은 이전·새 목록 중 하나를 본다.
    /// </summary>
    public void ReloadFor(long version)
    {
        lock (_reloadGate)
        {
            if (_reloadedVersion == version) return;
            _reloadedVersion = version;
            Reload();
        }
    }

    public void Load()
    {
        if (_loaded) return;
        _loaded = true;
        try
        {
            var rows = _cache.Screens("WEB")   // 서버 공용 캐시 — 화면 변경 알림이 오면 다시 읽는다
                .Where(s => s.IsVisible && !string.IsNullOrEmpty(s.ProcessCode) && !string.IsNullOrEmpty(s.HRef))
                .Where(s => !IsRemovedMenu(s.HRef!))
                .OrderBy(s => InventoryMenuOrder(s.HRef!) ?? s.SortOrder ?? 999).ThenBy(s => s.ScreenCode)
                .Select(s =>
                {
                    var href = CanonicalPath(s.HRef!);
                    return new Item(
                        s.ProcessCode!.ToLowerInvariant(),
                        href,
                        DisplayCode(s.HRef!) ?? s.LidLabel ?? s.ScreenCode,
                        href switch
                        {
                            "rpt/dashboard" => "대시보드",
                            "portal/orders" => "발주 조회",
                            "fg/shipping-orders" => "출하",
                            _ => s.ScreenName
                        },
                        href switch
                        {
                            "rpt/dashboard" => "Dashboard",
                            "portal/orders" => "Orders",
                            "fg/shipping-orders" => "Shipments",
                            _ => s.ScreenNameEn ?? s.ScreenName
                        },
                        s.SubProcessCode);
                })
                .OrderBy(item => item.Href == "rpt/dashboard" ? 0 : 1)
                .ToList();

            if (rows.Count > 0)
            {
                foreach (var shortcut in FallbackItems.Where(static item => item.Href.EndsWith("/pda-system", StringComparison.Ordinal)))
                {
                    var position = rows.FindIndex(row => row.Section == shortcut.Section &&
                        row.Href is "wh/log-history" or "fg/history");
                    if (!rows.Any(row => row.Href == shortcut.Href))
                        rows.Insert(position < 0 ? rows.FindLastIndex(row => row.Section == shortcut.Section) + 1 : position, shortcut);
                }
                Items = rows;
                UsingFallback = false;
                try { SubprocessItems = _md.ListCodeItems("SUBPROCESS"); }
                catch { /* 서브그룹 정의 실패 시 MD 플랫 표시 */ }
                return;
            }
        }
        catch { /* fall through to fallback */ }

        Items = FallbackItems.ToList();
        UsingFallback = true;
    }

    private static int? InventoryMenuOrder(string href)
    {
        var code = DisplayCode(href);
        return code is not null && (code.StartsWith("WH-", StringComparison.Ordinal) || code.StartsWith("FG-", StringComparison.Ordinal))
            && int.TryParse(code.AsSpan(3), out var order) ? order : null;
    }

    // 다른 대분류에도 함께 보이는 바로가기 — SYS_Screen 은 화면당 대분류가 하나라 여기서 얹는다.
    // Items 에는 넣지 않는다(검색·즐겨찾기·현재 화면 판정은 화면당 한 건). 권한은 Href 기준이라 원본 화면 권한 그대로다.
    static readonly (string Section, string Href)[] Shortcuts =
    {
        ("scm", "md/re/vendor"),   // MD-009 공급업체 기준정보 관리
    };

    public static bool IsShortcut(string section, string href) =>
        Shortcuts.Any(s => s.Section == section && s.Href.Equals(href, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 대분류의 화면 목록(권한 필터 없음, 숨김 항목 제외). SYS_Screen.SortOrder 순이고 바로가기는 맨 아래.
    /// 원본 화면이 목록에 없으면(SYS_Screen 숨김 등) 바로가기도 없다.
    /// </summary>
    public List<Item> SectionItems(string sectionKey)
    {
        var all = Items;   // ReloadFor 가 목록을 바꿔 끼워도 한 목록만 본다
        var list = all.Where(i => i.Section == sectionKey && !IsHidden(i.Href)).ToList();
        foreach (var (section, href) in Shortcuts)
        {
            if (section != sectionKey || IsHidden(href) || list.Any(i => i.Href == href)) continue;
            if (all.FirstOrDefault(i => i.Href == href) is { } source)
                list.Add(source with { Section = section, Sub = null });
        }
        return list;
    }

    public List<MdGroup> GroupedMd(List<Item> mdItems)
    {
        // 서브그룹 노출 순서를 SYS_Screen.SortOrder(데이터) 기준으로 결정.
        // mdItems 는 SortOrder 로 이미 정렬되어 있으므로 최초 등장 순 = 데이터 순서.
        // SYS_Screen.SubProcessCode 와 공통코드 SUBPROCESS.CodeValue 는 대소문자가 다를 수 있다
        // (create_sys_screen.sql 'Fd' vs seed_md_code.sql 'FD' — 09-22 개발 DB 재구축에서 서브메뉴가 통째로 사라진 원인)
        var order = mdItems
            .Where(x => !string.IsNullOrEmpty(x.Sub) && SubprocessItems.Any(s => SubEq(s.CodeValue, x.Sub)))
            .Select(x => x.Sub!.ToUpperInvariant())
            .Distinct()
            .ToList();
        return order
            .Select((code, i) =>
            {
                var g = SubprocessItems.First(s => SubEq(s.CodeValue, code));
                return new MdGroup(
                    Key:    code,
                    Letter: ((char)('A' + i)).ToString(),
                    Ko:     g.CodeName   ?? g.CodeValue ?? "",
                    En:     g.CodeNameEn ?? g.CodeName ?? g.CodeValue ?? "",
                    Es:     SubEs.TryGetValue(code, out var subEs) ? subEs : (g.CodeNameEn ?? g.CodeValue ?? ""),
                    Items:  mdItems.Where(x => SubEq(x.Sub, code)).ToList());
            })
            .Where(g => g.Items.Count > 0)
            .ToList();
    }

    public List<Item> UngroupedMd(List<Item> mdItems)
    {
        var keys = SubprocessItems.Select(g => g.CodeValue ?? "").ToHashSet(StringComparer.OrdinalIgnoreCase);
        return mdItems.Where(x => string.IsNullOrEmpty(x.Sub) || !keys.Contains(x.Sub)).ToList();
    }

    static bool SubEq(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    // 화면/대분류의 스페인어 표기 (DB엔 KO/EN만 존재 → 인라인 공급, Href 키)
    static readonly Dictionary<string, string> EsByHref = new()
    {
        ["scm/purchase-orders"] = "Pedidos de compra",
        ["scm/order-progress"] = "Seguimiento de pedidos",
        ["scm/delivery-progress"] = "Seguimiento de entregas",
        ["scm/purchase-items"] = "Artículos de compra",
        ["scm/portal-users"] = "Usuarios del portal",
        ["portal/orders"] = "Pedidos",
        ["portal/due-orders"] = "Creación de entregas",
        ["portal/deliveries"] = "Gestión de entregas",
        ["portal/delivery-notes"] = "Notas de entrega",
        ["portal/receipts"] = "Estado de recepción",
        ["portal/packing-quantities"] = "Cantidades de empaque",
        // WH
        ["wh/location-map"] = "Mapa de Ubicaciones",
        ["fg/inventory"] = "Inventario de Semielaborados / Terminados",
        ["wh/picking-orders"] = "Órdenes de Picking",
        ["wh/picking-requests"] = "Solicitud de picking",
        ["wh/log-history"] = "Historial",
        ["wh/pda-system"] = "Sistema PDA",
        ["wh/local-label-print"] = "Impresión de etiquetas locales",
        ["wh/inbound-tracking"] = "Seguimiento de recepciones",
        ["wh/lot-tracking"] = "Rastreo de lotes de almacén",
        ["fg/lot-tracking"] = "Rastreo de lotes de productos terminados",
        ["fg/customer-returns"] = "Devoluciones de Clientes",
        ["fg/shipping-orders"] = "Envíos",
        ["fg/shipment-plan"] = "Plan de Envíos",
        ["fg/shipments"] = "Embarques",
        ["fg/history"] = "Historial",
        ["fg/pda-system"] = "Sistema PDA",
        // PP
        ["pp/forecast"] = "Pronóstico",
        ["pp/supply-plan-import"] = "Importar Plan de Suministro",
        ["pp/plan-confirm"] = "Confirmar Plan",
        ["pp/work-order"] = "Orden de Trabajo",
        ["pp/mrp"] = "MRP",
        ["pp/purchase-req"] = "Solicitud de Compra",
        ["pp/aps-plan"] = "Plan de Producción APS",
        ["pp/calendar"] = "Calendario",
        ["pp/line-schedule"] = "Programa de Línea",
        ["pp/oee"] = "OEE de Línea",
        ["pp/downtime"] = "Registro de Paradas",
        ["pp/downtime-monitor"] = "Monitor de Paradas",
        ["pp/delivery"] = "Entrega a Tiempo",
        ["pp/lot"] = "Consulta de LOT",
        // MNT
        ["mnt/equipment-card"] = "Ficha de Equipo",
        ["mnt/failure"] = "Registro de Fallos",
        ["mnt/oee-analysis"] = "Análisis OEE",
        ["mnt/mold"] = "Gestión de Moldes",
        ["mnt/pm-schedule"] = "Plan PM de Equipos",
        ["mnt/maint-pm-schedule"] = "Plan PM de Mantenimiento",
        ["mnt/downtime"] = "Registro de Paradas",
        ["mnt/work-order"] = "Orden de Trabajo",
        ["mnt/spare-parts"] = "Repuestos",
        ["mnt/dashboard"] = "Panel",
        // RPT
        ["rpt/daily-production"] = "Producción Diaria",
        ["rpt/dashboard"] = "Panel de informes",
        ["rpt/defect-pareto"] = "Pareto de Defectos",
        ["rpt/daily-shipment"] = "Envíos Diarios",
        ["rpt/on-time"] = "Entrega a Tiempo",
        ["rpt/inventory"] = "Estado de Inventario",
        ["rpt/equipment-oee"] = "OEE de Equipo",
        ["rpt/monthly-kpi"] = "KPI Mensual",
        ["rpt/schedule-adherence"] = "Cumplimiento del Programa",
        ["rpt/report-center"] = "Centro de Informes",
        ["rpt/report-builder"] = "Constructor de Informes",
        // MD
        ["md/rp/line"] = "Maestro de Fábrica / Línea",
        ["md/rp/station"] = "Maestro de Estaciones",
        ["md/fd/items"] = "Maestro de Ítems de Producto",
        ["md/fd/bom"] = "Gestión de BOM",
        ["md/rp/bop"] = "Gestión de BOP",
        ["md/rp/work-center"] = "Gestión de Centros de Trabajo",
        ["md/re/mold"] = "Maestro de Moldes",
        ["md/rm/paint-fabric"] = "Maestro de Pintura y Tela",
        ["md/re/vendor"] = "Maestro de Proveedores",
        ["md/ql/customer"] = "Maestro de Clientes",
        ["md/ql/shipment-dest"] = "Maestro de Destinos de Envío",
        ["md/ql/defect-code"] = "Maestro de Códigos de Defecto",
        ["md/ql/defect-cause"] = "Maestro de Causas de Defecto",
        ["md/re/equipment"] = "Maestro de Equipos",
        ["md/re/oven"] = "Maestro de Hornos",
        ["md/re/jig"] = "Maestro de Jigs",
        ["md/ql/inspection-standard"] = "Maestro de Estándares de Inspección",
        ["md/fd/location"] = "Maestro de Ubicaciones de Almacén",
        ["md/fd/uom"] = "Maestro de UOM",
        ["md/fd/workers"] = "Maestro de operarios",
        ["md/fd/line-supervisors"] = "Maestro de supervisores de línea",
        ["md/rm/rfid-tag"] = "Maestro de Etiquetas RFID",
        ["md/rm/ral-color"] = "Maestro de Colores RAL",
        ["md/rm/rfid-reader"] = "Maestro de Lectores RFID",
        ["md/ql/packaging-spec"] = "Maestro de Especificaciones de Embalaje",
        ["md/ql/label-template"] = "Maestro de Plantillas de Etiqueta",
        ["md/re/reason-code"] = "Maestro de Códigos de Motivo",
        ["md/re/spare-part"] = "Maestro de Repuestos",
        ["md/rp/pm-template"] = "Maestro de Plantillas PM",
        ["md/rp/line-time-pattern"] = "Maestro de Patrones de Tiempo de Línea",
        ["md/rp/inj-cond-item"] = "Maestro de Elementos de Condición de Inyección",
        ["md/ql/pallet"] = "Maestro de Pallets",
        ["md/hr/labor-position"] = "Maestro de Puestos de Personal",
        ["md/hr/staffing-plan"] = "Plan de Dotación de Personal",
        ["md/hr/attendance"] = "Asistencia de Personal",
        ["md/hr/line-uph"] = "Productividad de Línea (UPH)",
        ["md/ql/recipe"] = "Maestro de Recetas",
        ["md/ql/common-code"] = "Maestro de Códigos Comunes",
        // SYS
        ["sys/users"] = "Gestión de Usuarios",
        ["sys/roles"] = "Gestión de Roles",
        ["sys/screens"] = "Gestión de Pantallas",
        ["sys/rbac"] = "Roles y Permisos (RBAC)",
        ["sys/calendar"] = "Calendario de Fábrica",
        ["sys/interfaces"] = "Monitor de Interfaces",
        ["sys/audit"] = "Registro de Auditoría",
        ["sys/notifications"] = "Gestión de Notificaciones",
        ["sys/config"] = "Configuración del Sistema",
        ["sys/health"] = "Estado del Sistema",
        [PdaBuildDownload.ManagementPath] = "Gestión de PDA",
        ["sys/label-printers"] = "Gestión de Impresoras de Etiquetas",
    };

    // MD 서브그룹(SUBPROCESS 공통코드) 스페인어 표기 (CodeValue 키)
    static readonly Dictionary<string, string> SubEs = new()
    {
        ["FD"] = "Fundamentos",
        ["RP"] = "Ruta y Producción",
        ["RE"] = "Recursos y Equipos",
        ["RM"] = "Materias Primas y Pintura",
        ["QL"] = "Calidad y Logística",
        ["HR"] = "Personal",
    };

    public static string? EsFor(string href) => EsByHref.TryGetValue(href, out var v) ? v : null;

    /// <summary>언어별 화면 라벨 (ko / en / es — es 미제공은 en 폴백)</summary>
    public static string Label(Item item, string lang) => lang switch
    {
        "en" => item.En,
        "es" => EsFor(item.Href) ?? item.En,
        _    => item.Ko,
    };
    public static string Label(Section sec, string lang) => lang switch { "en" => sec.En, "es" => sec.Es, _ => sec.Ko };
}
