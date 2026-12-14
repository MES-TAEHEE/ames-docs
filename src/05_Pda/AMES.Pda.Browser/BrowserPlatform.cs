using AMES.Pda.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AMES.Pda;

public static class BrowserPda
{
    private const string ClientName = "browser-pda";

    public static IServiceCollection AddBrowserPda(this IServiceCollection services, IConfiguration configuration)
    {
        var baseUrl = configuration["Services:ApiBaseUrl"] ?? "http://localhost:5210";
        services.AddHttpClient(ClientName, client => client.BaseAddress = new Uri(baseUrl))
            .AddHttpMessageHandler(() => new ApiBaseHandler(new ApiEndpoint(new PdaSettings(baseUrl, "", []))));
        services.AddScoped(_ => new PdaSettings(baseUrl, $"PDA-WEB-{Guid.NewGuid():N}"[..20], []));
        services.AddScoped<AuthState>();
        services.AddScoped<SessionValidator>(sp => new SessionValidator(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient(ClientName), sp.GetRequiredService<AuthState>()));
        services.AddKeyedScoped<HttpClient>(ClientName, (sp, _) =>
        {
            // Factory handlers own an independent DI scope. Keep the PDA token in the circuit.
            var handler = new SessionExpiryHandler(sp.GetRequiredService<AuthState>(), sp.GetRequiredService<SessionValidator>())
            {
                InnerHandler = sp.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler(ClientName)
            };
            return new HttpClient(handler) { BaseAddress = new Uri(baseUrl) };
        });
        services.AddScoped(CreateApi<AuthApi>);
        services.AddScoped(CreateApi<WarehouseApi>);
        services.AddScoped(CreateApi<FinishedGoodsApi>);
        services.AddScoped(CreateApi<SparePartsApi>);
        services.AddScoped(CreateApi<MaintenanceApi>);
        services.AddScoped<PdaUomFormat>();
        services.AddScoped<ApiEndpoint>();
        return services;
    }

    private static TApi CreateApi<TApi>(IServiceProvider services) where TApi : PdaApi =>
        ActivatorUtilities.CreateInstance<TApi>(services, services.GetRequiredKeyedService<HttpClient>(ClientName));
}

internal static class MauiProgram
{
    public static bool IsDeveloperMode => false;
}

internal static class PdaCameraScan
{
    public static bool IsAvailable => false;
    public static Task ScanAsync() => Task.CompletedTask;
}

internal static class PdaBarcodeHub
{
    public static event Action<string>? Scanned { add { } remove { } }
}

internal static class Preferences
{
    public static PreferencesStore Default { get; } = new();

    internal sealed class PreferencesStore
    {
        public T Get<T>(string key, T fallback) => fallback;
        public void Set<T>(string key, T value) { }
    }
}
