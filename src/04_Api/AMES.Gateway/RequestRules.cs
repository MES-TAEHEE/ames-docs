using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AMES.Gateway;

/// <summary>요청을 고객사로 보내도 되는지 정하는 순수 규칙.</summary>
public static class RequestRules
{
    public const string KeyHeader = "X-Gateway-Key";
    public const int MinKeyLength = 16;

    private static readonly string[] TopLevel = ["SQL", "Parameters", "IsPureSQL", "IsEncryptedSQL"];

    /// <summary>키와 IP 가 맞는 클라이언트 이름. 없으면 null.</summary>
    public static string? FindClient(IReadOnlyDictionary<string, GatewayClient> clients, string? key, IPAddress? ip)
    {
        if (string.IsNullOrEmpty(key)) return null;
        var given = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        foreach (var (name, client) in clients)
        {
            if (client.Key is not { Length: >= MinKeyLength } expected) continue;
            if (!CryptographicOperations.FixedTimeEquals(given, SHA256.HashData(Encoding.UTF8.GetBytes(expected)))) continue;
            if (client.AllowedIps.Length > 0 && !IpAllowed(client.AllowedIps, ip)) continue;
            return name;
        }
        return null;
    }

    private static bool IpAllowed(string[] allowed, IPAddress? ip)
    {
        if (ip is null) return false;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        return allowed.Any(a => IPAddress.TryParse(a, out var x) && x.Equals(ip));
    }

    /// <summary>
    /// EOS 조회 본문 검사. 원격은 <c>SQL</c> 을 그대로 실행하고 <c>IsPureSQL=true</c> 면 임의 SQL 도 받을 수 있어,
    /// 최상위 속성은 정해진 4개(대소문자까지)만, 중복 없이, 허용 목록의 조회 이름만 통과시킨다.
    /// </summary>
    /// <returns>통과하면 error = null.</returns>
    public static (string? Sql, string? Error) CheckBody(ReadOnlyMemory<byte> body, IEnumerable<string> allowedSql)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(body, new JsonDocumentOptions { AllowDuplicateProperties = false }); }
        catch (JsonException) { return (null, "본문이 올바른 JSON 이 아닙니다(속성 중복 포함)."); }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return (null, "본문은 JSON 객체여야 합니다.");

            foreach (var p in root.EnumerateObject())
                if (!TopLevel.Contains(p.Name, StringComparer.Ordinal))
                    return (null, $"허용하지 않는 속성: {p.Name}");

            if (!IsFalse(root, "IsPureSQL") || !IsFalse(root, "IsEncryptedSQL"))
                return (null, "IsPureSQL·IsEncryptedSQL 은 false 여야 합니다.");

            if (!root.TryGetProperty("SQL", out var s) || s.ValueKind != JsonValueKind.String)
                return (null, "SQL 값이 없습니다.");

            var sql = s.GetString()!;
            return allowedSql.Contains(sql, StringComparer.Ordinal)
                ? (sql, null)
                : (null, "허용 목록에 없는 조회 이름입니다.");
        }
    }

    private static bool IsFalse(JsonElement root, string name)
        => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.False;
}
