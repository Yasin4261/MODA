using System.Net;
using System.Net.Http.Json;

namespace Moda.Payments;

public interface IFulfillmentReturnReviewReader
{
    Task<bool> HasReturnRequestAsync(Guid orderId, string correlationId, CancellationToken cancellationToken);
}

public sealed class HttpFulfillmentReturnReviewReader(HttpClient client) : IFulfillmentReturnReviewReader
{
    public async Task<bool> HasReturnRequestAsync(Guid orderId, string correlationId,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"internal/v1/orders/{orderId:D}/return-review");
        if (!string.IsNullOrWhiteSpace(correlationId))
            request.Headers.TryAddWithoutValidation("X-Correlation-ID", correlationId);
        using var response = await client.SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
            throw new HttpRequestException("Fulfillment could not resolve a captured Payments order.", null, response.StatusCode);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Fulfillment return-review lookup returned {(int)response.StatusCode}.",
                null, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<FulfillmentReturnReviewView>(cancellationToken: cancellationToken)
            ?? throw new HttpRequestException("Fulfillment returned an empty return-review result.");
        if (result.OrderId != orderId)
            throw new HttpRequestException("Fulfillment returned a mismatched order in its return-review result.");
        return result.ReturnReviewRequired;
    }
}
