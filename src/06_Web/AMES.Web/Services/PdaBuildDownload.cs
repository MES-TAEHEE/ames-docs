using AMES.Data.Repositories;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Data.SqlClient;
using Microsoft.Net.Http.Headers;

namespace AMES.Web.Services;

public static class PdaBuildDownload
{
    public const string ManagementPath = "sys/pda-management";
    public const string ManagementCode = "SYS-PDA";
    private const string ApkContentType = "application/vnd.android.package-archive";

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
        if (versionCode <= 0) return Results.NotFound();

        var response = context.Response;
        var filename = $"EOS-PDA-{versionCode}.apk";
        try
        {
            // Keep the seekable result for HTTP range requests that resume an interrupted download.
            if (context.Request.Headers.ContainsKey(HeaderNames.Range))
            {
                var apk = await builds.GetApkAsync(versionCode, ct);
                if (apk is null) return Results.NotFound();
                response.Headers.CacheControl = "private, no-store";
                return Results.File(apk, ApkContentType, filename, enableRangeProcessing: true);
            }

            var found = await builds.CopyApkAsync(versionCode, response.Body, size =>
            {
                response.ContentType = ApkContentType;
                response.ContentLength = size;
                response.Headers.ContentDisposition = new ContentDispositionHeaderValue("attachment") { FileName = filename }.ToString();
                response.Headers.CacheControl = "private, no-store";
                response.Headers.AcceptRanges = "bytes";
                context.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
            }, ct);
            return found ? Results.Empty : Results.NotFound();
        }
        catch (Exception ex) when (!response.HasStarted
            && (ex is SqlException or IOException { InnerException: SqlException }))
        {
            response.Clear();
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
    }
}
