namespace AMES.Web.Services;

public sealed class PortalResinUnits(IEnumerable<string> resinItems)
{
    readonly HashSet<string> _resin = resinItems.ToHashSet(StringComparer.OrdinalIgnoreCase);

    public decimal Factor(string item, string unit)
        => _resin.Contains(item) && IsUnit(unit, "G") ? 0.001m : 1m;

    public string Unit(string item, string unit)
        => _resin.Contains(item) && (IsUnit(unit, "G") || IsUnit(unit, "KG")) ? "KG" : unit;

    public static bool IsKilogram(string? unit) => unit?.Trim().Equals("KG", StringComparison.OrdinalIgnoreCase) == true;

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
