using System.Security.Claims;

sealed class AdminServiceAuditGateway(IHttpClientFactory clients)
{
    public const string PaymentsCapability = "payments.audit.read";
    public const string FulfillmentCapability = "fulfillment.audit.read";
    public const string SearchReviewReason = "admin_audit_search_review";

    public async Task ReadAsync(string service, HttpContext context, ClaimsPrincipal user,
        IAdminGrantAuthorization authorization)
    {
        var capability = service == "payments" ? PaymentsCapability : FulfillmentCapability;
        var denial = GetDenial(service, context, user, authorization, capability);
        if (denial is not null)
        {
            await RecordDeniedAsync(service, context, user, denial);
            var status = denial == "unauthenticated" ? StatusCodes.Status401Unauthorized :
                denial is "missing_request_marker" or "denied_role_or_grant"
                    ? StatusCodes.Status403Forbidden : StatusCodes.Status400BadRequest;
            await Results.Problem(statusCode: status,
                title: denial is "missing_request_marker" or "denied_role_or_grant"
                    ? "The service audit search is not authorized." : "The service audit search context is invalid.",
                extensions: new Dictionary<string, object?> { ["code"] = denial }).ExecuteAsync(context);
            return;
        }

        var actorId = user.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(actorId))
        {
            await Results.Problem(statusCode: StatusCodes.Status401Unauthorized, title: "Admin session required.")
                .ExecuteAsync(context);
            return;
        }
        var caseReference = context.Request.Headers["X-Moda-Case-Reference"].ToString();
        using var request = new HttpRequestMessage(HttpMethod.Get,
            "internal/v1/admin/audit-events" + context.Request.QueryString);
        AddTrustedHeaders(request, context, actorId, "admin", capability, caseReference, SearchReviewReason);
        using var response = await clients.CreateClient("admin-audit-" + service)
            .SendAsync(request, context.RequestAborted);
        context.Response.StatusCode = (int)response.StatusCode;
        context.Response.ContentType = response.Content.Headers.ContentType?.ToString();
        context.Response.Headers.CacheControl = "no-store";
        if (context.Response.StatusCode is not (204 or 304))
            await response.Content.CopyToAsync(context.Response.Body, context.RequestAborted);
    }

    private async Task RecordDeniedAsync(string service, HttpContext context, ClaimsPrincipal user, string reason)
    {
        if (user.Identity?.IsAuthenticated != true) return;
        var actorId = user.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(actorId)) return;
        var capability = service == "payments" ? PaymentsCapability : FulfillmentCapability;
        var caseReference = context.Request.Headers["X-Moda-Case-Reference"].ToString();
        if (!IsValidCaseReference(caseReference)) caseReference = "missing-case";
        using var request = new HttpRequestMessage(HttpMethod.Post,
            "internal/v1/admin/audit-events/denied-read");
        AddTrustedHeaders(request, context, actorId, ActorType(user), capability, caseReference, SearchReviewReason);
        request.Headers.TryAddWithoutValidation("X-Moda-Audit-Denial", reason);
        using var response = await clients.CreateClient("admin-audit-" + service)
            .SendAsync(request, context.RequestAborted);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"The {service} service could not record its audit-search denial.",
                null, response.StatusCode);
    }

    private static string? GetDenial(string service, HttpContext context, ClaimsPrincipal user,
        IAdminGrantAuthorization authorization, string capability)
    {
        if (user.Identity?.IsAuthenticated != true) return "unauthenticated";
        if (!IsValidCaseReference(context.Request.Headers["X-Moda-Case-Reference"].ToString()))
            return "invalid_case_context";
        if (context.Request.Headers["X-Moda-Reason-Code"] != SearchReviewReason)
            return "invalid_reason_code";
        if (context.Request.Headers["X-Moda-Request"] != "1") return "missing_request_marker";
        if (!user.IsInRole("Admin") || !authorization.HasGlobal(user, capability)) return "denied_role_or_grant";
        return null;
    }

    private static void AddTrustedHeaders(HttpRequestMessage request, HttpContext context, string actorId,
        string actorType, string capability, string caseReference, string reasonCode)
    {
        request.Headers.TryAddWithoutValidation("X-Moda-Request", "1");
        request.Headers.TryAddWithoutValidation("X-Moda-Admin-Id", actorId);
        request.Headers.TryAddWithoutValidation("X-Moda-Admin-Actor-Type", actorType);
        request.Headers.TryAddWithoutValidation("X-Moda-Admin-Capability", capability);
        request.Headers.TryAddWithoutValidation("X-Moda-Case-Reference", caseReference);
        request.Headers.TryAddWithoutValidation("X-Moda-Reason-Code", reasonCode);
        RequestCorrelation.AddHeader(request, context);
    }

    private static string ActorType(ClaimsPrincipal user) => user.IsInRole("Admin") ? "admin" :
        user.IsInRole("Seller") ? "seller" : user.IsInRole("Customer") ? "customer" : "other";

    private static bool IsValidCaseReference(string? value) => value is { Length: >= 3 and <= 64 } &&
        IsAsciiAlphaNumeric(value[0]) && IsAsciiAlphaNumeric(value[^1]) &&
        value.All(character => IsAsciiAlphaNumeric(character) || character is '-' or '_' or '.');

    private static bool IsAsciiAlphaNumeric(char value) =>
        value is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9';
}
