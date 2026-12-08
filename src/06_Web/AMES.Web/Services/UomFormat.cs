using AMES.Contracts.Formatting;
using AMES.Data.Repositories;
using AMES.Data.Services;

namespace AMES.Web.Services;

/// <summary>
/// 화면 수량 표시를 단위 마스터(MD_Uom.DecimalPrec) 자릿수로 맞추고, 단위는 기호(MD_Uom.Symbol)로 보인다. 자릿수 규칙은 <see cref="UomQty"/>.
/// 사전은 5분 캐시이며 MD 단위 화면 저장 직후 <see cref="Invalidate"/> 로 바로 갱신한다.
/// 비활성 단위도 사전에 넣는다 — 과거 데이터가 그 단위로 남아 있다.
/// </summary>
public sealed class UomFormat(MasterDataRepository md, ILogger<UomFormat> logger)
{
    static readonly TimeSpan Ttl = TimeSpan.FromMinutes(5);
    readonly object _gate = new();
    UomPrecisionMap? _map;
    Dictionary<string, string> _symbols = new(StringComparer.OrdinalIgnoreCase);
    UomConversion _conversion = new([]);
    Dictionary<string, string> _itemOper = new(StringComparer.OrdinalIgnoreCase);
    DateTime _loadedAt;

    UomPrecisionMap Map()
    {
        var m = _map;
        if (m is not null && DateTime.UtcNow - _loadedAt < Ttl) return m;
        lock (_gate)
        {
            if (_map is not null && DateTime.UtcNow - _loadedAt < Ttl) return _map;
            try
            {
                var rows = md.ListUoms(includeRetired: true);
                _symbols = rows.Where(u => !string.IsNullOrWhiteSpace(u.Symbol))
                               .GroupBy(u => u.UOMCode.Trim(), StringComparer.OrdinalIgnoreCase)
                               .ToDictionary(g => g.Key, g => g.First().Symbol!.Trim(), StringComparer.OrdinalIgnoreCase);
                _conversion = new UomConversion(rows);
                try { _itemOper = md.ListItemOperUoms(); }
                catch (Exception ex) { logger.LogWarning(ex, "Item operational UOM load failed"); }   // OperUOM 컬럼 전(마이그레이션 전)이면 기본 단위 그대로
                _map = new UomPrecisionMap(rows
                    .Where(u => u.DecimalPrec is not null)
                    .Select(u => KeyValuePair.Create(u.UOMCode, u.DecimalPrec!.Value)));
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "UOM precision load failed");
                _map ??= UomPrecisionMap.Empty;
            }
            _loadedAt = DateTime.UtcNow;
            return _map;
        }
    }

    public void Invalidate() { lock (_gate) { _map = null; } }

    /// <summary>단위 환산(MD_Uom 기준 단위·계수, 11-30) — 같은 5분 캐시. 운영용 UOM 표시·입력에 쓴다.</summary>
    public UomConversion Conversion { get { Map(); return _conversion; } }

    /// <summary>
    /// 품목의 운영 단위(11-30) — 품목에 운영용 UOM 이 있고 저장 단위(unit)와 호환되면 그 단위, 아니면 저장 단위 그대로.
    /// SCM 화면이 저장값(기본 UOM = SAP 단위)을 운영 단위로 보일 때 쓴다. 품목 저장 직후엔 <see cref="Invalidate"/>.
    /// </summary>
    public string OperUnit(string? item, string? unit)
    {
        Map();
        if (string.IsNullOrWhiteSpace(item) || string.IsNullOrWhiteSpace(unit)) return unit ?? "";
        return _itemOper.TryGetValue(item.Trim(), out var oper) && _conversion.CanConvert(unit, oper) ? oper : unit;
    }

    /// <summary>운영 단위 수량 = 저장 수량 × 이 값(운영 단위가 같으면 1).</summary>
    public decimal OperFactor(string? item, string? unit)
    {
        if (string.IsNullOrWhiteSpace(unit)) return 1m;   // 단위가 없는 품목(UOM 미등록)은 환산하지 않는다 — null 단위를 Factor 에 넘기면 NullReferenceException
        var oper = OperUnit(item, unit);
        return string.Equals(oper, unit, StringComparison.OrdinalIgnoreCase) ? 1m : _conversion.Factor(unit, oper);
    }

    /// <summary>저장값을 운영 단위로 — 수량.</summary>
    public decimal OperQty(string? item, decimal qty, string? unit) => qty * OperFactor(item, unit);

    /// <summary>저장값을 운영 단위로 — 단위당 가격(수량과 반대로 나눈다).</summary>
    public decimal OperPrice(string? item, decimal price, string? unit) => price / OperFactor(item, unit);

    /// <summary>"수량 기호" 를 운영 단위로.</summary>
    public string OperQtyUnit(string? item, decimal qty, string? unit)
    {
        var oper = OperUnit(item, unit);
        return QtyUnit(OperQty(item, qty, unit), oper);
    }

    /// <summary>단위 없이 숫자만 — 천 단위 구분, 소수는 있을 때만(최대 3자리). 단위는 따로 「단위」 열에 보일 때(12-01).</summary>
    public static string Plain(decimal value) => decimal.Round(value, 3).ToString("#,##0.###", System.Globalization.CultureInfo.InvariantCulture);

    public int? Digits(string? unit) => Map().Digits(unit);

    public string Qty(decimal value, string? unit) => Map().Qty(value, unit);

    public string Qty(decimal? value, string? unit, string empty = "—") => value is { } v ? Qty(v, unit) : empty;

    public string ItemQty(decimal? value,string? unit,string? category)=>value is not { } qty?"—":
        string.Equals(category,"RESIN",StringComparison.OrdinalIgnoreCase)&&string.Equals(unit,"KG",StringComparison.OrdinalIgnoreCase)
            ?PortalResinUnits.KilogramText(qty,"#,##0"):Qty(qty,unit);

    /// <summary>"수량 기호" — 자릿수는 단위 코드로, 뒤에 붙는 단위는 기호(<see cref="Sym"/>)로 보인다.</summary>
    public string QtyUnit(decimal value, string? unit)
    {
        var qty = Qty(value, unit);
        return Sym(unit) is { Length: > 0 } s ? $"{qty} {s}" : qty;
    }

    /// <summary>
    /// 화면에 보일 단위 — MD_Uom.Symbol 을 저장된 값 그대로(대소문자 포함, 10-07 사용자 결정). 기호가 비었거나 모르는 단위면 코드 그대로,
    /// 코드가 비면 그대로(null·빈 값) 돌려준다 — 호출 쪽의 "—" 대체 규칙을 바꾸지 않는다.
    /// 웹 화면·인쇄물만 기호로 보이고, 저장값·검색·정렬·CSV/엑셀 내보내기는 단위 코드 그대로다.
    /// </summary>
    public string? Sym(string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) return code;
        Map();
        return _symbols.TryGetValue(code.Trim(), out var s) ? s : code;
    }
}
