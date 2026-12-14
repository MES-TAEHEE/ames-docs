using AMES.Contracts.Dto;

namespace AMES.Pda.Services;

internal sealed class PdaPartText
{
    private static readonly string[] LabelHeadings = ["PART NUMBER", "PART NO", "PART NAME", "DESCRIPTION", "DESC", "PRODUCT"];
    private readonly (LocalLabelPart Part, string Code, string Name)[] _parts;
    private readonly string[] _sortedPartCodes;

    public PdaPartText(IEnumerable<LocalLabelPart> parts)
    {
        _parts = parts.Select(part => (part, Normalize(part.PartNo), Normalize(part.PartName))).ToArray();
        _sortedPartCodes = _parts.Select(part => part.Code).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
    }

    public static string Normalize(string text) =>
        string.Concat(text.Where(char.IsLetterOrDigit)).ToUpperInvariant();

    public IReadOnlyList<LocalLabelPart> Find(string text, out string matchedText)
    {
        var query = Normalize(WithoutHeading(text.Trim()));
        matchedText = query;
        if (query.Length == 0) return [];
        var matches = _parts.Where(part => part.Code.StartsWith(query, StringComparison.Ordinal)
            || part.Name.Contains(query, StringComparison.Ordinal)).Select(part => part.Part).ToArray();
        if (matches.Length > 0) return matches;

        var prefix = MatchPrefix(text);
        if (prefix is null) return [];
        matchedText = prefix;
        return _parts.Where(part => part.Code.StartsWith(prefix, StringComparison.Ordinal))
            .Select(part => part.Part).ToArray();
    }

    public static (string Before, string Match, string After) SplitMatch(string text, string match, bool prefixOnly = false)
    {
        if (match.Length == 0) return (text, "", "");
        var start = Normalize(text).IndexOf(match, StringComparison.Ordinal);
        if (start < 0 || (prefixOnly && start != 0)) return (text, "", "");

        // Use normalized indices for matching while keeping the catalog's original hyphens and spaces.
        var startIndex = 0;
        var count = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (!char.IsLetterOrDigit(text[i])) continue;
            if (count == start) startIndex = i;
            if (++count == start + match.Length)
                return (text[..startIndex], text[startIndex..(i + 1)], text[(i + 1)..]);
        }
        return (text, "", "");
    }

    private static string WithoutHeading(string text)
    {
        foreach (var heading in LabelHeadings)
            if (text.Length > heading.Length && text.StartsWith(heading, StringComparison.OrdinalIgnoreCase)
                && !char.IsLetterOrDigit(text[heading.Length]))
                return text[heading.Length..];
        return text;
    }

    private string? MatchPrefix(string text)
    {
        // A label can print a heading before the part number, and OCR can split the code at a space.
        var words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Select(Normalize).ToArray();
        string? best = null;
        for (var i = 0; i < words.Length; i++)
        {
            if (words[i].Length == 0) continue;
            var code = words[i];
            for (var j = i; HasPrefix(code);)
            {
                if (best is null || code.Length > best.Length) best = code;
                if (++j == words.Length) break;
                code += words[j];
            }
        }
        return best;
    }

    private bool HasPrefix(string prefix)
    {
        var index = Array.BinarySearch(_sortedPartCodes, prefix, StringComparer.Ordinal);
        if (index < 0) index = ~index;
        return index < _sortedPartCodes.Length && _sortedPartCodes[index].StartsWith(prefix, StringComparison.Ordinal);
    }
}
