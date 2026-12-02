using AMES.Contracts.Dto;
using AMES.Data.Repositories;
using AMES.Data.Services;
using Xunit;

namespace AMES.Data.Tests;

// 작업지시 흐름 그래프 — 계획 묶음(수주 ↓ 계획 ↓ 작업지시) → 생산 묶음(단계마다 슬롯·실적·LOT) → 물류 묶음(팔레트 → 창고 → 출고 → 고객)
public class WoFlowGraphTests
{
    static readonly WoFlowGraph.Texts T = new("So", "Plan", "Wo", "Step", "Slots", "Result", "Good", "Defect", "slots", "run", "open", "PP-003", "Manual", "None", "Done", "Running", "Waiting", "Cancelled");

    static WorkOrderDto Wo(string? type, string? sref, string status = "Released") => new()
    {
        WoId = 1, WoNumber = "WO-1", ItemNo = "I", ItemName = "n", OrderQty = 10, OpenQty = 10, CompletedQty = 0,
        LineId = "", Status = status, SourceType = type, SourceRef = sref,
    };

    static WorkOrderRepository.WoTraceRow Trace(string? type, string? sref) => new(
        "WO-1", type, sref, "SO-1", 10, "SESV", 10m, new DateTime(2026, 11, 17), 2, new DateTime(2026, 11, 17), new DateTime(2026, 11, 18), 10m, 4m, 1, 2, "Saved", new DateTime(2026, 11, 16));

    [Fact]
    public void Aps_plan_links_to_its_run_and_every_node_is_connected()
    {
        var steps = new[] { new WorkOrderRepository.StepRow(1, 10, "INJ", "L1", "In Progress", 4m, "I"), new WorkOrderRepository.StepRow(2, 20, "IMG", "L2", "Pending", 0m, "I") };
        var g = WoFlowGraph.Build(Wo("APS", "12"), steps, Trace("APS", "12"), T);
        Assert.Contains(g.Nodes, n => n.Id == "plan" && n.Href == "/pp/aps-plan?run=12");
        Assert.Equal(g.Nodes.Count - 1, g.Edges.Count);                    // 트리 구조 — 노드마다 들어오는 간선 하나
        Assert.All(g.Edges, e => { Assert.Contains(g.Nodes, n => n.Id == e.Source); Assert.Contains(g.Nodes, n => n.Id == e.Target); });
        Assert.True(g.Edges.Single(e => e.Target == "step0").Animated);   // 진행 중 단계로 가는 간선만 움직인다
        Assert.Equal("cur", g.Nodes.Single(n => n.Id == "step0").Status);
        Assert.Equal("Running", g.Nodes.Single(n => n.Id == "step0").StatusLabel);   // 진행 중 단계는 별도 라벨
        Assert.Equal(40d, g.Nodes.Single(n => n.Id == "step0").Progress);           // 4 / 10 EA
        Assert.Equal("Waiting", g.Nodes.Single(n => n.Id == "step1").StatusLabel);
        Assert.Equal(g.Nodes.Count, g.Nodes.Select(n => n.Id).Distinct().Count());
        var toPlan = g.Edges.Single(e => e.Target == "plan");
        Assert.Equal(("b", "t"), (toPlan.SourceHandle, toPlan.TargetHandle));       // 계획 묶음은 세로 — 수주 아래 → 계획 위
        Assert.DoesNotContain(g.Nodes, n => n.Id is "slots" or "result");          // 슬롯·실적은 단계 노드 안으로(12-01)
        Assert.Equal(["plan", "plan", "plan", "prod", "prod"], g.Nodes.Select(n => n.Group));
        Assert.Equal(["plan", "prod"], g.Groups!.Select(x => x.Id));                // 팔레트가 없으면 물류 묶음 없음
        Assert.Contains("Slots 2 · 10 EA · 11-17~11-18", g.Nodes.Single(n => n.Id == "wo").Lines);   // 라인 슬롯은 작업지시 한 줄
        // 묶음끼리 겹치지 않는다 — 생산은 계획 묶음(폭 330) 오른쪽, 가운데(Y = 노드 가운데)를 계획 노드와 맞춘다
        var wo = g.Nodes.Single(n => n.Id == "wo");
        Assert.True(g.Nodes.Single(n => n.Id == "step0").X >= wo.X + 330 + 100);
        Assert.Equal(g.Nodes.Single(n => n.Id == "plan").Y, g.Nodes.Single(n => n.Id == "step0").Y);
        Assert.True(g.Nodes.Single(n => n.Id == "so").Y < 0 && wo.Y > 0);          // 수주 위 · 작업지시 아래
    }

