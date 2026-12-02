using AMES.Contracts.Dto;
using AMES.Data.Repositories;

namespace AMES.Data.Services;

/// <summary>
/// 작업지시 팝업 「흐름」 보기의 그래프 — 세 묶음(12-01 정리): 계획(수주 ↓ 계획 ↓ 작업지시, 왼쪽 세로) → 생산(공정 단계 한 줄, 단계마다 슬롯·실적·LOT 칩)
/// → 물류(팔레트 → 창고 → 출고 → 납품 고객). 묶음은 Node.Group 으로 표시하고 화면이 노드를 감싸는 상자(Graph.Groups)를 그린다.
/// 화면(React Flow)이 그대로 그리도록 좌표·색 상태까지 정한다. 순수 함수라 테스트한다(WoFlowGraphTests).
/// </summary>
public static class WoFlowGraph
{
    public sealed record Node(string Id, string Kind, string KindLabel, string Title, IReadOnlyList<string> Lines,
        string? Status, string? Href, string? LinkText, int X, int Y, string? StatusLabel = null, double? Progress = null, IReadOnlyList<OperatorRow>? OperatorRows = null, IReadOnlyList<Chip>? Chips = null,
        string? TitleKey = null, IReadOnlyList<string?>? LineKeys = null, string? Group = null);
    /// <summary>노드 안의 눌러 볼 수 있는 칩 — 흐름 보기의 LOT 번호(Key = LOT 번호). 누르면 화면이 LOT 팝업을 연다.</summary>
    public sealed record Chip(string Text, string Key);
    /// <summary>공정 담당자 한 줄 — 담당자마다 한 줄씩 보인다. Live = 지금 작업 중(강조).</summary>
    public sealed record OperatorRow(string Text, bool Live);
    public sealed record Edge(string Id, string Source, string Target, bool Animated, string? Label, string? SourceHandle = null, string? TargetHandle = null);
    /// <summary>묶음 상자 — 화면이 Group 이 같은 노드들을 감싸 그리고 Label 을 붙인다.</summary>
    public sealed record GroupBox(string Id, string Label);
    public sealed record Graph(IReadOnlyList<Node> Nodes, IReadOnlyList<Edge> Edges, IReadOnlyList<GroupBox>? Groups = null);

    /// <summary>화면에 보이는 말(번역된 문구). 키가 아니라 값을 받아 순수 함수로 둔다.</summary>
    public sealed record Texts(string So, string Plan, string Wo, string Step, string Slots, string Result,
        string Good, string Defect, string SlotUnit, string Run, string OpenLink, string SourcePlan003, string SourceManual, string SourceNone,
        string Done = "", string Running = "", string Waiting = "", string Cancelled = "",
        string Pallet = "Pallet", string PalletUnit = "", string PalletShipped = "Shipped", string PalletUnplaced = "—",
        string Warehouse = "Warehouse", string Ship = "Shipment", string Arrive = "Customer arrival",
        string NotShipped = "Not shipped", string MoveCount = "moves",
        string GroupPlan = "Plan", string GroupProd = "Production", string GroupLogi = "Logistics");

    /// <summary>창고 노드에 보일 거래 줄 최대 수 — 넘치면 최근 것만.</summary>
    const int WhLines = 8;

