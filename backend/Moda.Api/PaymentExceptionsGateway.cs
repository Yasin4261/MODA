using System.Security.Claims;
sealed class PaymentExceptionsGateway(HttpClient client)
{
    private const string Capability = "payments.reconciliation.read";
    public const string LateCaptureReview = "late_capture_review";
    public const string InvalidCaseContext = "invalid_case_context";
    public const string InvalidReasonCode = "invalid_reason_code";
    public const string InvalidPagination = "invalid_pagination";
    public const string MissingRequestMarker = "missing_request_marker";
    public const string DeniedRoleOrGrant = "denied_role_or_grant";

    public static bool IsValidCaseReference(string? value) =>
        value is { Length: >= 3 and <= 64 } && IsAsciiAlphaNumeric(value[0]) && IsAsciiAlphaNumeric(value[^1]) &&
        value.All(character => IsAsciiAlphaNumeric(character) || character is '-' or '_' or '.') &&
        !ContainsPaymentNumberLikeSequence(value);

    public static bool IsSuccessfulReasonCode(string? value) => value == LateCaptureReview;

    public static bool IsDeniedReasonCode(string? value) => value is InvalidCaseContext or InvalidReasonCode or
        InvalidPagination or MissingRequestMarker or DeniedRoleOrGrant;

    public async Task RelayRead(HttpContext context, ClaimsPrincipal user, string reasonCode)
    {
        var actorId = user.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(actorId))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }
        var caseReference = context.Request.Headers["X-Moda-Case-Reference"].ToString();
        if (!IsValidCaseReference(caseReference) || !IsSuccessfulReasonCode(reasonCode))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        using var request = new HttpRequestMessage(HttpMethod.Get,
            "internal/v1/admin/payment-exceptions" + context.Request.QueryString);
        AddTrustedHeaders(request, actorId, "admin", context);
        request.Headers.TryAddWithoutValidation("X-Moda-Case-Reference", caseReference);
        request.Headers.TryAddWithoutValidation("X-Moda-Reason-Code", reasonCode);
        await ServiceRelay.Send(client, request, context);
    }

    public async Task RecordDeniedRead(HttpContext context, ClaimsPrincipal user, string reasonCode,
        string? safeCaseReference = null)
    {
        // Anonymous traffic is rejected at the gateway. Never let unauthenticated
        // public requests create unbounded writes in the Payments audit database.
        if (user.Identity?.IsAuthenticated != true) return;

        var actorId = user.FindFirstValue(ClaimTypes.NameIdentifier);
        var actorType = "other";
        if (user.IsInRole("Admin")) actorType = "admin";
        else if (user.IsInRole("Seller")) actorType = "seller";
        else if (user.IsInRole("Customer")) actorType = "customer";
        if (string.IsNullOrWhiteSpace(actorId)) actorId = "unknown";

        var caseReference = safeCaseReference ?? context.Request.Headers["X-Moda-Case-Reference"].ToString();
        if (!IsValidCaseReference(caseReference)) caseReference = "missing-case";
        if (!IsDeniedReasonCode(reasonCode)) reasonCode = InvalidReasonCode;

        using var request = new HttpRequestMessage(HttpMethod.Post,
            "internal/v1/admin/payment-exceptions/denied-read");
        AddTrustedHeaders(request, actorId, actorType, context);
        request.Headers.TryAddWithoutValidation("X-Moda-Case-Reference", caseReference);
        request.Headers.TryAddWithoutValidation("X-Moda-Reason-Code", reasonCode);
        using var response = await client.SendAsync(request, context.RequestAborted);
        if (!response.IsSuccessStatusCode)
        {
            var detail = (await response.Content.ReadAsStringAsync(context.RequestAborted)).Trim();
            throw new HttpRequestException($"Payments rejected the denied-read audit ({(int)response.StatusCode}): {detail}");
        }
    }

    private static void AddTrustedHeaders(HttpRequestMessage request, string actorId, string actorType,
        HttpContext context)
    {
        request.Headers.TryAddWithoutValidation("X-Moda-Request", "1");
        request.Headers.TryAddWithoutValidation("X-Moda-Admin-Id", actorId);
        request.Headers.TryAddWithoutValidation("X-Moda-Admin-Actor-Type", actorType);
        request.Headers.TryAddWithoutValidation("X-Moda-Admin-Capability", Capability);
        RequestCorrelation.AddHeader(request, context);
    }

    private static bool IsAsciiAlphaNumeric(char value) =>
        value is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9';

    private static bool ContainsPaymentNumberLikeSequence(string value)
    {
        var sequenceDigits = 0;
        for (var index = 0; index < value.Length; index++)
        {
            var character = value[index];
            if (character is >= '0' and <= '9')
            {
                if (++sequenceDigits >= 12) return true;
                continue;
            }
            if ((character is '-' or '_' or '.') && index > 0 && index + 1 < value.Length &&
                IsAsciiDigit(value[index - 1]) && IsAsciiDigit(value[index + 1])) continue;
            sequenceDigits = 0;
        }
        return false;
    }

    private static bool IsAsciiDigit(char value) => value is >= '0' and <= '9';

}