    [Fact]
    public void Plan003_and_manual_and_legacy_show_their_own_plan_name_without_a_link()
    {
        Assert.Equal("PP-003", WoFlowGraph.Build(Wo("PLAN003", "PC-1"), [], Trace("PLAN003", "PC-1"), T).Nodes.Single(n => n.Id == "plan").Title);
        Assert.Equal("Manual", WoFlowGraph.Build(Wo("MANUAL", null), [], Trace("MANUAL", null), T).Nodes.Single(n => n.Id == "plan").Title);
        var legacy = WoFlowGraph.Build(Wo(null, null), [], null, T);
        Assert.Equal("None", legacy.Nodes.Single(n => n.Id == "plan").Title);
        Assert.Equal(2, legacy.Nodes.Single(n => n.Id == "wo").Lines.Count);   // 추적 정보가 없으면 슬롯 줄도 없다
    }

    [Fact]
    public void Step_node_lists_workstation_results_under_the_line_and_hides_unrecorded_only()
    {
        var steps = new[] { new WorkOrderRepository.StepRow(1, 10, "INJ", "L1", "In Progress", 5m, "I"), new WorkOrderRepository.StepRow(2, 20, "IMG", "L2", "Pending", 0m, "I") };
        var st = new[]
        {
            new WorkOrderRepository.WoStationRow("INJ", "INJ-S2", null, 3m, 3, null),
            new WorkOrderRepository.WoStationRow("INJ", "INJ-S1", null, 2m, 2, null),
            new WorkOrderRepository.WoStationRow("INJ", null, null, 1m, 1, null),
            new WorkOrderRepository.WoStationRow("IMG", null, null, 4m, 4, null),   // 미기록뿐이면 줄을 더하지 않는다
        };
        var g = WoFlowGraph.Build(Wo("APS", "12"), steps, Trace("APS", "12"), T, stations: st);
        var inj = g.Nodes.Single(n => n.Id == "step0").Lines;
        Assert.Equal(new[] { "L1", "5 / 10 EA", "INJ-S1 · 2 EA", "INJ-S2 · 3 EA", "— · 1 EA" }, inj);   // 스테이션 코드순, 미기록은 맨 뒤(상태는 배지에만)
        Assert.Equal(2, g.Nodes.Single(n => n.Id == "step1").Lines.Count);
    }