    // 노드 폭 260 + 진행 중 확대(1.12배) 여유 + 간격 — 공정 노드끼리 겹치지 않게 열 간격은 노드 폭보다 충분히 크게
    // const int ColW = 600, RowH = 400;
    // const int ColW = 560, RowH = 360;   // 공정 노드 폭 460(담당자 줄이 한 줄에 들어가는 폭) + 간격
    // const int ColW = 480, RowH = 360;   // 공정 노드 폭 460(담당자 줄이 한 줄에 들어가는 폭) + 간격
    // 12-01 묶음 배치 — 계획 묶음은 x 0 에 세로(RowV 간격), 생산·물류는 작업지시와 같은 줄(y 2·RowV)에 가로.
    // 노드 폭은 화면 NODE_W(공정 380, 나머지 330). 묶음 사이는 GroupGap 만큼 띄워 상자가 겹치지 않게.
    // 12-01 2차: 세 묶음의 위쪽을 맞춘다(모두 y 0 부터). 물류는 팔레트 | 창고 ↓ 출고 ↓ 납품 고객(한 열, 3차).
    // 12-01 4차: Y 는 노드 「가운데」 — 화면(wo-flow.jsx)이 처음 그릴 때 실제 높이의 절반만큼 올려 가운데를 맞춘다.
    // 세 묶음의 가운데를 y 0 한 줄에: 계획 묶음은 계획 노드(수주 위·작업지시 아래), 생산은 공정 단계, 물류는 팔레트와 출고
    // (팔레트 오른쪽 열에 창고 위 · 출고 가운데 · 납품 고객 아래).
    const int PlanDY = 190, StepW = 380, StepDX = 440, LogiDX = 400, GroupGap = 120, WhDY = 270, ArriveDY = 210;
    const int StepX0 = 330 + GroupGap;
    public const string GPlan = "plan", GProd = "prod", GLogi = "logi";

    static string Label(string status, Texts x) => status switch { "done" => x.Done, "cur" => x.Running, "bad" => x.Cancelled, _ => x.Waiting };
    static double Pct(decimal done, decimal total) => total <= 0 ? 0 : (double)Math.Min(100m, done * 100m / total);

