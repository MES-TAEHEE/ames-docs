using AMES.Data.Repositories;
using Microsoft.Data.SqlClient;

namespace AMES.Api.Endpoints;

public static class PdaBuildEndpoints
{
    public static void MapPdaBuilds(this WebApplication app)
    {
        app.MapGet("/api/pda/builds/latest", async (HttpContext context, PdaBuildRepository builds, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            try
            {
                var latest = await builds.LatestAsync(ct);
                return latest is null ? Results.NoContent() : Results.Ok(latest);
            }
            catch (SqlException)
            {
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            }
        }).WithTags("PDA");
    }
}
