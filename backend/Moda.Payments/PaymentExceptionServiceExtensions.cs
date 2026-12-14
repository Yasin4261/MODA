using Microsoft.AspNetCore.Http;
using System.Globalization;

namespace Moda.Payments;

public static class PaymentExceptionServiceExtensions
{
    public static IEndpointRouteBuilder MapPaymentExceptionEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/internal/v1/admin/payment-exceptions", async (
            HttpContext context,
            AdminPaymentExceptionsApplication exceptions,
            CancellationToken cancellationToken) =>
        {
            if (!TryReadActor(context, out var actorId))
                throw new PaymentsFailure(StatusCodes.Status401Unauthorized, "admin_session_required",
                    "A validated Admin session is required.");
            if (!HasCapability(context) ||
                !string.Equals(context.Request.Headers["X-Moda-Admin-Actor-Type"].ToString(), "admin", StringComparison.Ordinal))
                throw new PaymentsFailure(StatusCodes.Status403Forbidden, "payment_exception_read_forbidden",
                    "The payment reconciliation read capability is required.");
            var caseReference = context.Request.Headers["X-Moda-Case-Reference"].ToString().Trim();
            var reason = context.Request.Headers["X-Moda-Case-Reason"].ToString().Trim();
            var deniedAudit = new PaymentExceptionAuditContext(actorId, "admin", caseReference, reason,
                CorrelationId(context), "denied", 0);
            var query = context.Request.Query;
            int? limit = null;
            string? cursor = null;
            var validQuery = query.Keys.All(key => key is "limit" or "cursor") &&
                query.All(parameter => parameter.Value.Count == 1);
            if (validQuery && query.TryGetValue("limit", out var limitValues))
            {
                if (int.TryParse(limitValues[0], NumberStyles.None, CultureInfo.InvariantCulture, out var parsedLimit))
                    limit = parsedLimit;
                else
                    validQuery = false;
            }
            if (validQuery && query.TryGetValue("cursor", out var cursorValues))
                cursor = cursorValues[0];
            if (!validQuery)
            {
                await exceptions.RecordDeniedReadAsync(deniedAudit, cancellationToken);
                return Results.BadRequest(new { code = "invalid_payment_exception_query" });
            }
            var audit = new PaymentExceptionAuditContext(actorId, "admin", caseReference, reason,
                CorrelationId(context), "succeeded", 0);
            var page = await exceptions.ReadAsync(limit, cursor, audit, cancellationToken);
            return Results.Ok(page);
        });

        endpoints.MapPost("/internal/v1/admin/payment-exceptions/denied-read", async (
            HttpContext context,
            AdminPaymentExceptionsApplication exceptions,
            CancellationToken cancellationToken) =>
        {
            if (!TryReadActor(context, out var actorId))
                throw new PaymentsFailure(StatusCodes.Status401Unauthorized, "admin_session_required",
                    "A verified actor is required to audit a denied read.");
            if (!HasCapability(context))
                throw new PaymentsFailure(StatusCodes.Status403Forbidden, "payment_exception_read_forbidden",
                    "The payment reconciliation read capability is required to record this denial.");
            var actorType = context.Request.Headers["X-Moda-Admin-Actor-Type"].ToString();
            if (actorType is not ("admin" or "seller" or "customer" or "anonymous" or "other")) actorType = "other";
            var caseReference = context.Request.Headers["X-Moda-Case-Reference"].ToString().Trim();
            var reason = context.Request.Headers["X-Moda-Case-Reason"].ToString().Trim();
            if (!AdminPaymentExceptionsApplication.ValidCaseReference(caseReference)) caseReference = "missing-case";
            if (!AdminPaymentExceptionsApplication.ValidReason(reason))
                reason = "A valid case reference and reason were not supplied.";
            var audit = new PaymentExceptionAuditContext(actorId, actorType, caseReference, reason,
                CorrelationId(context), "denied", 0);
            await exceptions.RecordDeniedReadAsync(audit, cancellationToken);
            return Results.NoContent();
        });
        return endpoints;
    }

    private static bool TryReadActor(HttpContext context, out string actorId)
    {
        actorId = context.Request.Headers["X-Moda-Admin-Id"].ToString();
        return !string.IsNullOrWhiteSpace(actorId) && actorId.Length <= 450 && !actorId.Any(char.IsControl);
    }

    private static bool HasCapability(HttpContext context) =>
        string.Equals(context.Request.Headers["X-Moda-Admin-Capability"].ToString(),
            AdminPaymentExceptionsApplication.Capability, StringComparison.Ordinal);

    private static string CorrelationId(HttpContext context)
    {
        var value = context.Request.Headers["X-Correlation-ID"].ToString();
        return value.Length is > 0 and <= 128 && !value.Any(char.IsControl) ? value : Guid.NewGuid().ToString("N");
    }
}
