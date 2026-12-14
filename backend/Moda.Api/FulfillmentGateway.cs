using System.Security.Claims;

sealed class FulfillmentGateway(HttpClient client)
{
    public async Task Relay(HttpContext context)
    {
        var role = context.User.FindFirstValue(ClaimTypes.Role);
        var customerId = role == "Customer" ? context.User.FindFirstValue(ClaimTypes.NameIdentifier) : null;
        var sellerId = role == "Seller" ? context.User.FindFirstValue("moda:seller-id") : null;
        if (string.IsNullOrWhiteSpace(customerId) && string.IsNullOrWhiteSpace(sellerId))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        using var request = ServiceRelay.CreateRequest(context);
        request.Headers.Add("X-Moda-Request", "1");
        if (!string.IsNullOrWhiteSpace(customerId)) request.Headers.Add("X-Moda-Customer-Id", customerId);
        if (!string.IsNullOrWhiteSpace(sellerId)) request.Headers.Add("X-Moda-Seller-Id", sellerId);
        RequestCorrelation.AddHeader(request, context);
        if (context.Request.Headers.TryGetValue("Idempotency-Key", out var key))
            request.Headers.TryAddWithoutValidation("Idempotency-Key", key.ToArray());
        await ServiceRelay.Send(client, request, context);
    }
}