    [Fact]
    public void Step_node_carries_its_slots_results_and_lots()
    {
        var steps = new[] { new WorkOrderRepository.StepRow(1, 10, "INJ", "L1", "Closed", 10m, "I"), new WorkOrderRepository.StepRow(2, 20, "IMG", "L2", "In Progress", 4m, "I") };
        var tr = new[]
        {
            new WorkOrderRepository.WoStepTrace(10, "INJ", "L1", 2, 10m, 10m, 1, 2),
            new WorkOrderRepository.WoStepTrace(20, "IMG", "L2", 0, 0m, 4m, 0, 1),
        };
        var lots = new[]
        {
            new WorkOrderRepository.WoLotRow("C1", "INJ", "CONFIRMED", "I", null), new WorkOrderRepository.WoLotRow("C2", "inj", "CONFIRMED", "I", null),
            new WorkOrderRepository.WoLotRow("F1", "IMG", "CONFIRMED", "I", null), new WorkOrderRepository.WoLotRow("X1", null, "CONFIRMED", "I", null),
        };
        var g = WoFlowGraph.Build(Wo("APS", "12"), steps, Trace("APS", "12"), T, null, lots, tr);
        var inj = g.Nodes.Single(n => n.Id == "step0");
        Assert.Equal(["L1", "10 / 10 EA", "Slots 2 · 10 EA", "Good 10 · Defect 1 · LOT 2"], inj.Lines);
        Assert.Equal([null, null, null, "lots:INJ"], inj.LineKeys!);                 // 실적 줄을 누르면 그 공정 LOT 목록
        Assert.Equal(["C1", "C2"], inj.Chips!.Select(c => c.Key));
        var img = g.Nodes.Single(n => n.Id == "step1");
        Assert.Equal(["L2", "4 / 10 EA", "Good 4 · Defect 0 · LOT 1"], img.Lines);   // 슬롯 없으면 슬롯 줄 없음
        Assert.Equal(["F1", "X1"], img.Chips!.Select(c => c.Key));                   // 공정 없는 LOT 은 마지막 단계
    }

    [Fact]
    public void Pallet_node_follows_result_and_shows_location_or_shipped()
    {
        var pallets = new[]
        {
            new WorkOrderRepository.WoPalletRow("PLT-1", 40, 2, "FG-A01-01", false, null),
            new WorkOrderRepository.WoPalletRow("PLT-2", 10, 1, null, false, null),
            new WorkOrderRepository.WoPalletRow("PLT-3", 0, 1, null, true, new DateTime(2026, 11, 18), "SHIP"),
            new WorkOrderRepository.WoPalletRow("PLT-1", 12, 12, null, false, null, "INJ"),
        };
        var g = WoFlowGraph.Build(Wo("APS", "12"), [], Trace("APS", "12"), T, null, null, null, pallets);
        var n = g.Nodes.Single(x => x.Id == "pallet");
        Assert.Equal("3 ", n.Title);   // 같은 팔레트가 여러 단계에 나와도 한 개로 센다
        Assert.Equal(["WH · PLT-1 · 40 EA · FG-A01-01", "WH · PLT-2 · 10 EA · —", "SHIP · PLT-3 · Shipped 2026-11-18", "INJ · PLT-1 · 12 EA"], n.Lines);
        Assert.Contains(g.Edges, e => e.Source == "wo" && e.Target == "pallet");   // 단계가 없으면 작업지시에서 팔레트로
        Assert.Equal("logi", n.Group);
        Assert.DoesNotContain(WoFlowGraph.Build(Wo("APS", "12"), [], Trace("APS", "12"), T).Nodes, x => x.Id == "pallet");   // 팔레트가 없으면 노드 없음
    }

