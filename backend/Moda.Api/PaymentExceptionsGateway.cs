using System.Security.Claims;
sealed class PaymentExceptionsGateway(HttpClient client)
{
    private const string Capability = "payments.reconciliation.read";

    public static bool IsValidCaseReference(string value) => value.Length is >= 3 and <= 64 &&
        !value.Any(char.IsControl) && value.Trim() == value;

    public static bool IsValidReason(string value) => value.Length is >= 5 and <= 400 &&
        !value.Any(char.IsControl) && value.Trim() == value;

    public async Task RelayRead(HttpContext context, ClaimsPrincipal user)
    {
        var actorId = user.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(actorId))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        using var request = new HttpRequestMessage(HttpMethod.Get,
            "internal/v1/admin/payment-exceptions" + context.Request.QueryString);
        AddTrustedHeaders(request, actorId, "admin", context);
        request.Headers.TryAddWithoutValidation("X-Moda-Case-Reference",
            context.Request.Headers["X-Moda-Case-Reference"].ToString().Trim());
        request.Headers.TryAddWithoutValidation("X-Moda-Case-Reason",
            context.Request.Headers["X-Moda-Case-Reason"].ToString().Trim());
        await ServiceRelay.Send(client, request, context);
    }

    public async Task RecordDeniedRead(HttpContext context, ClaimsPrincipal user)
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

        var caseReference = context.Request.Headers["X-Moda-Case-Reference"].ToString().Trim();
        var reason = context.Request.Headers["X-Moda-Case-Reason"].ToString().Trim();
        if (!IsValidCaseReference(caseReference)) caseReference = "missing-case";
        if (!IsValidReason(reason)) reason = "A valid case reference and reason were not supplied.";

        using var request = new HttpRequestMessage(HttpMethod.Post,
            "internal/v1/admin/payment-exceptions/denied-read");
        AddTrustedHeaders(request, actorId, actorType, context);
        request.Headers.TryAddWithoutValidation("X-Moda-Case-Reference", caseReference);
        request.Headers.TryAddWithoutValidation("X-Moda-Case-Reason", reason);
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

}
