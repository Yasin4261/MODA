using System.Net;
using System.Net.Http.Json;

namespace Moda.Fulfillment;

public interface ICheckoutOrderReader
{
    Task<CheckoutFulfillmentOrder?> GetOrderAsync(Guid orderId, string correlationId,
        CancellationToken cancellationToken, string? sellerId = null);
}

public sealed class HttpCheckoutOrderReader(HttpClient client) : ICheckoutOrderReader
{
    public async Task<CheckoutFulfillmentOrder?> GetOrderAsync(Guid orderId, string correlationId,
        CancellationToken cancellationToken, string? sellerId = null)
    {
        var sellerFilter = string.IsNullOrWhiteSpace(sellerId) ? string.Empty : "?sellerId=" + Uri.EscapeDataString(sellerId);
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"internal/v1/orders/{orderId:D}/fulfillment{sellerFilter}");
        if (!string.IsNullOrWhiteSpace(correlationId))
            request.Headers.TryAddWithoutValidation("X-Correlation-ID", correlationId);
        using var response = await client.SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        if (response.StatusCode == HttpStatusCode.Conflict)
            throw new FulfillmentFailure(409, "order_not_fulfillable", "The order is not confirmed for fulfillment.");
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Checkout fulfillment order lookup returned {(int)response.StatusCode}.",
                null, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<CheckoutFulfillmentOrder>(cancellationToken: cancellationToken)
            ?? throw new HttpRequestException("Checkout returned an empty fulfillment order.");
    }
}
