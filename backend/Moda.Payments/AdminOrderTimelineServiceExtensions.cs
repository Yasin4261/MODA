namespace Moda.Payments;

public static class AdminOrderTimelineServiceExtensions
{
    public static IEndpointRouteBuilder MapAdminOrderTimelineEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/internal/v1/admin/orders/{orderId:guid}/timeline", async (
            Guid orderId,
            HttpContext context,
            AdminPaymentOrderTimelineApplication timeline,
            CancellationToken cancellationToken) =>
        {
            var result = await timeline.ReadAsync(orderId, ReadContext(context), cancellationToken);
            return Results.Ok(result);
        });

        endpoints.MapPost("/internal/v1/admin/orders/{orderId:guid}/timeline/denied-read", async (
            Guid orderId,
            HttpContext context,
            AdminPaymentOrderTimelineApplication timeline,
            CancellationToken cancellationToken) =>
        {
            if (!TryReadActor(context, out _))
                throw new PaymentsFailure(StatusCodes.Status401Unauthorized, "admin_session_required",
                    "A verified actor is required to audit a denied order timeline read.");
            if (!HasCapability(context))
                throw new PaymentsFailure(StatusCodes.Status403Forbidden, "order_timeline_read_forbidden",
                    "The order timeline capability is required to record this denial.");
            var request = ReadContext(context);
            var reasonCode = request.ReasonCode is AdminPaymentOrderTimelineApplication.InvalidCaseContext or
                AdminPaymentOrderTimelineApplication.InvalidReasonCode or
                AdminPaymentOrderTimelineApplication.MissingRequestMarker or
                AdminPaymentOrderTimelineApplication.DeniedRoleOrGrant
                ? request.ReasonCode
                : AdminPaymentOrderTimelineApplication.InvalidReasonCode;
            await timeline.RecordDeniedReadAsync(orderId, request, reasonCode, cancellationToken);
            return Results.NoContent();
        });

        return endpoints;
    }

    private static AdminOrderTimelineRequestContext ReadContext(HttpContext context) => new(
        context.Request.Headers["X-Moda-Request"] == "1",
        context.Request.Headers["X-Moda-Admin-Id"].ToString(),
        context.Request.Headers["X-Moda-Admin-Actor-Type"].ToString(),
        context.Request.Headers["X-Moda-Admin-Capability"].ToString(),
        context.Request.Headers["X-Moda-Case-Reference"].ToString(),
        context.Request.Headers["X-Moda-Reason-Code"].ToString(),
        context.Request.Headers["X-Correlation-ID"].ToString());

    private static bool TryReadActor(HttpContext context, out string actorId)
    {
        actorId = context.Request.Headers["X-Moda-Admin-Id"].ToString();
        return !string.IsNullOrWhiteSpace(actorId) && actorId.Length <= 450 && !actorId.Any(char.IsControl);
    }

    private static bool HasCapability(HttpContext context) =>
        string.Equals(context.Request.Headers["X-Moda-Admin-Capability"].ToString(),
            AdminPaymentOrderTimelineApplication.Capability, StringComparison.Ordinal);
}
