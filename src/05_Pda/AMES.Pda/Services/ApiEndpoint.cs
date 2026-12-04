namespace AMES.Pda.Services;

public sealed record PdaApiServer(string Name, string Url, string? ScanCode = null, string? WebBaseUrl = null);

/// <summary>
/// The API server the PDA talks to. Selected by a login barcode and remembered on the device;
/// every API request is sent to it by <see cref="ApiBaseHandler"/>.
/// </summary>
public sealed class ApiEndpoint
{
    private const string PreferenceKey = "pda.apiBaseUrl";

    public IReadOnlyList<PdaApiServer> Servers { get; }
    public string Current { get; private set; }
    public event Action? Changed;

    public Uri? PdaManagementUri
    {
        get
        {
            var web = Servers.FirstOrDefault(s => SameUrl(s.Url, Current))?.WebBaseUrl;
            return Uri.TryCreate(web, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http"
                ? Combine(web!, "sys/pda-management")
                : null;
        }
    }

    public ApiEndpoint(PdaSettings settings)
    {
        Servers = settings.ApiServers;
        var saved = Preferences.Default.Get(PreferenceKey, "");
        Current = Servers.Any(s => SameUrl(s.Url, saved)) ? saved : settings.ApiBaseUrl;
    }

    public void Select(string url)
    {
        if (SameUrl(url, Current)) return;
        Current = url;
        Preferences.Default.Set(PreferenceKey, url);
        Changed?.Invoke();
    }

    /// <summary>
    /// Request paths start with "/api/…"; a server URL may carry its own path prefix
    /// (e.g. a reverse proxy at https://host/api), so the path is appended rather than resolved.
    /// </summary>
    public static Uri Combine(string baseUrl, string pathAndQuery) =>
        new(baseUrl.TrimEnd('/') + "/" + pathAndQuery.TrimStart('/'));

    private static bool SameUrl(string a, string b) =>
        string.Equals(a.TrimEnd('/'), b.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
}

public sealed class ApiBaseHandler(ApiEndpoint endpoint) : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.RequestUri is { } uri)
            request.RequestUri = ApiEndpoint.Combine(endpoint.Current, uri.IsAbsoluteUri ? uri.PathAndQuery : uri.OriginalString);
        return base.SendAsync(request, cancellationToken);
    }
}
