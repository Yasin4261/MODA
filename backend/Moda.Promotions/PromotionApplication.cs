namespace Moda.Promotions;

public sealed class PromotionApplication(
    PromotionStore store,
    IOfferEligibilityReader offers,
    ICatalogShareTargetReader catalog,
    ICheckoutCampaignReader checkout)
{
    public async Task<ShareLinkView?> CreateAsync(string sellerId, ShareLinkCreateRequest input,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(sellerId) || input.OfferId == Guid.Empty ||
            input.Channel is not ("instagram" or "tiktok")) return null;
        var offer = await offers.ReadAsync(input.OfferId, cancellationToken);
        if (offer is null || !offer.Active || !string.Equals(offer.SellerId, sellerId, StringComparison.Ordinal)) return null;
        var target = await catalog.ReadAsync(offer.VariantId, cancellationToken);
        if (target is null || !IsProductSlug(target.ProductSlug)) return null;
        return await store.CreateAsync(sellerId, offer, target.ProductSlug, input.Channel, cancellationToken);
    }

    public async Task<IReadOnlyList<ShareLinkView>> ReadSellerAsync(string sellerId, CancellationToken cancellationToken)
    {
        var items = await store.ReadSellerAsync(sellerId, cancellationToken);
        if (items.Count == 0) return items;
        var counts = new Dictionary<Guid, CheckoutCampaignConversionCount>();
        foreach (var batch in items.Select(item => item.Id).Chunk(500))
        {
            foreach (var pair in await checkout.ReadConfirmedOrderCountsAsync(batch, cancellationToken))
                counts[pair.Key] = pair.Value;
        }
        return items.Select(item =>
        {
            var count = counts.GetValueOrDefault(item.Id);
            return item with
            {
                ConfirmedOrders = count?.ConfirmedOrders ?? 0,
                PurchasedBoutiques = count?.PurchasedBoutiques ?? [],
            };
        }).ToArray();
    }

    public Task<bool> RevokeAsync(string sellerId, Guid id, CancellationToken cancellationToken) =>
        store.RevokeAsync(sellerId, id, cancellationToken);

    public Task<bool> RecordPageLoadAsync(ShareLinkViewRequest input, CancellationToken cancellationToken) =>
        store.RecordPageLoadAsync(input.Code, input.Slug, input.VariantId, cancellationToken);

    public async Task<CampaignResolution> ResolveAsync(ShareLinkResolveRequest input,
        CancellationToken cancellationToken) =>
        new(await store.ResolveCampaignAsync(input.Code, input.VariantId, cancellationToken));

    private static bool IsProductSlug(string value) => value.Length is > 0 and <= 120 &&
        value.All(character => char.IsAsciiLetterOrDigit(character) || character == '-') &&
        value[0] != '-' && value[^1] != '-' && !value.Contains("--", StringComparison.Ordinal);
}
