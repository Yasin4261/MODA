namespace Moda.Promotions;

public sealed record ShareLinkCreateRequest(Guid OfferId, string Channel);
public sealed record ShareLinkView(Guid Id, Guid OfferId, Guid VariantId, string ProductSlug,
    string Channel, string? Code, long ProductPageLoads, DateTimeOffset CreatedAt, DateTimeOffset? RevokedAt,
    long ConfirmedOrders = 0)
{
    public IReadOnlyList<PurchasedBoutiqueConversion> PurchasedBoutiques { get; init; } = [];
}
public sealed record ShareLinkListResponse(IReadOnlyList<ShareLinkView> Items);
public sealed record ShareLinkViewRequest(string Code, string Slug, Guid VariantId);
public sealed record ShareLinkResolveRequest(string Code, Guid VariantId);
public sealed record CampaignResolution(Guid? CampaignId);
public sealed record CampaignConversionQuery(Guid[] CampaignIds);
public sealed record PurchasedBoutiqueConversion(string SellerId, string SellerName, long ConfirmedOrders);
public sealed record CampaignConversionCount(Guid CampaignId, long ConfirmedOrders,
    IReadOnlyList<PurchasedBoutiqueConversion> PurchasedBoutiques);
public sealed record CampaignConversionResponse(IReadOnlyList<CampaignConversionCount> Items);
public sealed record InventoryLookupRequest(Guid[] OfferIds);
public sealed record InventoryOffer(Guid Id, Guid VariantId, string SellerId, string Seller,
    long PriceMinor, int OnHand, int Reserved, int Available, long Version, bool Active, string Currency);
public sealed record InventoryLookupResponse(InventoryOffer[] Offers, Guid[] NotFoundOfferIds);
public sealed record CatalogTargetRequest(Guid[] VariantIds);
public sealed record CatalogShareTarget(Guid VariantId, string ProductSlug);
public sealed record CatalogTargetResponse(CatalogShareTarget[] Items);
public sealed record CheckoutCampaignCountsResponse(CheckoutCampaignConversionCount[] Items);
public sealed record CheckoutCampaignConversionCount(Guid CampaignId, long ConfirmedOrders,
    IReadOnlyList<PurchasedBoutiqueConversion> PurchasedBoutiques);
