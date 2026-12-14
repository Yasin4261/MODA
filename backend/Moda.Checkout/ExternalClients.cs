using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace Moda.Checkout;

public interface IInventoryClient
{
    Task<OfferLookupResponse> LookupAsync(Guid[] offerIds, CancellationToken cancellationToken);
    Task<ReservationResult?> GetReservationByOrderAsync(Guid orderId, CancellationToken cancellationToken);
    Task<ReservationResult> ReserveAsync(ReservationCommand command, CancellationToken cancellationToken);
    Task<ReservationResult> ConsumeAsync(Guid orderId, ConsumeReservationCommand command, CancellationToken cancellationToken);
}

public interface IPaymentsClient
{
    Task<PaymentAttemptView> CreateAttemptAsync(CreatePaymentAttemptRequest request, CancellationToken cancellationToken);
    Task<SimulatedPaymentResult> SimulateCaptureAsync(Guid orderId, Guid attemptId, CancellationToken cancellationToken);
    Task<SimulatedPaymentResult> SimulateFailureAsync(Guid orderId, Guid attemptId, CancellationToken cancellationToken);
}

public interface ICatalogClient
{
    Task<IReadOnlyDictionary<Guid, VariantText>> GetVariantsAsync(Guid[] variantIds, string language, CancellationToken cancellationToken);
}

public interface IActiveSellerDirectory
{
    Task<HashSet<string>> GetActiveSellersAsync(string[] sellerIds, CancellationToken cancellationToken);
}

public interface ICustomerAddressDirectory
{
    Task<DeliveryAddressSnapshot?> GetAddressAsync(string customerId, Guid addressId, CancellationToken cancellationToken);
}

public interface ICampaignAttributionValidator
{
    Task<Guid?> ResolveAsync(string code, Guid variantId, CancellationToken cancellationToken);
}

public sealed class CampaignAttributionValidator(HttpClient client) : ICampaignAttributionValidator
{
    public async Task<Guid?> ResolveAsync(string code, Guid variantId, CancellationToken cancellationToken)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, "internal/v1/share-links/resolve")
        {
            Content = JsonContent.Create(new CampaignValidationRequest(code, variantId), options: CheckoutSerialization.Web),
        };
        message.Headers.TryAddWithoutValidation("X-Moda-Request", "1");
        using var response = await client.SendAsync(message, cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Promotions campaign validation returned {(int)response.StatusCode}.", null, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<CampaignValidationResponse>(CheckoutSerialization.Web, cancellationToken)
            ?? throw new HttpRequestException("Promotions returned an empty campaign validation response.");
        return result.CampaignId;
    }
}

