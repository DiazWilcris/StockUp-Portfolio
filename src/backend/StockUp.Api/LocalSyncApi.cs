using System.Net;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using StockUp.Application;
using StockUp.Contracts;
using StockUp.Infrastructure;

namespace StockUp.Api;

public static class LocalSyncApi
{
    public static WebApplication Build(IInventorySync ledger, string? sessionToken = null, LabReviewCredentials? credentials = null)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, 0);
            options.Limits.MaxRequestBodySize = 8192;
        });

        var app = builder.Build();
        app.MapPost(LabProtocol.MovementsPath, IResult (HttpContext context, SyncOperation operation) =>
        {
            if (sessionToken is not null && context.Request.Headers[LabProtocol.SessionHeader] != sessionToken)
                return Results.StatusCode(StatusCodes.Status403Forbidden);

            try
            {
                var actor = credentials is null ? null : ledger.AuthenticateSession(ReadBearer(context));
                if (credentials is not null && actor is null)
                    return SessionEnded();
                if (operation.RecordedAt == default || operation.Note is null || operation.Note.Length > 180)
                    return Results.BadRequest("La fecha o la observación no son válidas.");

                return Results.Ok(new SyncAcknowledgement(operation.Id, ledger.Receive(operation, actor)));
            }
            catch (ArgumentException error)
            {
                return Results.BadRequest(error.Message);
            }
            catch (ReviewPermissionException error)
            {
                return Results.Json(error.Message, statusCode: StatusCodes.Status403Forbidden);
            }
            catch (LabSessionClosedException error) { return SessionEnded(error.Message); }
        });
        if (sessionToken is not null && credentials is not null)
        {
            app.MapGet(LabProtocol.CatalogPath, IResult (HttpContext context) =>
            {
                if (context.Request.Headers[LabProtocol.SessionHeader] != sessionToken)
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                if (ledger.AuthenticateSession(ReadBearer(context)) is null)
                    return SessionEnded();
                return Results.Ok(ledger.ReadPublishedCatalog());
            });
            app.MapPost(LabProtocol.CatalogPath, IResult (HttpContext context, CatalogRegistration registration) =>
            {
                if (context.Request.Headers[LabProtocol.SessionHeader] != sessionToken)
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                if (ledger.AuthenticateSession(ReadBearer(context)) is not { } actor)
                    return SessionEnded();
                try { return Results.Ok(ledger.RegisterProduct(registration, actor)); }
                catch (ArgumentException error) { return Results.BadRequest(error.Message); }
                catch (ReviewPermissionException error) { return Results.Json(error.Message, statusCode: StatusCodes.Status403Forbidden); }
                catch (LabSessionClosedException error) { return SessionEnded(error.Message); }
            });
            app.MapPost(LabProtocol.CatalogEditsPath, IResult (HttpContext context, CatalogEdit edit) =>
            {
                if (context.Request.Headers[LabProtocol.SessionHeader] != sessionToken)
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                if (ledger.AuthenticateSession(ReadBearer(context)) is not { } actor)
                    return SessionEnded();
                try { return Results.Ok(ledger.EditPublishedProduct(edit, actor)); }
                catch (ArgumentException error) { return Results.BadRequest(error.Message); }
                catch (ReviewPermissionException error) { return Results.Json(error.Message, statusCode: StatusCodes.Status403Forbidden); }
                catch (LabSessionClosedException error) { return SessionEnded(error.Message); }
            });
            app.MapGet(LabProtocol.CatalogReviewsPath, IResult (HttpContext context) =>
            {
                if (context.Request.Headers[LabProtocol.SessionHeader] != sessionToken)
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                if (ledger.AuthenticateSession(ReadBearer(context)) is null)
                    return SessionEnded();
                return Results.Ok(ledger.ReadCatalogReviews());
            });
            app.MapPost(LabProtocol.CatalogReviewsPath + "/{id:long}", IResult (HttpContext context, long id, CatalogReviewCommand command) =>
            {
                if (context.Request.Headers[LabProtocol.SessionHeader] != sessionToken)
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                if (ledger.AuthenticateSession(ReadBearer(context)) is not { } actor)
                    return SessionEnded();
                try { return Results.Ok(ledger.ResolveCatalogReview(id, command, actor)); }
                catch (ArgumentException error) { return Results.BadRequest(error.Message); }
                catch (KeyNotFoundException error) { return Results.NotFound(error.Message); }
                catch (ReviewPermissionException error) { return Results.Json(error.Message, statusCode: StatusCodes.Status403Forbidden); }
                catch (ReviewRejectedException error) { return Results.Conflict(error.Message); }
                catch (LabSessionClosedException error) { return SessionEnded(error.Message); }
            });
            app.MapGet(LabProtocol.ConfirmedStockPath, IResult (HttpContext context) =>
            {
                if (context.Request.Headers[LabProtocol.SessionHeader] != sessionToken)
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                if (ledger.AuthenticateSession(ReadBearer(context)) is null)
                    return SessionEnded();
                return Results.Ok(ledger.ReadConfirmedStock([]).Snapshot);
            });
            app.MapPost(LabProtocol.ConfirmedStockPath, IResult (HttpContext context, StockReconciliationRequest request) =>
            {
                if (context.Request.Headers[LabProtocol.SessionHeader] != sessionToken)
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                if (ledger.AuthenticateSession(ReadBearer(context)) is null)
                    return SessionEnded();
                if (request.Pending is null ||
                    request.Pending.Any(item => item is null || item.Id == Guid.Empty ||
                        item.Fingerprint is not { Length: 64 } || !item.Fingerprint.All(char.IsAsciiHexDigit)) ||
                    request.Pending.Select(item => item.Id).Distinct().Count() != request.Pending.Length)
                    return Results.BadRequest("Las referencias de conciliación no son válidas.");
                return Results.Ok(ledger.ReadConfirmedStock(request.Pending));
            });
            app.MapPost(LabProtocol.OnlineExitsPath, IResult (HttpContext context, SyncOperation operation) =>
            {
                if (context.Request.Headers[LabProtocol.SessionHeader] != sessionToken)
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                if (ledger.AuthenticateSession(ReadBearer(context)) is not { } actor)
                    return SessionEnded();
                if (operation.RecordedAt == default || operation.Note is null || operation.Note.Length > 180)
                    return Results.BadRequest("La fecha o la observación no son válidas.");
                try { return Results.Ok(ledger.RegisterOnlineExit(operation, actor)); }
                catch (ArgumentException error) { return Results.BadRequest(error.Message); }
                catch (ReviewPermissionException error) { return Results.Json(error.Message, statusCode: StatusCodes.Status403Forbidden); }
                catch (LabSessionClosedException error) { return SessionEnded(error.Message); }
            });
            var auth = app.MapGroup(LabProtocol.AuthPath);
            auth.AddEndpointFilter(async (request, next) =>
            {
                if (request.HttpContext.Request.Headers[LabProtocol.SessionHeader] != sessionToken)
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                return await next(request);
            });
            auth.MapPost("/sign-in", IResult (LabSignInRequest request) =>
            {
                try { return Results.Ok(ledger.SignIn(request, credentials.Authenticate(request.Credential ?? ""))); }
                catch (LabSessionClosedException error) { return SessionEnded(error.Message); }
            });
            auth.MapGet("/session", IResult (HttpContext context) => ledger.AuthenticateSession(ReadBearer(context)) is { } actor
                ? Results.Ok(actor)
                : SessionEnded());
            auth.MapPost("/sign-out", (HttpContext context) =>
            {
                ledger.SignOut(ReadBearer(context));
                return Results.NoContent();
            });
            var reviews = app.MapGroup(LabProtocol.ReviewsPath);
            reviews.AddEndpointFilter(async (request, next) =>
            {
                var context = request.HttpContext;
                if (context.Request.Headers[LabProtocol.SessionHeader] != sessionToken)
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                if (ledger.AuthenticateSession(ReadBearer(context)) is not { } actor)
                    return SessionEnded();
                context.Items[typeof(ReviewIdentity)] = actor;
                try { return await next(request); }
                catch (ArgumentException error) { return Results.BadRequest(error.Message); }
                catch (ReviewRejectedException error) { return Results.Conflict(error.Message); }
                catch (ReviewPermissionException error) { return Results.Json(error.Message, statusCode: StatusCodes.Status403Forbidden); }
                catch (LabSessionClosedException error) { return SessionEnded(error.Message); }
                catch (KeyNotFoundException) { return Results.NotFound(); }
            });
            reviews.MapGet("", (HttpContext context) => new ReviewInbox(ledger.ReadEffectiveIdentity(GetActor(context)), ledger.ReadReconciliationCases()));
            reviews.MapGet("/adjustments", (HttpContext context) =>
                new AdjustmentRegisterInbox(ledger.ReadEffectiveIdentity(GetActor(context)), ledger.ReadAdjustmentRegister()));
            reviews.MapGet("/users", (HttpContext context) => ledger.ReadUsers(GetActor(context)));
            reviews.MapPost("/users", (HttpContext context, LabAccountCommand command) =>
                ledger.ChangeAccount(null, command, LabAccountAction.Create, GetActor(context)));
            reviews.MapPost("/users/{userId}/profile", (HttpContext context, string userId, LabAccountCommand command) =>
                ledger.ChangeAccount(userId, command, LabAccountAction.Edit, GetActor(context)));
            reviews.MapPost("/users/{userId}/deactivate", (HttpContext context, string userId, LabAccountCommand command) =>
                ledger.ChangeAccount(userId, command, LabAccountAction.Deactivate, GetActor(context)));
            reviews.MapPost("/users/{userId}/reactivate", (HttpContext context, string userId, LabAccountCommand command) =>
                ledger.ChangeAccount(userId, command, LabAccountAction.Reactivate, GetActor(context)));
            reviews.MapPost("/users/{userId}/permissions", (HttpContext context, string userId, ChangePermissionsCommand command) =>
                ledger.ChangePermissions(userId, command, GetActor(context)));
            reviews.MapGet("/audit", (HttpContext context) => new LabAuditInbox(ledger.ReadAdjustmentRegister(),
                ledger.ReadPermissionAudit(GetActor(context)), ledger.ReadAccountAudit(GetActor(context))));
            reviews.MapPost("/{operationId:guid}", (HttpContext context, Guid operationId, ReviewCommand command) =>
                ledger.RecordReview(operationId, command, GetActor(context)));
            reviews.MapPost("/{operationId:guid}/approvals", (HttpContext context, Guid operationId, AdjustmentDecision command) =>
                ledger.DecideAdjustment(operationId, command, ReviewAction.ApproveAdjustment, GetActor(context)));
            reviews.MapPost("/{operationId:guid}/rejections", (HttpContext context, Guid operationId, AdjustmentDecision command) =>
                ledger.DecideAdjustment(operationId, command, ReviewAction.RejectAdjustment, GetActor(context)));
            reviews.MapPost("/{operationId:guid}/cancellations", (HttpContext context, Guid operationId, AdjustmentDecision command) =>
                ledger.DecideAdjustment(operationId, command, ReviewAction.CancelAdjustment, GetActor(context)));
        }
        return app;
    }

    private static string? ReadBearer(HttpContext context) =>
        AuthenticationHeaderValue.TryParse(context.Request.Headers.Authorization, out var authorization) &&
        string.Equals(authorization.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase) ? authorization.Parameter : null;

    private static IResult SessionEnded(string message = "La sesión terminó o la cuenta está desactivada.") =>
        Results.Json(message, statusCode: StatusCodes.Status401Unauthorized);

    private static ReviewIdentity GetActor(HttpContext context) => (ReviewIdentity)context.Items[typeof(ReviewIdentity)]!;
}
