using AMES.Data.Repositories;

namespace AMES.Data.Services;

/// <summary>
/// WO 팝업 「팔레트 이력」 묶기 규칙(12-01 사용자 결정). 정본 테스트 PalletEventRulesTests.
/// 현장은 LOT 을 하나씩 스캔해 확정하므로 생산 입고·적치 이동이 LOT 마다 몇 초씩 다른 시각에 남는다 — 시각이 같을 때만 묶으면
/// 한 팔레트 적재가 수십 줄이 된다. 그래서 LOT 단위 거래(<see cref="WorkOrderRepository.WoPalletRawRow"/>)를
///  · 팔레트마다 시간순으로 보며, 바로 앞 묶음과 「같은 종류 · 같은 위치(이동은 이전→이후까지)」이고 간격이 <see cref="MaxGap"/> 이내면 이어 붙인다.
///  · 팔레트 적재(PACK)와 그 생산 입고(PROD)는 한 묶음 — 둘 다 있으면 「적재·입고」(PACKIN). 다른 공정(Stage)의 PACK 이 나오면 새 묶음(같은 팔레트 번호를 다른 공정에 다시 쓴 경우).
///  · 출하(SHIP)는 출하 확정 한 건(ShipmentID)마다 한 줄.
/// 묶인 LOT 은 <see cref="WorkOrderRepository.WoPalletEvent.Lots"/> 로 남겨 화면이 줄을 누르면 상세 팝업으로 보인다.
/// </summary>
public static class PalletEventRules
{
    public static readonly TimeSpan MaxGap = TimeSpan.FromMinutes(30);

    static int KindOrder(string kind) => kind switch { "PACK" => 0, "PROD" => 1, "SHIP" => 3, _ => 2 };

    static string MergeKey(WorkOrderRepository.WoPalletRawRow r) => r.Kind switch
    {
        "PACK" or "PROD" => "P",
        "SHIP" => "SHIP:" + r.ShipmentId,
        "MOVE" => $"MOVE:{WorkOrderRepository.MoveFrom(r.Note)}>{r.Location}",
        _ => $"{r.Kind}:{r.Location}",
    };

    sealed class Bucket(string pallet, string key)
    {
        public string Pallet { get; } = pallet;
        public string Key { get; } = key;
        public List<WorkOrderRepository.WoPalletRawRow> Rows { get; } = new();
        public bool HasPack => Rows.Any(r => r.Kind == "PACK");
        public string? PackStage => Rows.FirstOrDefault(r => r.Kind == "PACK")?.Stage;
        public DateTime End => Rows[^1].At;
    }

    public static List<WorkOrderRepository.WoPalletEvent> Group(IEnumerable<WorkOrderRepository.WoPalletRawRow> raw)
    {
        var groups = new List<Bucket>();
        var open = new Dictionary<string, Bucket>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in raw.OrderBy(r => r.At).ThenBy(r => KindOrder(r.Kind)).ThenBy(r => r.LotNo, StringComparer.Ordinal))
        {
            var key = MergeKey(r);
            open.TryGetValue(r.PalletNo, out var g);
            // 적재는 LOT 마다 한 건씩이라 이어 붙이되, 다른 공정(Stage)의 적재가 나오면 새 줄 — 같은 팔레트 번호를 다른 공정에 다시 쓴 경우
            var otherStage = r.Kind == "PACK" && g is { HasPack: true } && !string.Equals(g.PackStage, r.Stage, StringComparison.OrdinalIgnoreCase);
            var merge = g is not null && g.Key == key && r.At - g.End <= MaxGap && !otherStage;
            if (!merge)
            {
                g = new Bucket(r.PalletNo, key);
                groups.Add(g);
                open[r.PalletNo] = g;
            }
            g!.Rows.Add(r);
        }
        return groups.Select(ToEvent).OrderBy(e => e.At).ThenBy(e => e.PalletNo, StringComparer.Ordinal).ToList();
    }

    static WorkOrderRepository.WoPalletEvent ToEvent(Bucket g)
    {
        var rows = g.Rows;
        var first = rows[0];
        var kind = g.Key == "P" ? (g.HasPack && rows.Any(r => r.Kind == "PROD") ? "PACKIN" : g.HasPack ? "PACK" : "PROD") : first.Kind;
        // LOT 마다 한 줄 — 적재(PACK)와 입고(PROD)가 같은 LOT 이면 수량이 있는 입고 줄을 쓴다
        var lots = rows.GroupBy(r => r.LotNo, StringComparer.OrdinalIgnoreCase)
            .Select(lg =>
            {
                var pick = lg.FirstOrDefault(x => x.Qty is not null) ?? lg.First();
                return new WorkOrderRepository.WoPalletLotRow(pick.LotNo, pick.PartNo ?? lg.Select(x => x.PartNo).FirstOrDefault(p => p is not null),
                    lg.Min(x => x.At), pick.Qty, pick.Location, pick.Kind == "MOVE" ? WorkOrderRepository.MoveFrom(pick.Note) : null, pick.Actor, pick.Note);
            })
            .OrderBy(l => l.At).ThenBy(l => l.LotNo, StringComparer.Ordinal).ToList();
        var qtyLots = lots.Where(l => l.Qty is not null).ToList();
        var actors = rows.Select(r => r.Actor).Where(a => !string.IsNullOrWhiteSpace(a)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var last = rows[^1];
        var ship = rows.FirstOrDefault(r => r.Kind == "SHIP");
        return new WorkOrderRepository.WoPalletEvent(
            g.Pallet, first.At, kind,
            rows.Select(r => r.Stage).FirstOrDefault(s => !string.IsNullOrEmpty(s)),
            rows.Select(r => r.Location).LastOrDefault(l => !string.IsNullOrEmpty(l)),
            kind == "MOVE" ? WorkOrderRepository.MoveFrom(first.Note) : null,
            lots.Count, qtyLots.Count > 0 ? qtyLots.Sum(l => l.Qty!.Value) : null,
            actors.Count == 0 ? null : actors[0], lots.Count == 1 ? lots[0].Note : null,
            ship?.DeliveryNo, ship?.TrailerNo, ship?.CustomerId, ship?.DeliveryStatus,
            last.At > first.At ? last.At : null, lots, actors.Count);
    }
}
