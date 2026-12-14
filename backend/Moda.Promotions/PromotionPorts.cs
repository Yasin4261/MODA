using System.Net.Http.Json;

namespace Moda.Promotions;

public interface IOfferEligibilityReader
{
    Task<InventoryOffer?> ReadAsync(Guid offerId, CancellationToken cancellationToken);
}

public interface ICatalogShareTargetReader
{
    Task<CatalogShareTarget?> ReadAsync(Guid variantId, CancellationToken cancellationToken);
}

public interface ICheckoutCampaignReader
{
    Task<IReadOnlyDictionary<Guid, CheckoutCampaignConversionCount>> ReadConfirmedOrderCountsAsync(Guid[] campaignIds,
        CancellationToken cancellationToken);
}

public sealed class InventoryOfferReader(HttpClient client) : IOfferEligibilityReader
{
    public async Task<InventoryOffer?> ReadAsync(Guid offerId, CancellationToken cancellationToken)
    {
        using var response = await client.PostAsJsonAsync("internal/v1/offers/lookup",
            new InventoryLookupRequest([offerId]), cancellationToken);
        if (!response.IsSuccessStatusCode) throw new HttpRequestException("Inventory eligibility lookup failed.", null, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<InventoryLookupResponse>(cancellationToken: cancellationToken)
            ?? throw new HttpRequestException("Inventory returned an empty offer lookup.");
        return result.Offers.SingleOrDefault(offer => offer.Id == offerId);
    }
}

public sealed class CatalogShareTargetReader(HttpClient client) : ICatalogShareTargetReader
{
    public async Task<CatalogShareTarget?> ReadAsync(Guid variantId, CancellationToken cancellationToken)
    {
        using var response = await client.PostAsJsonAsync("internal/v1/promotions/targets",
            new CatalogTargetRequest([variantId]), cancellationToken);
        if (!response.IsSuccessStatusCode) throw new HttpRequestException("Catalog target lookup failed.", null, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<CatalogTargetResponse>(cancellationToken: cancellationToken)
            ?? throw new HttpRequestException("Catalog returned an empty target lookup.");
        return result.Items.SingleOrDefault(target => target.VariantId == variantId);
    }
}

public sealed class CheckoutCampaignReader(HttpClient client) : ICheckoutCampaignReader
{
    public async Task<IReadOnlyDictionary<Guid, CheckoutCampaignConversionCount>> ReadConfirmedOrderCountsAsync(Guid[] campaignIds,
        CancellationToken cancellationToken)
    {
        if (campaignIds.Length == 0) return new Dictionary<Guid, CheckoutCampaignConversionCount>();
        using var message = new HttpRequestMessage(HttpMethod.Post, "internal/v1/campaign-conversions")
        {
            Content = JsonContent.Create(new CampaignConversionQuery(campaignIds)),
        };
        message.Headers.TryAddWithoutValidation("X-Moda-Request", "1");
        using var response = await client.SendAsync(message, cancellationToken);
        if (!response.IsSuccessStatusCode) throw new HttpRequestException("Checkout campaign aggregate lookup failed.", null, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<CheckoutCampaignCountsResponse>(cancellationToken: cancellationToken)
            ?? throw new HttpRequestException("Checkout returned an empty campaign aggregate.");
        return result.Items.ToDictionary(item => item.CampaignId);
    }
}
