using System.Net.Http.Headers;
using System.Net.Http.Json;
using AMES.Contracts.Dto;

namespace AMES.Pda.Services;

public sealed class AuthApi(HttpClient http, AuthState auth, PdaSettings settings) : PdaApi(http, auth)
{
    public async Task<PdaBuildVersionDto?> LatestPdaBuildAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var response = await _http.GetAsync("/api/pda/builds/latest", timeout.Token);
        if (!response.IsSuccessStatusCode || response.StatusCode == System.Net.HttpStatusCode.NoContent)
            return null;
        return await response.Content.ReadFromJsonAsync<PdaBuildVersionDto>(cancellationToken: timeout.Token);
    }

    public async Task<List<LoginEmployeeDto>> EmployeesAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var response = await _http.GetAsync("/api/auth/employees", timeout.Token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<List<LoginEmployeeDto>>(cancellationToken: timeout.Token) ?? [];
    }

    /// <summary>
    /// Login + session fetch in one call. The API hands back an opaque
    /// bearer token; we stamp it locally and immediately call /me so the
    /// caller gets a fully-populated PopSessionDto in one await. Avoids
    /// the timing bug where AuthState.Token wasn't set yet when MeAsync
    /// rebuilt the Authorization header.
    /// Returns null on any auth failure or unreachable API.
    /// </summary>
    public Task<(string Token, PopSessionDto Session, string? Reason)?> LoginAsync(string employeeNo, string pin)
        => LoginCoreAsync("/api/auth/login",
            new LoginReq(employeeNo, pin, settings.TerminalId),
            "Check Employee No and PIN.");

    public Task<(string Token, PopSessionDto Session, string? Reason)?> LoginByBarcodeAsync(string barcode)
        => LoginCoreAsync("/api/auth/barcode-login",
            new BarcodeLoginReq(barcode, settings.TerminalId),
            "Scan or enter a valid employee barcode.");

    private async Task<(string Token, PopSessionDto Session, string? Reason)?> LoginCoreAsync<T>(
        string path, T request, string defaultReason)
    {
        HttpResponseMessage resp;
        try
        {
            resp = await _http.PostAsJsonAsync(path, request);
        }
        catch (Exception)
        {
            return (Token: "", Session: null!, Reason: "Authentication service is unavailable.");
        }

        if (!resp.IsSuccessStatusCode)
            return (Token: "", Session: null!, Reason: await LoginHttpErrorAsync(resp, defaultReason));

        LoginRes? login;
        try
        {
            login = await resp.Content.ReadFromJsonAsync<LoginRes>();
        }
        catch
        {
            return (Token: "", Session: null!, Reason: "Authentication service returned an invalid response.");
        }

        if (login is null || string.IsNullOrEmpty(login.Token))
            return (Token: "", Session: null!, Reason: NormalizeLoginReason(login?.Reason, defaultReason));

        using var requestMe = new HttpRequestMessage(HttpMethod.Get, "/api/auth/me");
        requestMe.Headers.Authorization = new AuthenticationHeaderValue("Bearer", login.Token);
        using var meResp = await _http.SendAsync(requestMe);
        if (!meResp.IsSuccessStatusCode)
            return (Token: "", Session: null!, Reason: "Session could not be loaded after sign-in.");

        var session = await meResp.Content.ReadFromJsonAsync<PopSessionDto>();
        return session is null
            ? (Token: "", Session: null!, Reason: "Session response was empty.")
            : (login.Token, session, null);
    }

    private static async Task<string> LoginHttpErrorAsync(HttpResponseMessage resp, string defaultReason)
    {
        if (resp.StatusCode == System.Net.HttpStatusCode.Forbidden)
            return "Sign-in is blocked by server policy (403). Test accounts are disabled on production APIs. Contact an administrator.";
        if ((int)resp.StatusCode >= 500)
            return "Authentication service failed. Check API database connection.";

        var body = "";
        try { body = await resp.Content.ReadAsStringAsync(); }
        catch { /* ignore body read failures */ }

        return string.IsNullOrWhiteSpace(body)
            ? $"Authentication request failed ({(int)resp.StatusCode})."
            : NormalizeLoginReason(body, defaultReason);
    }

    private static string NormalizeLoginReason(string? reason, string defaultReason)
    {
        if (string.IsNullOrWhiteSpace(reason))
            return defaultReason;

        var text = reason.Trim();
        if (text.Contains("SqlException", StringComparison.OrdinalIgnoreCase)
            || text.Contains("network-related", StringComparison.OrdinalIgnoreCase)
            || text.Contains("SQL Server", StringComparison.OrdinalIgnoreCase))
            return "Authentication database is unavailable.";

        if (text.Equals("bad pin", StringComparison.OrdinalIgnoreCase)
            || text.Equals("unknown employee", StringComparison.OrdinalIgnoreCase))
            return defaultReason;

        if (text.Length > 160)
            text = text[..160] + "...";

        return text;
    }

    public async Task LogoutAsync()
    {
        Authorize();
        await _http.PostAsync("/api/auth/logout", null);
    }

    public async Task<PopSessionDto?> VerifySessionAsync(string token)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/auth/me");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await _http.SendAsync(request, timeout.Token);
        return response.IsSuccessStatusCode
            ? await response.Content.ReadFromJsonAsync<PopSessionDto>(cancellationToken: timeout.Token)
            : null;
    }

    public async Task<PopSessionDto?> MeAsync()
    {
        Authorize();
        var resp = await _http.GetAsync("/api/auth/me");
        return resp.IsSuccessStatusCode ? await resp.Content.ReadFromJsonAsync<PopSessionDto>() : null;
    }

}
