using AMES.Data.Repositories;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Data.SqlClient;

namespace AMES.Web.Services;

public static class PdaBuildDownload
{
    public const string ManagementPath = "sys/pda-management";
    public const string ManagementCode = "SYS-PDA";

    public static void MapPdaBuildDownload(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/" + ManagementPath + "/apk/{versionCode:int}", (
            HttpContext context, PermissionService permissions, PdaBuildRepository builds, int versionCode, CancellationToken ct)
            => DownloadAsync(context, permissions, builds, versionCode, ct)).RequireAuthorization();
    }

    private static async Task<IResult> DownloadAsync(HttpContext context, PermissionService permissions,
        PdaBuildRepository builds, int versionCode, CancellationToken ct)
    {
        await permissions.EnsureAsync(Task.FromResult(new AuthenticationState(context.User)));
        if (!permissions.IsVisible(ManagementPath)) return Results.Forbid();

        try
        {
            if (versionCode <= 0) return Results.NotFound();
            var apk = await builds.GetApkAsync(versionCode, ct);
            if (apk is null) return Results.NotFound();

            context.Response.Headers.CacheControl = "private, no-store";
            return Results.File(apk, "application/vnd.android.package-archive",
                $"EOS-PDA-{versionCode}.apk", enableRangeProcessing: true);
        }
        catch (SqlException)
        {
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
    }
}
