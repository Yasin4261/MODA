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
        return await store.CreateAsync(sellerId, offer, target.ProductId, target.ProductSlug, target.CategoryId,
            target.CategoryName, input.Channel, cancellationToken);
    }

    public async Task<ShareLinkListResponse> ReadSellerAsync(string sellerId, string? cursor,
        CancellationToken cancellationToken)
    {
        var page = await store.ReadSellerAsync(sellerId, cursor, cancellationToken);
        var items = page.Items;
        if (items.Count == 0) return new ShareLinkListResponse([], false);
        var fitCounts = await store.ReadFitCountsAsync(items.Select(item => item.Id).ToArray(), cancellationToken);
        var counts = new Dictionary<Guid, CheckoutCampaignConversionCount>();
        foreach (var batch in items.Select(item => item.Id).Chunk(500))
        {
            foreach (var pair in await checkout.ReadConfirmedOrderCountsAsync(batch, cancellationToken))
                counts[pair.Key] = pair.Value;
        }
        return new ShareLinkListResponse(items.Select(item =>
        {
            var count = counts.GetValueOrDefault(item.Id);
            return item with
            {
                ConfirmedOrders = count?.ConfirmedOrders ?? 0,
                SuccessfulCartAdds = count?.SuccessfulCartAdds ?? 0,
                QuotesCreated = count?.QuotesCreated ?? 0,
                PaymentAttemptsStarted = count?.PaymentAttemptsStarted ?? 0,
                PaymentAttemptsFailed = count?.PaymentAttemptsFailed ?? 0,
                PaymentAttemptsCaptured = count?.PaymentAttemptsCaptured ?? 0,
                PurchasedBoutiquesOmitted = count?.PurchasedBoutiquesOmitted ?? 0,
                PurchasedBoutiquesHasMore = count?.PurchasedBoutiquesHasMore ?? false,
                PurchasedBoutiques = count?.PurchasedBoutiques ?? [],
                FitVariants = fitCounts.GetValueOrDefault(item.Id)?.Items ?? [],
                FitVariantsOmitted = fitCounts.GetValueOrDefault(item.Id)?.Omitted ?? 0,
                FitVariantsHasMore = (fitCounts.GetValueOrDefault(item.Id)?.Omitted ?? 0) > 0,
            };
        }).ToArray(), page.HasMore, page.NextCursor);
    }

    public Task<bool> RevokeAsync(string sellerId, Guid id, CancellationToken cancellationToken) =>
        store.RevokeAsync(sellerId, id, cancellationToken);

    public async Task<bool> RecordPageLoadAsync(ShareLinkViewRequest input, CancellationToken cancellationToken)
    {
        var campaign = await store.ReadInteractionTargetAsync(input.Code, input.Slug, input.VariantId, cancellationToken);
        if (campaign is null) return false;
        var offer = await offers.ReadAsync(campaign.OfferId, cancellationToken);
        if (offer is null || !offer.Active || !string.Equals(offer.SellerId, campaign.SellerId, StringComparison.Ordinal))
            return false;
        return await store.RecordPageLoadAsync(input.Code, input.Slug, input.VariantId, cancellationToken);
    }

    public async Task<CampaignResolution> ResolveAsync(ShareLinkResolveRequest input,
        CancellationToken cancellationToken)
    {
        if (input is null || !PromotionStore.IsCampaignCode(input.Code) || input.VariantId == Guid.Empty)
            return new(null);
        var target = await catalog.ReadAsync(input.VariantId, cancellationToken);
        if (target is null) return new(null);
        var campaign = await store.ResolveCampaignAsync(input.Code, input.VariantId, target.ProductId,
            target.ProductSlug, cancellationToken);
        if (campaign is null) return new(null);
        var sourceOffer = await offers.ReadAsync(campaign.OfferId, cancellationToken);
        if (sourceOffer is null || !sourceOffer.Active ||
            !string.Equals(sourceOffer.SellerId, campaign.SellerId, StringComparison.Ordinal)) return new(null);
        return new(campaign.Id);
    }

    public async Task<bool> RecordInteractionAsync(CampaignInteractionRequest input, string kind,
        CancellationToken cancellationToken)
    {
        if (input is null || !PromotionStore.IsCampaignCode(input.Code) ||
            !IsProductSlug(input.Slug) || input.LinkVariantId == Guid.Empty ||
            input.SelectedVariantId == Guid.Empty ||
            kind is not ("size-selection" or "measurement-guide-open")) return false;

        var campaign = await store.ReadInteractionTargetAsync(input.Code, input.Slug, input.LinkVariantId,
            cancellationToken);
        if (campaign is null) return false;
        var offer = await offers.ReadAsync(campaign.OfferId, cancellationToken);
        if (offer is null || !offer.Active || !string.Equals(offer.SellerId, campaign.SellerId, StringComparison.Ordinal))
            return false;
        var target = await catalog.ReadAsync(input.SelectedVariantId, cancellationToken);
        if (target is null || !string.Equals(target.ProductSlug, campaign.ProductSlug, StringComparison.Ordinal))
            return false;
        return await store.RecordInteractionAsync(campaign.Id, kind, target.VariantId, target.VariantLabel,
            cancellationToken);
    }

    private static bool IsProductSlug(string? value) => value is { Length: > 0 and <= 120 } &&
        value.All(character => char.IsAsciiLetterOrDigit(character) || character == '-') &&
        value[0] != '-' && value[^1] != '-' && !value.Contains("--", StringComparison.Ordinal);
}
