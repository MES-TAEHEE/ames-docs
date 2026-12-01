using AMES.Data.Repositories;

namespace AMES.Data.Services;

/// <summary>
/// 단위 환산(11-30) — 단위 마스터(MD_Uom)의 분류(UOMCategory)·기준 단위·환산 계수(ConvFactor = 기준 단위 몇 개인지)로만 바꾼다.
/// 같은 기준 단위로 이어지는 단위끼리만 호환된다 — 예) G(기준)·KG(1000 G) 는 서로 바뀌고, 기준이 따로인 LB·EA·SHT 는 다른 단위와 바뀌지 않는다.
/// 기준 단위 찾기: 기준(BaseFlag) 단위는 자기 자신, 아니면 BaseUOM, 그것도 없으면 같은 분류에 기준 단위가 딱 하나일 때 그 단위(예: FT → M).
/// 품목의 운영용 UOM(MD_Item.OperUOM)은 기본 UOM(SAP 단위)과 호환되는 단위만 고를 수 있다 — 저장값은 언제나 기본 UOM.
/// </summary>
public sealed class UomConversion
{
    readonly Dictionary<string, (string Base, decimal Factor)> _units = new(StringComparer.OrdinalIgnoreCase);

    public UomConversion(IEnumerable<MasterDataRepository.UomRow> rows)
    {
        var list = rows.Where(u => !string.IsNullOrWhiteSpace(u.UOMCode)).ToList();
        var basesByCategory = list.Where(u => u.BaseFlag && !string.IsNullOrWhiteSpace(u.UOMCategory))
            .GroupBy(u => u.UOMCategory!.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Select(u => u.UOMCode.Trim()).ToList(), StringComparer.OrdinalIgnoreCase);
        foreach (var u in list)
        {
            var code = u.UOMCode.Trim();
            string? baseUnit = u.BaseFlag ? code
                : !string.IsNullOrWhiteSpace(u.BaseUOM) ? u.BaseUOM.Trim()
                : u.UOMCategory is { } cat && basesByCategory.TryGetValue(cat.Trim(), out var bases) && bases.Count == 1 ? bases[0]
                : null;
            var factor = u.BaseFlag ? 1m : u.ConvFactor ?? 0m;
            if (baseUnit is null || factor <= 0) continue;   // 기준을 모르면 환산하지 않는다(자기 자신과만 같다)
            _units[code] = (baseUnit, factor);
        }
    }

    /// <summary>두 단위가 서로 바뀌는가 — 같은 코드는 언제나 true(마스터에 없어도).</summary>
    public bool CanConvert(string? from, string? to)
    {
        if (string.IsNullOrWhiteSpace(from) || string.IsNullOrWhiteSpace(to)) return false;
        if (string.Equals(from.Trim(), to.Trim(), StringComparison.OrdinalIgnoreCase)) return true;
        return _units.TryGetValue(from.Trim(), out var a) && _units.TryGetValue(to.Trim(), out var b)
            && string.Equals(a.Base, b.Base, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>from 1 개가 to 몇 개인지 — 호환되지 않으면 예외.</summary>
    public decimal Factor(string from, string to)
    {
        if (string.Equals(from.Trim(), to.Trim(), StringComparison.OrdinalIgnoreCase)) return 1m;
        if (!CanConvert(from, to)) throw new InvalidOperationException($"Unit {from} cannot be converted to {to}.");
        return _units[from.Trim()].Factor / _units[to.Trim()].Factor;
    }

    /// <summary>수량을 from 단위에서 to 단위로.</summary>
    public decimal Convert(decimal qty, string from, string to) => qty * Factor(from, to);

    /// <summary>단위당 가격을 from 단위에서 to 단위로(수량과 반대로 나눈다).</summary>
    public decimal ConvertPrice(decimal pricePerUnit, string from, string to) => pricePerUnit / Factor(from, to);

    /// <summary>이 단위와 바꿀 수 있는 단위 코드(자기 포함).</summary>
    public IEnumerable<string> CompatibleWith(string? unit, IEnumerable<string> candidates)
        => candidates.Where(c => CanConvert(unit, c));

    /// <summary>품목의 실제 운영 단위 — 운영용 UOM 이 비었거나 기본 UOM 과 호환되지 않으면 기본 UOM.</summary>
    public string Operational(string? defaultUom, string? operUom)
        => !string.IsNullOrWhiteSpace(operUom) && CanConvert(defaultUom, operUom) ? operUom.Trim() : defaultUom?.Trim() ?? "";
}