    [Fact]
    public void Pallet_is_followed_by_warehouse_shipment_and_customer_arrival()
    {
        var pallets = new[]
        {
            new WorkOrderRepository.WoPalletRow("PLT-1", 40, 2, "FA02A1F1", false, null),
            new WorkOrderRepository.WoPalletRow("PLT-2", 0, 2, null, true, new DateTime(2026, 11, 30), "SHIP"),
        };
        var ev = new[]
        {
            new WorkOrderRepository.WoPalletEvent("PLT-2", new DateTime(2026, 11, 28, 9, 0, 0), "IN", null, "FA01A1F1", null, 2, 20, "100", null),
            new WorkOrderRepository.WoPalletEvent("PLT-2", new DateTime(2026, 11, 29, 9, 0, 0), "MOVE", null, "FA02A1F1", "FA01A1F1", 2, 20, "100", null),
            new WorkOrderRepository.WoPalletEvent("PLT-2", new DateTime(2026, 11, 30, 8, 0, 0), "SHIP", null, "FA02A1F1", null, 2, 20, "100", null, "DLV-1", "TR-9", "SESV", "Shipped"),
        };
        var g = WoFlowGraph.Build(Wo("APS", "12"), [], Trace("APS", "12"), T, null, null, null, pallets, null, ev);

        var wh = g.Nodes.Single(n => n.Id == "wh");
        Assert.Equal("cur", wh.Status);   // PLT-1 이 아직 창고에 있다
        Assert.Equal("FA02A1F1", wh.Title);
        Assert.Equal(["11-28 09:00 · PLT-2 · IN · FA01A1F1", "11-29 09:00 · PLT-2 · MOVE · FA01A1F1 → FA02A1F1"], wh.Lines);

        var ship = g.Nodes.Single(n => n.Id == "ship");
        Assert.Equal("cur", ship.Status);   // 2 팔레트 중 1 출하
        Assert.Equal(["11-30 08:00 · PLT-2 · DLV-1 · SESV · TR-9"], ship.Lines);

        var arrive = g.Nodes.Single(n => n.Id == "arrive");
        Assert.Equal("SESV", arrive.Title);
        Assert.Null(arrive.Status);   // 도착 확인 프로세스가 없어 상태를 두지 않는다
        // 출하 전이면 수주 고객(이름 포함)을 보인다
        var before = WoFlowGraph.Build(Wo("APS", "12"), [], Trace("APS", "12"), T, null, null, null, [pallets[0]], null, [], "Seoyon E-Hwa");
        var bn = before.Nodes.Single(n => n.Id == "arrive");
        Assert.Equal("SESV", bn.Title);
        Assert.Equal(["SESV · Seoyon E-Hwa"], bn.Lines);
        Assert.Contains(g.Edges, e => e.Source == "pallet" && e.Target == "wh");
        Assert.Contains(g.Edges, e => e.Source == "wh" && e.Target == "ship");
        Assert.Contains(g.Edges, e => e.Source == "ship" && e.Target == "arrive");
        // 물류 배치 — 팔레트 오른쪽 열에 창고 ↓ 출고 ↓ 납품 고객(아래→위 핸들), 출고는 팔레트와 가운데를 맞춘다
        var whN = g.Nodes.Single(n => n.Id == "wh"); var shipN = g.Nodes.Single(n => n.Id == "ship"); var arrN = g.Nodes.Single(n => n.Id == "arrive");
        Assert.Equal(whN.X, shipN.X);
        Assert.True(shipN.Y > whN.Y);
        Assert.Equal(g.Nodes.Single(n => n.Id == "pallet").Y, shipN.Y);
        Assert.True(shipN.X > g.Nodes.Single(n => n.Id == "pallet").X);
        Assert.Equal(whN.X, arrN.X);
        Assert.True(arrN.Y > shipN.Y);
        Assert.Equal(("b", "t"), (g.Edges.Single(e => e.Id == "ship-arrive").SourceHandle, g.Edges.Single(e => e.Id == "ship-arrive").TargetHandle));
        Assert.Equal(("b", "t"), (g.Edges.Single(e => e.Id == "wh-ship").SourceHandle, g.Edges.Single(e => e.Id == "wh-ship").TargetHandle));
    }

    [Fact]
    public void Without_steps_the_lots_go_on_the_work_order_node()
    {
        var lots = new[] { new WorkOrderRepository.WoLotRow("LOT-A1", "INJ", "CONFIRMED", "I", null), new WorkOrderRepository.WoLotRow("LOT-A2", "INJ", "CONFIRMED", "I", null) };
        var g = WoFlowGraph.Build(Wo("APS", "12"), [], Trace("APS", "12"), T, null, lots);
        Assert.Equal(["LOT-A1", "LOT-A2"], g.Nodes.Single(n => n.Id == "wo").Chips!.Select(c => c.Key));
        Assert.Null(WoFlowGraph.Build(Wo("APS", "12"), [], Trace("APS", "12"), T).Nodes.Single(n => n.Id == "wo").Chips);   // LOT 이 없으면 칩 없음
    }
}
