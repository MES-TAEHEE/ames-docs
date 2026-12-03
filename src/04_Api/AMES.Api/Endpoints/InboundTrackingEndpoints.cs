using AMES.Api.Auth;
using AMES.Data.Connection;
using AMES.Data.Repositories;
using Microsoft.Data.SqlClient;

namespace AMES.Api.Endpoints;

public static class InboundTrackingEndpoints
{
    public sealed record ArrivalRequest(string? Number);
    public sealed record ConfirmReceiptRequest(string? Number, long ReceiptVersion);

    public static void MapInboundTracking(this RouteGroupBuilder group, AmesConnectionFactory factory)
    {
        var repository = new ScmRepository(factory);
        var tracking = group.MapGroup("/inbound/tracking");

        tracking.MapGet("", (HttpContext context, bool? includeConfirmed) =>
        {
            if (context.GetSession() is null) return Results.Unauthorized();
            try { return Results.Ok(repository.ListInboundTracking(includeConfirmed: includeConfirmed == true)); }
            catch (SqlException ex) { return Unavailable(context, ex); }
        });

        tracking.MapGet("/attention", (HttpContext context) =>
        {
            if (context.GetSession() is null) return Results.Unauthorized();
            try { return Results.Ok(repository.HasPendingInboundReceipts()); }
            catch (SqlException ex) { return Unavailable(context, ex); }
        });

        tracking.MapGet("/arrival", (HttpContext context, string number) =>
        {
            if (context.GetSession() is null) return Results.Unauthorized();
            try { return Results.Ok(repository.CheckInboundArrival(number)); }
            catch (ArgumentException ex) { return Results.Problem(ex.Message, statusCode: 400); }
            catch (SqlException ex) when (ex.Number is 51461 or 51462)
            { return Results.Problem(ex.Message, statusCode: 409); }
            catch (SqlException ex) { return Unavailable(context, ex); }
        });

        tracking.MapPost("/arrival", (HttpContext context, ArrivalRequest request) =>
        {
            if (context.GetSession() is not { } session) return Results.Unauthorized();
            try { return Results.Ok(repository.SaveInboundTracking(request.Number ?? "", session.EmployeeNo)); }
            catch (ArgumentException ex) { return Results.Problem(ex.Message, statusCode: 400); }
            catch (SqlException ex) when (ex.Number is 51461 or 51462)
            { return Results.Problem(ex.Message, statusCode: 409); }
            catch (SqlException ex) { return Unavailable(context, ex); }
        });

        tracking.MapPost("/confirm", (HttpContext context, ConfirmReceiptRequest request) =>
        {
            if (context.GetSession() is not { } session) return Results.Unauthorized();
            try
            {
                repository.SaveInboundTracking(request.Number ?? "", session.EmployeeNo, request.ReceiptVersion);
                return Results.NoContent();
            }
            catch (ArgumentException ex) { return Results.Problem(ex.Message, statusCode: 400); }
            catch (SqlException ex) when (ex.Number is >= 51461 and <= 51465)
            { return Results.Problem(ex.Message, statusCode: 409); }
            catch (SqlException ex) { return Unavailable(context, ex); }
        });
    }

    private static IResult Unavailable(HttpContext context, SqlException error)
    {
        context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("InboundTracking")
            .LogError(error, "Inbound tracking operation failed");
        return Results.Problem("Inbound tracking is unavailable. Please retry.", statusCode: 503);
    }
}
