using System.Security.Claims;
using Microsoft.AspNetCore.Http.Features;

sealed class SettlementSimulationGateway(HttpClient client)
{
    public async Task Relay(HttpContext context, ClaimsPrincipal user, string targetPath)
    {
        var adminId = user.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(adminId))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        var incoming = context.Request;
        using var request = new HttpRequestMessage(new HttpMethod(incoming.Method), targetPath);
        if (context.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody == true)
        {
            request.Content = new StreamContent(incoming.Body);
            if (incoming.ContentType is { } contentType)
                request.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);
        }
        request.Headers.Add("X-Moda-Request", "1");
        request.Headers.Add("X-Moda-Admin-Id", adminId);
        request.Headers.Add("X-Moda-Admin-Capability", "payments.settlements.simulate");
        RequestCorrelation.AddHeader(request, context);
        await ServiceRelay.Send(client, request, context);
    }
}
