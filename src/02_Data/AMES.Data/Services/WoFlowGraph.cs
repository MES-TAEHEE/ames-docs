using AMES.Contracts.Dto;
using AMES.Data.Repositories;

namespace AMES.Data.Services;

/// <summary>
/// 작업지시 팝업 「흐름」 보기의 그래프 — 수주 → 계획 → 작업지시 → (공정 단계 …) 와 작업지시 → 라인 슬롯 → 실적.
/// 화면(React Flow)이 그대로 그리도록 좌표·색 상태까지 정한다. 순수 함수라 테스트한다(WoFlowGraphTests).
/// </summary>
public static class WoFlowGraph
{
    public sealed record Node(string Id, string Kind, string KindLabel, string Title, IReadOnlyList<string> Lines,
        string? Status, string? Href, string? LinkText, int X, int Y, string? StatusLabel = null, double? Progress = null, IReadOnlyList<OperatorRow>? OperatorRows = null, IReadOnlyList<Chip>? Chips = null,
        string? TitleKey = null, IReadOnlyList<string?>? LineKeys = null);
    /// <summary>노드 안의 눌러 볼 수 있는 칩 — 흐름 보기의 LOT 번호(Key = LOT 번호). 누르면 화면이 LOT 팝업을 연다.</summary>
    public sealed record Chip(string Text, string Key);
    /// <summary>공정 담당자 한 줄 — 담당자마다 한 줄씩 보인다. Live = 지금 작업 중(강조).</summary>
    public sealed record OperatorRow(string Text, bool Live);
    public sealed record Edge(string Id, string Source, string Target, bool Animated, string? Label, string? SourceHandle = null, string? TargetHandle = null);
    public sealed record Graph(IReadOnlyList<Node> Nodes, IReadOnlyList<Edge> Edges);

    /// <summary>화면에 보이는 말(번역된 문구). 키가 아니라 값을 받아 순수 함수로 둔다.</summary>
    public sealed record Texts(string So, string Plan, string Wo, string Step, string Slots, string Result,
        string Good, string Defect, string SlotUnit, string Run, string OpenLink, string SourcePlan003, string SourceManual, string SourceNone,
        string Done = "", string Running = "", string Waiting = "", string Cancelled = "",
        string Pallet = "Pallet", string PalletUnit = "", string PalletShipped = "Shipped", string PalletUnplaced = "—",
        string Warehouse = "Warehouse", string Ship = "Shipment", string Arrive = "Customer arrival",
        string NotShipped = "Not shipped", string MoveCount = "moves");

    /// <summary>창고 노드에 보일 거래 줄 최대 수 — 넘치면 최근 것만.</summary>
    const int WhLines = 8;

    // 노드 폭 260 + 진행 중 확대(1.12배) 여유 + 간격 — 공정 노드끼리 겹치지 않게 열 간격은 노드 폭보다 충분히 크게
    // const int ColW = 600, RowH = 400;
    // const int ColW = 560, RowH = 360;   // 공정 노드 폭 460(담당자 줄이 한 줄에 들어가는 폭) + 간격
    const int ColW = 480, RowH = 360;   // 공정 노드 폭 460(담당자 줄이 한 줄에 들어가는 폭) + 간격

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

