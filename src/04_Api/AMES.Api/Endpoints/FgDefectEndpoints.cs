using System.Text.Json;
using AMES.Api.Auth;
using AMES.Contracts.Dto;
using AMES.Contracts.Enums;
using AMES.Data.Connection;
using AMES.Data.Repositories;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Data.SqlClient;

namespace AMES.Api.Endpoints;

public static class FgDefectEndpoints
{
    public static void MapFgDefects(this RouteGroupBuilder group, AmesConnectionFactory factory,
        ILogger logger)
    {
        var repo = new FinishedGoodsRepository(factory);
        var rework = new ReworkRepository(factory);
        var master = new MasterDataRepository(factory);

        IResult Run(HttpContext ctx, Func<IResult> action)
        {
            if (ctx.GetSession() is not { } session) return Results.Unauthorized();
            try
            {
                if (!repo.CanRegisterPdaDefect(session.EmployeeNo))
                    return Results.Json(new { message = "You do not have the Inventory Defect permission." }, statusCode: 403);
                return action();
            }
            catch (ArgumentException ex) { return Results.BadRequest(new { message = ex.Message }); }
            catch (InvalidOperationException ex) { return Results.Conflict(new { message = ex.Message }); }
            catch (SqlException ex) when (ex.Number is 52741 or 52742 or 52614 or >= 51406 and <= 51430 or >= 52511 and <= 52518)
            {
                return Results.Conflict(new { message = ex.Message });
            }
            catch (SqlException ex)
            {
                logger.LogError(ex, "FG defect query failed");
                return Results.Json(new { message = "Defect registration service is unavailable. Retry after checking the connection." }, statusCode: 503);
            }
        }

        group.MapGet("/defects/qc-access", (HttpContext ctx) => Run(ctx, () => Results.NoContent()));
        group.MapGet("/defects/quality", (HttpContext ctx, PdaQcView view, PdaQcFilter filter,
            string? search, int? before, bool? exact) => Run(ctx, () =>
        {
            if (exact == true)
            {
                if (search is null) throw new ArgumentException("Scan a LOT barcode.");
                if (!FgOutboundBarcode.TryNormalize(search, out var lot, out var error))
                    throw new ArgumentException(error);
                search = lot;
            }
            return Results.Ok(rework.ListPdaQcLots(view, filter, search, before, exact == true));
        }));
        IResult ResolveLocation(HttpContext ctx, int id, PdaQcLocationRequest request, bool checkOnly) => Run(ctx, () =>
        {
            if (request.LocationNo is { } barcode)
            {
                var parsed = FgEndpoints.ParseFgBarcode(barcode);
                if (parsed.Kind is not ("LOCATION" or "UNKNOWN"))
                    return Results.BadRequest(new { message = "Scan a location barcode." });
                request = request with { LocationNo = parsed.Value };
            }
            rework.SetPdaQcLocation(id, request, ctx.GetSession()!.EmployeeNo, checkOnly);
            return Results.NoContent();
        });
        group.MapPost("/defects/{id:int}/location/scan", (HttpContext ctx, int id, PdaQcLocationRequest request) =>
            ResolveLocation(ctx, id, request, checkOnly: true));
        group.MapPost("/defects/{id:int}/location", (HttpContext ctx, int id, PdaQcLocationRequest request) =>
            ResolveLocation(ctx, id, request, checkOnly: false));
        group.MapGet("/defects/rework-options", (HttpContext ctx) => Run(ctx, () =>
            Results.Ok(new PdaQcReworkOptions(ctx.GetSession()!.IsAdmin,
                master.ListDefectCauses().Where(c => c.ActiveFlag).Select(c => new DefectCauseDto
                {
                    CauseCode = c.CauseCode,
                    CauseName = c.CauseName ?? c.CauseCode,
                    CauseNameEn = c.CauseNameEn,
                    ProcessCode = c.ProcessCode
                }).ToList()))));
        group.MapPost("/defects/{id:int}/decision", (HttpContext ctx, int id, PdaQcDecision body) => Run(ctx, () =>
        {
            var session = ctx.GetSession()!;
            var action = body.Action ?? (body.Scrap is bool scrap
                ? scrap ? PdaQcAction.Scrap : PdaQcAction.CompleteRework
                : (PdaQcAction?)null);
            if (action is null || !Enum.IsDefined(action.Value))
                return Results.BadRequest(new { message = "Select a quality decision." });
            if (action == PdaQcAction.Scrap && !session.IsAdmin)
                return Results.Json(new { message = "Scrap requires administrator approval." }, statusCode: 403);

            var lotNo = body.LotNo?.Trim();
            var cause = body.CauseCode?.Trim();
            var note = body.Note?.Trim();
            if (id <= 0 || string.IsNullOrWhiteSpace(lotNo) || lotNo.Length > 50 ||
                cause?.Length > 16 || note?.Length > 500)
                throw new ArgumentException("Select a valid LOT and decision.");

            var pending = rework.ListPdaQcLots(PdaQcView.Status, PdaQcFilter.Registered, lotNo, null, exact: true);
            var lot = pending.Lots.SingleOrDefault(row => row.DefectId == id)
                ?? throw new InvalidOperationException("This LOT is no longer awaiting a quality decision. Scan it again.");
            if (action == PdaQcAction.CompleteRework && !lot.ReworkRequested)
                throw new InvalidOperationException("Send this LOT to rework before completing it.");
            if (action is PdaQcAction.Scrap or PdaQcAction.CompleteRework
                && (cause is null || !master.ListDefectCauses().Any(c => c.ActiveFlag && c.CauseCode == cause)))
                throw new ArgumentException("Select an active defect cause.");

            ReworkOutcome result;
            if (action == PdaQcAction.SendToRework)
                result = rework.SendPdaQcToRework(id, session.EmployeeNo);
            else if (action == PdaQcAction.Pass)
                result = rework.PassPdaQc(id, session.OperatorId, session.SessionId, session.EmployeeNo);
            else if (action == PdaQcAction.Scrap)
                result = rework.Scrap(id, cause!, note, session.OperatorId, session.EmployeeNo);
            else
            {
                var lines = master.ReworkLineIds();
                var line = lines.Contains("LINE-RWK-01") ? "LINE-RWK-01" : lines.Count == 1 ? lines.Single() : null;
                if (line is null)
                    throw new InvalidOperationException("Configure a default rework line before completing rework.");
                result = rework.Rework(id, cause!, note, line, session.OperatorId, session.SessionId,
                    session.EmployeeNo, out _, restoreSemiFinished: true);
            }

            if (result != ReworkOutcome.Done)
                throw new InvalidOperationException("This LOT has already been processed. Refresh the list.");
            return Results.NoContent();
        }));

        group.MapGet("/defects/access", (HttpContext ctx) => Run(ctx, () =>
        {
            // Check photo storage before the operator spends time capturing evidence.
            repo.PdaDefectPhotos(0);
            return Results.Ok(new PdaFgDefectAccess(true, PdaFgDefectPhoto.MaxCount));
        }));
        group.MapGet("/defects/scan", (HttpContext ctx, string barcode) => Run(ctx, () =>
        {
            if (!FgOutboundBarcode.TryNormalize(barcode, out var lot, out var error))
                return Results.BadRequest(new { message = error });
            return Results.Ok(repo.ScanPdaDefect(lot));
        }));
        group.MapGet("/defects/{id:int}/photo", (HttpContext ctx, int id) => Run(ctx, () =>
        {
            var photo = repo.PdaDefectPhoto(id);
            if (photo is null) return Results.NotFound();
            ctx.Response.Headers.CacheControl = "no-store";
            ctx.Response.Headers.XContentTypeOptions = "nosniff";
            return Results.File(photo.Value.Bytes, photo.Value.ContentType);
        }));
        group.MapGet("/defects/{id:int}/photos", (HttpContext ctx, int id) => Run(ctx, () =>
        {
            ctx.Response.Headers.CacheControl = "no-store";
            ctx.Response.Headers.XContentTypeOptions = "nosniff";
            return Results.Ok(repo.PdaDefectPhotos(id));
        }));

        group.MapPost("/defects", async (HttpContext ctx) =>
        {
            if (ctx.GetSession() is not { } session) return Results.Unauthorized();
            try
            {
                if (!repo.CanRegisterPdaDefect(session.EmployeeNo))
                    return Results.Json(new { message = "You do not have the Inventory Defect permission." }, statusCode: 403);
                // Allow base64 JSON expansion plus space for LOT metadata.
                const long maxBody = PdaFgDefectPhoto.MaxCount * (PdaFgDefectPhoto.MaxBytes / 3 * 4L) + 64 * 1024;
                if (ctx.Request.ContentLength > maxBody) return Results.StatusCode(413);
                var limit = ctx.Features.Get<IHttpMaxRequestBodySizeFeature>();
                if (limit is { IsReadOnly: false }) limit.MaxRequestBodySize = maxBody;
                var body = await ctx.Request.ReadFromJsonAsync<PdaFgDefectRequest>(ctx.RequestAborted)
                    ?? throw new ArgumentException("Scan the LOT and enter its defect information.");
                if (body.RequestId == Guid.Empty || string.IsNullOrWhiteSpace(body.LotNo) || body.LotNo.Length > 40)
                    throw new ArgumentException("Scan a product LOT again.");
                FinishedGoodsRepository.ValidateDefectReason(body.Reason);
                FgDefectPhotos.ValidateBatch(body);
                return Results.Ok(repo.RegisterPdaDefect(body, session.EmployeeNo, session.SessionId));
            }
            catch (UnauthorizedAccessException ex) { return Results.Json(new { message = ex.Message }, statusCode: 403); }
            catch (ArgumentException ex) { return Results.BadRequest(new { message = ex.Message }); }
            catch (InvalidOperationException ex) { return Results.Conflict(new { message = ex.Message }); }
            catch (JsonException) { return Results.BadRequest(new { message = "Invalid defect registration. Scan the LOT and select the photo again." }); }
            catch (BadHttpRequestException ex) { return Results.StatusCode(ex.StatusCode); }
            catch (Exception ex)
            {
                logger.LogError(ex, "FG defect registration failed for {Employee}", session.EmployeeNo);
                return Results.Json(new { message = "Defect registration could not be confirmed. Scan the LOT to check its status before retrying." }, statusCode: 503);
            }
        });
    }
}

internal static class FgDefectPhotos
{
    public const int MaxBytes = PdaFgDefectPhoto.MaxBytes;

    internal static void ValidateBatch(PdaFgDefectRequest request)
    {
        if (request.AdditionalPhotos is { Count: >= PdaFgDefectPhoto.MaxCount })
            throw new ArgumentException($"Attach up to {PdaFgDefectPhoto.MaxCount} defect photos.");
        Validate(request.Photo, request.PhotoType);
        foreach (var photo in request.AdditionalPhotos ?? [])
            Validate(photo?.Bytes, photo?.ContentType);
    }
    internal static string Validate(byte[]? photo, string? type)
    {
        if (photo is null || photo.Length is < 20 or > MaxBytes)
            throw new ArgumentException("Add a JPEG or PNG defect photo up to 3 MB.");
        if (type == "image/jpeg" && photo[0] == 0xff && photo[1] == 0xd8 && photo[2] == 0xff
            && photo[^2] == 0xff && photo[^1] == 0xd9) return "jpg";
        if (type == "image/png" && photo.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })) return "png";
        throw new ArgumentException("Select a JPEG or PNG image. This file is not a supported photo.");
    }
}