    public static Graph Build(WorkOrderDto wo, IReadOnlyList<WorkOrderRepository.StepRow> steps, WorkOrderRepository.WoTraceRow? t, Texts x,
        IReadOnlyDictionary<string, IReadOnlyList<OperatorRow>>? operators = null, IReadOnlyList<WorkOrderRepository.WoLotRow>? lots = null, IReadOnlyList<WorkOrderRepository.WoStepTrace>? stepTrace = null,
        IReadOnlyList<WorkOrderRepository.WoPalletRow>? pallets = null, IReadOnlyList<WorkOrderRepository.WoStationRow>? stations = null,
        IReadOnlyList<WorkOrderRepository.WoPalletEvent>? palletEvents = null, string? customerName = null)
    {
        var nodes = new List<Node>();
        var edges = new List<Edge>();
        var woStatus = wo.Status == "Cancelled" ? "bad" : wo.Status is "Closed" or "Completed" ? "done" : wo.Status == "In Progress" ? "cur" : "todo";

        // ── 계획 묶음(왼쪽 세로) — 수주 ↓ 계획 ↓ 작업지시 ──
        var soText = t?.SoNumber is null ? "—" : t.SoNumber + (t.SoLineNo is int ln ? "-" + ln : "");
        nodes.Add(new Node("so", "so", x.So, soText,
            [$"{t?.CustomerId ?? "—"} · {(t?.SoQty is decimal q ? q.ToString("#,0") + " EA" : "—")}", t?.SoDue is DateTime d ? d.ToString("yyyy-MM-dd") : "—"],
            null, null, null, 0, -PlanDY, Group: GPlan));

        nodes.Add(PlanNode(wo, t, x));
        edges.Add(new Edge("so-plan", "so", "plan", false, null, "b", "t"));

        // 작업지시 — 라인 슬롯(전에는 따로 노드)은 한 줄로
        var woLines = new List<string> { wo.ItemNo, $"{wo.OrderQty:#,0} EA · {wo.CompletedQty:#,0} ({(int)wo.ProgressPct}%)" };
        if (t is { SlotCount: > 0 })
            woLines.Add($"{x.Slots} {t.SlotCount} · {t.SlotQty:#,0} EA" +
                        (t.SlotFrom is DateTime a ? " · " + a.ToString("MM-dd") + (t.SlotTo is DateTime b && b != a ? "~" + b.ToString("MM-dd") : "") : ""));
        nodes.Add(new Node("wo", "wo", x.Wo, wo.WoNumber, woLines, woStatus, null, null, 0, PlanDY, Label(woStatus, x), Pct(wo.CompletedQty, wo.OrderQty), Group: GPlan));
        edges.Add(new Edge("plan-wo", "plan", "wo", false, null, "b", "t"));

        // ── 생산 묶음 — 공정 단계가 작업지시 오른쪽으로 한 줄. 단계마다 그 라인의 슬롯·실적·LOT 을 함께(전에는 슬롯·실적 노드에 모여 있었다) ──
        var prev = "wo";
        var lotsByStep = AssignLots(steps, lots);
        for (var i = 0; i < steps.Count; i++)
        {
            var s = steps[i];
            var id = "step" + i;
            var st = s.Status == "Closed" ? "done" : s.Status == "In Progress" ? "cur" : "todo";
            IReadOnlyList<OperatorRow>? rows = null;
            var hasOp = s.LineId is not null && operators is not null && operators.TryGetValue(s.LineId, out rows);
            var lines = new List<string> { s.LineId ?? "—", $"{s.CompletedQty:#,0} / {wo.OrderQty:#,0} EA" };
            var keys = new List<string?> { null, null };
            // 라인 아래 워크스테이션별 실적 — 스테이션 코드·양품 수량. 스테이션이 기록되지 않은 실적(이전·PDA·웹)은 "—" 한 줄, 그것뿐이면 보이지 않는다
            var stLines = (stations ?? []).Where(z => z.ProcessCode == s.ProcessCode)
                .OrderBy(z => z.StationCode is null).ThenBy(z => z.StationCode)
                .Select(z => $"{z.StationCode ?? "—"} · {z.GoodQty:#,0} EA").ToList();
            if (stLines.Count > 0 && !(stLines.Count == 1 && stLines[0].StartsWith("— ")))
            {
                lines.AddRange(stLines);
                keys.AddRange(stLines.Select(_ => (string?)null));
            }
            // 슬롯·실적 — 실적 줄을 누르면 그 공정의 생산품(LOT) 전체 화면
            if (stepTrace?.FirstOrDefault(z => z.StepSeq == s.StepSeq) is { } tr)
            {
                if (tr.SlotCount > 0) { lines.Add($"{x.Slots} {tr.SlotCount} · {tr.SlotQty:#,0} EA"); keys.Add(null); }
                lines.Add($"{x.Good} {tr.GoodQty:#,0} · {x.Defect} {tr.DefectCount} · LOT {tr.LotCount}");
                keys.Add("lots:" + s.ProcessCode);
            }
            var chips = lotsByStep[i];
            nodes.Add(new Node(id, "step", $"{x.Step} {s.StepSeq}", s.ProcessCode, lines,
                st, null, null, StepX0 + i * StepDX, 0, Label(st, x), Pct(s.CompletedQty, wo.OrderQty),
                hasOp ? rows : null, chips.Count > 0 ? chips : null, LineKeys: keys.Any(k => k is not null) ? keys : null, Group: GProd));
            edges.Add(new Edge($"{prev}-{id}", prev, id, st == "cur", null));
            prev = id;
        }
        // 단계가 없으면(라우팅 전) LOT 은 작업지시 노드에
        if (steps.Count == 0 && lotsByStep.Count == 1 && lotsByStep[0].Count > 0)
            nodes[^1] = nodes[^1] with { Chips = lotsByStep[0] };

        // ── 물류 묶음 — 팔레트 → 창고 → 출고 → 납품 고객. 팔레트가 없으면 두지 않는다 ──
        if (pallets is { Count: > 0 })
        {
            var x0 = steps.Count == 0 ? StepX0 : StepX0 + (steps.Count - 1) * StepDX + StepW + GroupGap;
            var plLines = pallets.Select(p => p.Shipped
                ? $"{p.Stage} · {p.PalletNo} · {x.PalletShipped}{(p.ShippedAt is DateTime sa ? " " + sa.ToString("yyyy-MM-dd") : "")}"
                : p.Stage == "WH"
                    ? $"{p.Stage} · {p.PalletNo} · {p.Qty:#,0} EA · {(string.IsNullOrEmpty(p.LocationNo) ? x.PalletUnplaced : p.LocationNo)}"
                    : $"{p.Stage} · {p.PalletNo} · {p.Qty:#,0} EA").ToList();
            var allShipped = pallets.Any(p => p.Shipped) && !pallets.Any(p => p.Stage == "WH");
            nodes.Add(new Node("pallet", "pallet", x.Pallet, $"{pallets.Select(p => p.PalletNo).Distinct().Count()} {x.PalletUnit}", plLines, allShipped ? "done" : null, null, null, x0, 0,
                allShipped ? x.PalletShipped : null, Group: GLogi));
            edges.Add(new Edge($"{prev}-pallet", prev, "pallet", false, null));
            AddLogistics(nodes, edges, pallets, palletEvents ?? [], x, t?.CustomerId, customerName, x0);
        }

        var groups = new List<GroupBox> { new(GPlan, x.GroupPlan) };
        if (steps.Count > 0) groups.Add(new(GProd, x.GroupProd));
        if (pallets is { Count: > 0 }) groups.Add(new(GLogi, x.GroupLogi));
        return new Graph(nodes, edges, groups);
    }

    /// <summary>
    /// LOT 칩을 공정 단계에 나눈다 — LOT 의 공정과 같은 첫 단계, 공정이 없거나 맞는 단계가 없으면 마지막 단계.
    /// 단계가 없으면 [0] 하나에 전부(작업지시 노드에 붙인다).
    /// </summary>
    static List<List<Chip>> AssignLots(IReadOnlyList<WorkOrderRepository.StepRow> steps, IReadOnlyList<WorkOrderRepository.WoLotRow>? lots)
    {
        var res = Enumerable.Range(0, Math.Max(1, steps.Count)).Select(_ => new List<Chip>()).ToList();
        foreach (var l in lots ?? [])
        {
            var i = steps.Count == 0 ? 0 : steps.ToList().FindIndex(s => string.Equals(s.ProcessCode, l.ProcessCode, StringComparison.OrdinalIgnoreCase));
            res[i < 0 ? res.Count - 1 : i].Add(new Chip(l.LotCode, l.LotCode));
        }
        return res;
    }

    /// <summary>
    /// 팔레트 뒤 물류 — 창고(입고·위치 이동 이력, 현재 위치) → 출고(출하 확정·출하 묶음·고객) → 납품 고객.
    /// 납품 고객은 어느 고객에게 가는지만 보인다 — 출하된 고객, 출하 전이면 수주 고객. 도착 확인 프로세스는 아직 정하지 않아(12-01 사용자)
    /// 상태(완료·대기)를 두지 않는다. 프로세스가 정해지면 이 노드에 도착 상태를 잇는다.
    /// </summary>
    static void AddLogistics(List<Node> nodes, List<Edge> edges, IReadOnlyList<WorkOrderRepository.WoPalletRow> pallets,
        IReadOnlyList<WorkOrderRepository.WoPalletEvent> events, Texts x, string? soCustomer, string? customerName, int x0)
    {
        static string P(string pallet) => pallet.Length == 0 ? "LOT" : pallet;
        var whEvents = events.Where(e => e.Kind is "IN" or "MOVE" or "OUT" or "ADJ" or "RETURN").ToList();
        var shipEvents = events.Where(e => e.Kind == "SHIP").ToList();
        var inStock = pallets.Where(p => p.Stage == "WH").ToList();
        var shippedPallets = pallets.Where(p => p.Shipped).Select(p => p.PalletNo).Distinct().Count();
        var allPallets = pallets.Where(p => p.Stage is "WH" or "SHIP").Select(p => p.PalletNo).Distinct().Count();

        // 창고 — 최근 거래 WhLines 줄(오래된 것 → 최근 순), 그 뒤 지금 창고에 남은 팔레트 위치
        var whLines = whEvents.Skip(Math.Max(0, whEvents.Count - WhLines)).Select(e =>
            $"{e.At:MM-dd HH:mm} · {P(e.PalletNo)} · {e.Kind} · {(e.FromLocation is { } fr ? fr + " → " : "")}{e.Location ?? "—"}").ToList();
        if (whEvents.Count > WhLines) whLines.Insert(0, $"… +{whEvents.Count - WhLines}");
        var whStatus = inStock.Count > 0 ? "cur" : shippedPallets > 0 ? "done" : null;
        var whTitle = inStock.Count > 0
            ? string.Join(", ", inStock.Select(p => p.LocationNo ?? x.PalletUnplaced).Distinct().Take(3)) + (inStock.Select(p => p.LocationNo).Distinct().Count() > 3 ? " …" : "")
            : $"{whEvents.Count} {x.MoveCount}";
        nodes.Add(new Node("wh", "wh", x.Warehouse, whTitle, whLines.Count > 0 ? whLines : ["—"], whStatus, null, null, x0 + LogiDX, -WhDY,
            whStatus is null ? null : Label(whStatus, x), Group: GLogi));
        edges.Add(new Edge("pallet-wh", "pallet", "wh", whStatus == "cur", null));

        // 출고 — 출하 확정 한 건마다 한 줄(팔레트 · 출하 묶음 · 고객 · 트레일러)
        var shipLines = shipEvents.Select(e =>
            $"{e.At:MM-dd HH:mm} · {P(e.PalletNo)}{(e.DeliveryNo is { } dn ? " · " + dn : "")}{(e.CustomerId is { } c ? " · " + c : "")}{(e.TrailerNo is { Length: > 0 } tr ? " · " + tr : "")}").ToList();
        var shipStatus = shippedPallets == 0 ? "todo" : shippedPallets >= allPallets ? "done" : "cur";
        var shipTitle = shippedPallets == 0 ? x.NotShipped : allPallets > 0 ? $"{shippedPallets} / {allPallets} {x.PalletUnit}".TrimEnd() : $"{shipEvents.Count}";
        nodes.Add(new Node("ship", "ship", x.Ship, shipTitle, shipLines.Count > 0 ? shipLines : ["—"], shipStatus, null, null, x0 + LogiDX, 0,
            shipStatus == "todo" ? x.NotShipped : shipStatus == "done" ? x.PalletShipped : Label(shipStatus, x), Group: GLogi));
        edges.Add(new Edge("wh-ship", "wh", "ship", false, null, "b", "t"));   // 창고 아래 → 출고 위

        // 납품 고객 — 출하된 고객, 없으면 수주 고객. 이름은 수주 고객과 같을 때만 붙인다
        var cust = shipEvents.Select(e => e.CustomerId).Where(c => !string.IsNullOrEmpty(c)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (cust.Count == 0 && !string.IsNullOrEmpty(soCustomer)) cust.Add(soCustomer);
        var custLines = cust.Select(c => string.Equals(c, soCustomer, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(customerName) ? $"{c} · {customerName}" : c!).ToList();
        nodes.Add(new Node("arrive", "arrive", x.Arrive, cust.Count > 0 ? string.Join(", ", cust) : "—", custLines.Count > 0 ? custLines : ["—"], null, null, null, x0 + LogiDX, ArriveDY, Group: GLogi));
        edges.Add(new Edge("ship-arrive", "ship", "arrive", false, null, "b", "t"));   // 출고 아래 → 납품 고객 위
    }

    static Node PlanNode(WorkOrderDto wo, WorkOrderRepository.WoTraceRow? t, Texts x)
    {
        if (wo.SourceType == "APS" && int.TryParse(wo.SourceRef, out var run))
            return new Node("plan", "plan", x.Plan, $"APS {x.Run} #{run}", [t?.ApsStatus ?? "—", t?.ApsAt is DateTime d ? d.ToString("yyyy-MM-dd HH:mm") : "—"],
                null, $"/pp/aps-plan?run={run}", x.OpenLink, 0, 0, Group: GPlan);
        var name = wo.SourceType switch { "PLAN003" => x.SourcePlan003, "MANUAL" => x.SourceManual, _ => x.SourceNone };
        return new Node("plan", "plan", x.Plan, name, [wo.SourceRef ?? "—"], null, null, null, 0, 0, Group: GPlan);
    }
}
