namespace AMES.Web.Services;

public sealed class PortalResinUnits(IEnumerable<string> resinItems)
{
    readonly HashSet<string> _resin = resinItems.ToHashSet(StringComparer.OrdinalIgnoreCase);

    public decimal Factor(string item, string unit)
        => _resin.Contains(item) && IsUnit(unit, "G") ? 0.001m : 1m;

    public string Unit(string item, string unit)
        => _resin.Contains(item) && (IsUnit(unit, "G") || IsUnit(unit, "KG")) ? "KG" : unit;

    public static bool IsKilogram(string? unit) => unit?.Trim().Equals("KG", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>kg 정수 표시(소수부 버림). 단 0 &lt; |값| &lt; 1 은 0 으로 보이지 않게 소수 그대로 보인다(150 g → 0.15).</summary>
    public static string KilogramText(decimal quantity, string format = "N0", IFormatProvider? provider = null)
        => quantity != 0 && Math.Abs(quantity) < 1
            ? quantity.ToString("0.######", provider)
            : decimal.Truncate(quantity).ToString(format, provider);

    public static bool IsValidDeliveryQuantity(decimal qty, string displayUnit, decimal factor)
    {
        if (qty < 0 || qty > 999999999.999m * factor) return false;
        if (!IsKilogram(displayUnit)) return decimal.Truncate(qty) == qty;
        var storedQty = qty / factor;
        return decimal.Round(storedQty, 3) == storedQty;
    }

    static bool IsUnit(string unit, string expected)
        => unit.Trim().Equals(expected, StringComparison.OrdinalIgnoreCase);
}