public sealed class InventoryClient(HttpClient client) : IInventoryClient
{
    public async Task<OfferLookupResponse> LookupAsync(Guid[] offerIds, CancellationToken cancellationToken)
    {
        if (offerIds.Length == 0) return new([], []);
        using var response = await client.PostAsJsonAsync("internal/v1/offers/lookup", new OfferLookupRequest(offerIds), cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Inventory offer lookup returned {(int)response.StatusCode}.", null, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<OfferLookupResponse>(CheckoutSerialization.Web, cancellationToken)
            ?? throw new HttpRequestException("Inventory returned an empty offer lookup response.");
    }

    public async Task<ReservationResult?> GetReservationByOrderAsync(Guid orderId, CancellationToken cancellationToken)
    {
        using var response = await client.GetAsync($"internal/v1/reservations/by-order/{orderId:D}", cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Inventory reservation lookup returned {(int)response.StatusCode}.", null, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<ReservationResult>(CheckoutSerialization.Web, cancellationToken)
            ?? throw new HttpRequestException("Inventory returned an empty reservation lookup response.");
    }

    public async Task<ReservationResult> ReserveAsync(ReservationCommand command, CancellationToken cancellationToken)
    {
        using var response = await client.PostAsJsonAsync("internal/v1/reservations", command, CheckoutSerialization.Web, cancellationToken);
        if (response.StatusCode is HttpStatusCode.OK or HttpStatusCode.Conflict)
        {
            var result = await response.Content.ReadFromJsonAsync<ReservationResult>(CheckoutSerialization.Web, cancellationToken);
            if (result is not null) return result;
        }
        if (response.StatusCode == HttpStatusCode.BadRequest)
        {
            var body = await response.Content.ReadFromJsonAsync<Dictionary<string, JsonElement>>(CheckoutSerialization.Web, cancellationToken);
            var code = body is not null && body.TryGetValue("code", out var codeValue) ? codeValue.GetString() : null;
            throw new CheckoutFailure(StatusCodes.Status409Conflict, code ?? "reservation_rejected", "The stock reservation could not be completed.");
        }
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Inventory reservation returned {(int)response.StatusCode}.", null, response.StatusCode);
        throw new HttpRequestException("Inventory returned an invalid reservation response.");
    }

    public async Task<ReservationResult> ConsumeAsync(Guid orderId, ConsumeReservationCommand command, CancellationToken cancellationToken)
    {
        using var response = await client.PostAsJsonAsync($"internal/v1/reservations/by-order/{orderId:D}/consume", command, CheckoutSerialization.Web, cancellationToken);
        if (response.IsSuccessStatusCode)
            return await response.Content.ReadFromJsonAsync<ReservationResult>(CheckoutSerialization.Web, cancellationToken)
                ?? throw new HttpRequestException("Inventory returned an empty consumption response.");
        var body = await response.Content.ReadFromJsonAsync<ReservationResult>(CheckoutSerialization.Web, cancellationToken);
        if (response.StatusCode == HttpStatusCode.Conflict && body is not null) return body;
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Inventory reservation consumption returned {(int)response.StatusCode}.", null, response.StatusCode);
        throw new HttpRequestException("Inventory returned an invalid consumption response.");
    }
}

public sealed class PaymentsClient(HttpClient client) : IPaymentsClient
{
    public async Task<PaymentAttemptView> CreateAttemptAsync(CreatePaymentAttemptRequest request, CancellationToken cancellationToken)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, "internal/v1/attempts")
        {
            Content = JsonContent.Create(request, options: CheckoutSerialization.Web)
        };
        message.Headers.TryAddWithoutValidation("Idempotency-Key", request.IdempotencyKey);
        message.Headers.TryAddWithoutValidation("X-Moda-Request", "1");
        using var response = await client.SendAsync(message, cancellationToken);
        if (response.IsSuccessStatusCode)
            return await response.Content.ReadFromJsonAsync<PaymentAttemptView>(CheckoutSerialization.Web, cancellationToken)
                ?? throw new HttpRequestException("Payments returned an empty attempt response.");
        if (response.StatusCode == HttpStatusCode.Conflict)
            throw new CheckoutFailure(409, "payment_attempt_conflict", "This order already has a different payment attempt.");
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Payments attempt creation returned {(int)response.StatusCode}.", null, response.StatusCode);
        throw new HttpRequestException("Payments returned an invalid attempt response.");
    }