        // 수주
        var soText = t?.SoNumber is null ? "—" : t.SoNumber + (t.SoLineNo is int ln ? "-" + ln : "");
        nodes.Add(new Node("so", "so", x.So, soText,
            [$"{t?.CustomerId ?? "—"} · {(t?.SoQty is decimal q ? q.ToString("#,0") + " EA" : "—")}", t?.SoDue is DateTime d ? d.ToString("yyyy-MM-dd") : "—"],
            null, null, null, 0, 0));

        // 계획 — APS 는 실행 화면으로 이어진다
        var plan = PlanNode(wo, t, x);
        nodes.Add(plan);
        edges.Add(new Edge("so-plan", "so", "plan", false, null));

        // 작업지시
        nodes.Add(new Node("wo", "wo", x.Wo, wo.WoNumber,
            [$"{wo.ItemNo}", $"{wo.OrderQty:#,0} EA · {wo.CompletedQty:#,0} ({(int)wo.ProgressPct}%)", wo.Status],
            woStatus, null, null, 2 * ColW, 0, Label(woStatus, x), Pct(wo.CompletedQty, wo.OrderQty)));
        edges.Add(new Edge("plan-wo", "plan", "wo", false, null));

        // 공정 단계 — 작업지시에서 이어서 한 줄로
        var prev = "wo";
        for (var i = 0; i < steps.Count; i++)
        {
            var s = steps[i];
            var id = "step" + i;
            var st = s.Status == "Closed" ? "done" : s.Status == "In Progress" ? "cur" : "todo";
            IReadOnlyList<OperatorRow>? rows = null;
            var hasOp = s.LineId is not null && operators is not null && operators.TryGetValue(s.LineId, out rows);
            // 라인 아래 워크스테이션별 실적 — 라인 줄 다음에 스테이션 코드·양품 수량. 스테이션이 기록되지 않은 실적(이전·PDA·웹)은 "—" 한 줄.
            var stLines = (stations ?? []).Where(z => z.ProcessCode == s.ProcessCode)
                .OrderBy(z => z.StationCode is null).ThenBy(z => z.StationCode)
                .Select(z => $"{z.StationCode ?? "—"} · {z.GoodQty:#,0} EA").ToList();
            var lines = new List<string> { s.LineId ?? "—", $"{s.CompletedQty:#,0} / {wo.OrderQty:#,0} EA", s.Status };
            if (stLines.Count > 0 && !(stLines.Count == 1 && stLines[0].StartsWith("— "))) lines.AddRange(stLines);   // 미기록만 있으면 보이지 않는다
            nodes.Add(new Node(id, "step", $"{x.Step} {s.StepSeq}", s.ProcessCode,
                lines,
                st, null, null, (3 + i) * ColW, 0, Label(st, x), Pct(s.CompletedQty, wo.OrderQty),
                hasOp ? rows : null));
            edges.Add(new Edge($"{prev}-{id}", prev, id, st == "cur", null));
            prev = id;
        }

        // 라인 슬롯 → 실적 — 작업지시 아래
        if (t is not null)
        {
            var span = t.SlotFrom is DateTime a ? a.ToString("yyyy-MM-dd") + (t.SlotTo is DateTime b && b != a ? " ~ " + b.ToString("yyyy-MM-dd") : "") : "—";
            // 슬롯·실적은 공정 단계별로 보인다 — 합계는 INJ 와 IMG 를 더해 같은 제품이 두 번 세어지기 때문(주문 10 인데 20)
            var stepLines = stepTrace is { Count: > 0 };
            var slotLines = stepLines
                ? stepTrace!.Where(s => s.SlotCount > 0).Select(s => $"{s.ProcessCode} {s.LineId} · {s.SlotQty:#,0} EA").Append(span).ToList()
                : new List<string> { $"{t.SlotQty:#,0} EA", span };
            nodes.Add(new Node("slots", "slot", x.Slots, $"{t.SlotCount} {x.SlotUnit}", slotLines, null, "/pp/line-schedule", x.OpenLink, 2 * ColW, RowH));
            // 작업지시 아래(b)에서 나와 슬롯 위(t)로 들어간다 — 슬롯이 작업지시 바로 아래 줄에 놓인다
            edges.Add(new Edge("wo-slots", "wo", "slots", false, null, "b", "t"));
            // 실적 — 제목은 마지막 공정(작업지시 완료 수량과 같은 기준), 줄은 공정별 양품·불량·LOT
            var finalGood = stepLines ? stepTrace!.OrderBy(s => s.StepSeq).Last().GoodQty : t.GoodQty;
            var resultLines = stepLines
                ? stepTrace!.Select(s => $"{s.ProcessCode} · {x.Good} {s.GoodQty:#,0} · {x.Defect} {s.DefectCount} · LOT {s.LotCount}").ToList()
                : new List<string> { $"{x.Defect} {t.DefectCount}", $"LOT {Math.Max(t.LotCount, lots?.Count ?? 0)}" };
            // 「양품」(제목)과 공정별 줄을 누르면 그 작업지시의 생산품(LOT) 전체 화면으로 넘어간다 — 키 lots / lots:공정
            var lineKeys = stepLines ? stepTrace!.Select(s => (string?)("lots:" + s.ProcessCode)).ToList() : null;
            // LOT 칩은 공정마다 묶어 앞에 공정 이름 칩(Key 없음)을 둔다
            List<Chip>? chips = null;
            if (lots is { Count: > 0 })
            {
                chips = new List<Chip>();
                foreach (var g in lots.GroupBy(l => l.ProcessCode ?? ""))
                {
                    if (!string.IsNullOrEmpty(g.Key)) chips.Add(new Chip(g.Key, ""));
                    chips.AddRange(g.Select(l => new Chip(l.LotCode, l.LotCode)));
                }
            }
            nodes.Add(new Node("result", "result", x.Result, $"{x.Good} {finalGood:#,0}", resultLines, finalGood > 0 ? "done" : null, null, null, 3 * ColW, RowH, Chips: chips, TitleKey: "lots", LineKeys: lineKeys));
            edges.Add(new Edge("slots-result", "slots", "result", false, null));

            // 팔레트 — 실적(LOT)이 실린 팔레트와 위치·출하 상태. 팔레트가 없으면 노드를 두지 않는다
            if (pallets is { Count: > 0 })
            {
                var plLines = pallets.Select(p => p.Shipped
                    ? $"{p.Stage} · {p.PalletNo} · {x.PalletShipped}{(p.ShippedAt is DateTime sa ? " " + sa.ToString("yyyy-MM-dd") : "")}"
                    : p.Stage == "WH"
                        ? $"{p.Stage} · {p.PalletNo} · {p.Qty:#,0} EA · {(string.IsNullOrEmpty(p.LocationNo) ? x.PalletUnplaced : p.LocationNo)}"
                        : $"{p.Stage} · {p.PalletNo} · {p.Qty:#,0} EA").ToList();
                var allShipped = pallets.Any(p => p.Shipped) && !pallets.Any(p => p.Stage == "WH");
                nodes.Add(new Node("pallet", "pallet", x.Pallet, $"{pallets.Select(p => p.PalletNo).Distinct().Count()} {x.PalletUnit}", plLines, allShipped ? "done" : null, null, null, 4 * ColW, RowH,
                    allShipped ? x.PalletShipped : null));
                edges.Add(new Edge("result-pallet", "result", "pallet", false, null));
                AddLogistics(nodes, edges, pallets, palletEvents ?? [], x, t?.CustomerId, customerName);
            }
        }
        return new Graph(nodes, edges);
    }

