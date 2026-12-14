using System.Globalization;
using System.Security.Claims;
using System.Text.RegularExpressions;

sealed class AdminReturnRequestsGateway(HttpClient client)
{
    public const string Capability = "fulfillment.returns.read";
    public const string SyntheticReturnReview = "synthetic_return_review";
    public const string InvalidCaseContext = "invalid_case_context";
    public const string InvalidReasonCode = "invalid_reason_code";
    public const string InvalidPagination = "invalid_pagination";
    public const string MissingRequestMarker = "missing_request_marker";
    public const string DeniedRoleOrGrant = "denied_role_or_grant";
    public const int DefaultLimit = 25;

    private static readonly Regex CaseReferencePattern = new(
        "\\A[A-Za-z0-9][A-Za-z0-9._-]{1,62}[A-Za-z0-9]\\z",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static bool IsValidCaseReference(string? value) =>
        value is not null && CaseReferencePattern.IsMatch(value);

    public static bool TryParsePagination(IQueryCollection query, out int limit, out string? cursor)
    {
        limit = DefaultLimit;
        cursor = null;
        if (query.Keys.Any(key => key is not ("limit" or "cursor"))) return false;

        if (query.TryGetValue("limit", out var limitValues))
        {
            if (limitValues.Count != 1 || !int.TryParse(limitValues[0], NumberStyles.None,
                    CultureInfo.InvariantCulture, out limit) || limit is < 1 or > 50)
                return false;
        }

        if (query.TryGetValue("cursor", out var cursorValues))
        {
            if (cursorValues.Count != 1) return false;
            var value = cursorValues[0];
            if (value is null || value.Length is 0 or > 512) return false;
            cursor = value;
        }

        return true;
    }

    public async Task RelayRead(HttpContext context, ClaimsPrincipal user, int limit, string? cursor,
        string caseReference)
    {
        var actorId = user.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(actorId))
        {
            await RecordDeniedRead(context, user, InvalidCaseContext, caseReference);
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        var target = "internal/v1/admin/return-requests?limit=" + limit.ToString(CultureInfo.InvariantCulture);
        if (cursor is not null) target += "&cursor=" + Uri.EscapeDataString(cursor);
        using var request = new HttpRequestMessage(HttpMethod.Get, target);
        AddTrustedHeaders(request, actorId, "admin", context);
        request.Headers.TryAddWithoutValidation("X-Moda-Case-Reference", caseReference);
        request.Headers.TryAddWithoutValidation("X-Moda-Reason-Code", SyntheticReturnReview);
        await ServiceRelay.Send(client, request, context);
    }

    public async Task RecordDeniedRead(HttpContext context, ClaimsPrincipal user, string reasonCode,
        string? safeCaseReference = null)
    {
        // Anonymous requests cannot create unbounded writes in the Fulfillment audit store.
        if (user.Identity?.IsAuthenticated != true) return;

        var actorId = user.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(actorId)) actorId = "unknown";
        var actorType = user.IsInRole("Admin") ? "admin" :
            user.IsInRole("Seller") ? "seller" :
            user.IsInRole("Customer") ? "customer" : "other";

        var caseReference = safeCaseReference ?? context.Request.Headers["X-Moda-Case-Reference"].ToString();
        if (!IsValidCaseReference(caseReference)) caseReference = "missing-case";
        if (!IsDeniedReasonCode(reasonCode)) reasonCode = InvalidReasonCode;

        using var request = new HttpRequestMessage(HttpMethod.Post,
            "internal/v1/admin/return-requests/denied-read");
        AddTrustedHeaders(request, actorId, actorType, context);
        request.Headers.TryAddWithoutValidation("X-Moda-Case-Reference", caseReference);
        request.Headers.TryAddWithoutValidation("X-Moda-Reason-Code", reasonCode);
        using var response = await client.SendAsync(request, context.RequestAborted);
        if (!response.IsSuccessStatusCode)
        {
            var detail = (await response.Content.ReadAsStringAsync(context.RequestAborted)).Trim();
            throw new HttpRequestException(
                $"Fulfillment rejected the denied-read audit ({(int)response.StatusCode}): {detail}");
        }
    }

    private static bool IsDeniedReasonCode(string? value) => value is InvalidCaseContext or InvalidReasonCode or
        InvalidPagination or MissingRequestMarker or DeniedRoleOrGrant;

    private static void AddTrustedHeaders(HttpRequestMessage request, string actorId, string actorType,
        HttpContext context)
    {
        request.Headers.TryAddWithoutValidation("X-Moda-Request", "1");
        request.Headers.TryAddWithoutValidation("X-Moda-Admin-Id", actorId);
        request.Headers.TryAddWithoutValidation("X-Moda-Admin-Actor-Type", actorType);
        request.Headers.TryAddWithoutValidation("X-Moda-Admin-Capability", Capability);
        RequestCorrelation.AddHeader(request, context);
    }
}