    public async Task<SimulatedPaymentResult> SimulateCaptureAsync(Guid orderId, Guid attemptId, CancellationToken cancellationToken)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, $"internal/v1/local-simulator/attempts/{attemptId:D}/capture")
        {
            Content = JsonContent.Create(new { orderId }, options: CheckoutSerialization.Web)
        };
        message.Headers.TryAddWithoutValidation("X-Moda-Request", "1");
        using var response = await client.SendAsync(message, cancellationToken);
        if (response.IsSuccessStatusCode)
            return await response.Content.ReadFromJsonAsync<SimulatedPaymentResult>(CheckoutSerialization.Web, cancellationToken)
                ?? throw new HttpRequestException("Payments returned an empty simulator response.");
        if (response.StatusCode == HttpStatusCode.Conflict)
            throw new CheckoutFailure(409, "payment_simulation_rejected", "The local payment simulator could not capture this order.");
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Payments simulator returned {(int)response.StatusCode}.", null, response.StatusCode);
        throw new HttpRequestException("Payments returned an invalid simulator response.");
    }

    public async Task<SimulatedPaymentResult> SimulateFailureAsync(Guid orderId, Guid attemptId, CancellationToken cancellationToken)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, $"internal/v1/local-simulator/attempts/{attemptId:D}/fail")
        {
            Content = JsonContent.Create(new { orderId }, options: CheckoutSerialization.Web)
        };
        message.Headers.TryAddWithoutValidation("X-Moda-Request", "1");
        using var response = await client.SendAsync(message, cancellationToken);
        if (response.IsSuccessStatusCode)
            return await response.Content.ReadFromJsonAsync<SimulatedPaymentResult>(CheckoutSerialization.Web, cancellationToken)
                ?? throw new HttpRequestException("Payments returned an empty simulator response.");
        if (response.StatusCode == HttpStatusCode.Conflict)
            throw new CheckoutFailure(409, "payment_simulation_rejected", "The local payment simulator could not fail this order.");
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Payments simulator returned {(int)response.StatusCode}.", null, response.StatusCode);
        throw new HttpRequestException("Payments returned an invalid simulator response.");
    }
}

public sealed class CatalogClient(HttpClient client) : ICatalogClient
{
    public async Task<IReadOnlyDictionary<Guid, VariantText>> GetVariantsAsync(Guid[] variantIds, string language, CancellationToken cancellationToken)
    {
        if (variantIds.Length == 0) return new Dictionary<Guid, VariantText>();
        using var response = await client.PostAsJsonAsync("internal/v1/catalog/variants", new { ids = variantIds, lang = language }, cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Catalog variant lookup returned {(int)response.StatusCode}.", null, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<CatalogVariantResponse>(CheckoutSerialization.Web, cancellationToken)
            ?? throw new HttpRequestException("Catalog returned an empty variant lookup response.");
        return result.Items.ToDictionary(item => item.VariantId);
    }
}

public sealed class IdentitySellerDirectory(HttpClient client) : IActiveSellerDirectory
{
    public async Task<HashSet<string>> GetActiveSellersAsync(string[] sellerIds, CancellationToken cancellationToken)
    {
        if (sellerIds.Length == 0) return new(StringComparer.Ordinal);
        using var response = await client.PostAsJsonAsync("internal/sellers/active", new SellerIdsRequest(sellerIds), cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Identity seller lookup returned {(int)response.StatusCode}.", null, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<SellerIdsResponse>(CheckoutSerialization.Web, cancellationToken)
            ?? throw new HttpRequestException("Identity returned an empty seller lookup response.");
        return result.Ids.ToHashSet(StringComparer.Ordinal);
    }
}

public sealed class IdentityCustomerAddressDirectory(HttpClient client) : ICustomerAddressDirectory
{
    public async Task<DeliveryAddressSnapshot?> GetAddressAsync(string customerId, Guid addressId,
        CancellationToken cancellationToken)
    {
        var path = $"internal/customer-addresses/{addressId:D}?customerId={Uri.EscapeDataString(customerId)}";
        using var response = await client.GetAsync(path, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Identity address lookup returned {(int)response.StatusCode}.", null, response.StatusCode);
        var address = await response.Content.ReadFromJsonAsync<IdentityCustomerAddress>(CheckoutSerialization.Web, cancellationToken)
            ?? throw new HttpRequestException("Identity returned an empty customer address.");
        return new DeliveryAddressSnapshot(address.Id, address.Version, address.Recipient, address.Phone,
            address.CountryCode, address.City, address.District, address.Neighborhood, address.PostalCode,
            address.AddressLine1, address.AddressLine2, address.DeliveryInstructions);
    }

    private sealed record IdentityCustomerAddress(Guid Id, string Recipient, string Phone, string CountryCode,
        string City, string District, string Neighborhood, string? PostalCode, string AddressLine1,
        string? AddressLine2, string? DeliveryInstructions, long Version, DateTimeOffset UpdatedAt);
}