    /// <summary>
    /// 팔레트 뒤 물류 — 창고(입고·위치 이동 이력, 현재 위치) → 출고(출하 확정·출하 묶음·고객) → 납품 고객.
    /// 납품 고객은 어느 고객에게 가는지만 보인다 — 출하된 고객, 출하 전이면 수주 고객. 도착 확인 프로세스는 아직 정하지 않아(12-01 사용자)
    /// 상태(완료·대기)를 두지 않는다. 프로세스가 정해지면 이 노드에 도착 상태를 잇는다.
    /// </summary>
    static void AddLogistics(List<Node> nodes, List<Edge> edges, IReadOnlyList<WorkOrderRepository.WoPalletRow> pallets,
        IReadOnlyList<WorkOrderRepository.WoPalletEvent> events, Texts x, string? soCustomer, string? customerName)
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
        nodes.Add(new Node("wh", "wh", x.Warehouse, whTitle, whLines.Count > 0 ? whLines : ["—"], whStatus, null, null, 5 * ColW, RowH,
            whStatus is null ? null : Label(whStatus, x)));
        edges.Add(new Edge("pallet-wh", "pallet", "wh", whStatus == "cur", null));

        // 출고 — 출하 확정 한 건마다 한 줄(팔레트 · 출하 묶음 · 고객 · 트레일러)
        var shipLines = shipEvents.Select(e =>
            $"{e.At:MM-dd HH:mm} · {P(e.PalletNo)}{(e.DeliveryNo is { } dn ? " · " + dn : "")}{(e.CustomerId is { } c ? " · " + c : "")}{(e.TrailerNo is { Length: > 0 } tr ? " · " + tr : "")}").ToList();
        var shipStatus = shippedPallets == 0 ? "todo" : shippedPallets >= allPallets ? "done" : "cur";
        var shipTitle = shippedPallets == 0 ? x.NotShipped : allPallets > 0 ? $"{shippedPallets} / {allPallets} {x.PalletUnit}".TrimEnd() : $"{shipEvents.Count}";
        nodes.Add(new Node("ship", "ship", x.Ship, shipTitle, shipLines.Count > 0 ? shipLines : ["—"], shipStatus, null, null, 6 * ColW, RowH,
            shipStatus == "todo" ? x.NotShipped : shipStatus == "done" ? x.PalletShipped : Label(shipStatus, x)));
        edges.Add(new Edge("wh-ship", "wh", "ship", false, null));

        // 납품 고객 — 출하된 고객, 없으면 수주 고객. 이름은 수주 고객과 같을 때만 붙인다
        var cust = shipEvents.Select(e => e.CustomerId).Where(c => !string.IsNullOrEmpty(c)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (cust.Count == 0 && !string.IsNullOrEmpty(soCustomer)) cust.Add(soCustomer);
        var custLines = cust.Select(c => string.Equals(c, soCustomer, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(customerName) ? $"{c} · {customerName}" : c!).ToList();
        nodes.Add(new Node("arrive", "arrive", x.Arrive, cust.Count > 0 ? string.Join(", ", cust) : "—", custLines.Count > 0 ? custLines : ["—"], null, null, null, 7 * ColW, RowH));
        edges.Add(new Edge("ship-arrive", "ship", "arrive", false, null));
    }

    static Node PlanNode(WorkOrderDto wo, WorkOrderRepository.WoTraceRow? t, Texts x)
    {
        if (wo.SourceType == "APS" && int.TryParse(wo.SourceRef, out var run))
            return new Node("plan", "plan", x.Plan, $"APS {x.Run} #{run}", [t?.ApsStatus ?? "—", t?.ApsAt is DateTime d ? d.ToString("yyyy-MM-dd HH:mm") : "—"],
                null, $"/pp/aps-plan?run={run}", x.OpenLink, ColW, 0);
        var name = wo.SourceType switch { "PLAN003" => x.SourcePlan003, "MANUAL" => x.SourceManual, _ => x.SourceNone };
        return new Node("plan", "plan", x.Plan, name, [wo.SourceRef ?? "—"], null, null, null, ColW, 0);
    }
}
