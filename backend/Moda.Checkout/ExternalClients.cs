using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace Moda.Checkout;

public interface IInventoryClient
{
    Task<OfferLookupResponse> LookupAsync(Guid[] offerIds, CancellationToken cancellationToken);
    Task<ReservationResult?> GetReservationByOrderAsync(Guid orderId, CancellationToken cancellationToken);
    Task<ReservationResult> ReserveAsync(ReservationCommand command, CancellationToken cancellationToken);
}

public interface ICatalogClient
{
    Task<IReadOnlyDictionary<Guid, VariantText>> GetVariantsAsync(Guid[] variantIds, string language, CancellationToken cancellationToken);
}

public interface IActiveSellerDirectory
{
    Task<HashSet<string>> GetActiveSellersAsync(string[] sellerIds, CancellationToken cancellationToken);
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
