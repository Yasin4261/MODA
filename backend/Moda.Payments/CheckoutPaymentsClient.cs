using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace Moda.Payments;

public interface ICheckoutPaymentsClient
{
    Task<(bool Success, int StatusCode, string? Code)> ConfirmAsync(Guid orderId, CapturePaymentCommand command,
        CancellationToken cancellationToken);
}

public sealed class CheckoutPaymentsClient(HttpClient client) : ICheckoutPaymentsClient
{
    public async Task<(bool Success, int StatusCode, string? Code)> ConfirmAsync(Guid orderId,
        CapturePaymentCommand command, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post,
            $"internal/v1/payment-confirmations/{orderId:D}")
        {
            Content = JsonContent.Create(command, options: PaymentsSerialization.Web)
        };
        request.Headers.TryAddWithoutValidation("X-Moda-Request", "1");
        using var response = await client.SendAsync(request, cancellationToken);
        if (response.IsSuccessStatusCode) return (true, (int)response.StatusCode, null);
        if ((int)response.StatusCode >= 500)
            throw new HttpRequestException($"Checkout payment confirmation returned {(int)response.StatusCode}.", null, response.StatusCode);

        var raw = await response.Content.ReadAsStringAsync(cancellationToken);
        string? code = null;
        try
        {
            using var document = JsonDocument.Parse(raw);
            if (document.RootElement.TryGetProperty("code", out var direct)) code = direct.GetString();
            else if (document.RootElement.TryGetProperty("extensions", out var extensions) &&
                     extensions.TryGetProperty("code", out var extensionCode)) code = extensionCode.GetString();
        }
        catch (JsonException) { }
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            throw new HttpRequestException("Checkout rejected the Payments service key.", null, response.StatusCode);
        return (false, (int)response.StatusCode, code ?? "checkout_rejected_payment");
    }
}
