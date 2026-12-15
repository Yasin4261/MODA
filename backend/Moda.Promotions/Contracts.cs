namespace Moda.Promotions;

public sealed record ShareLinkCreateRequest(Guid OfferId, string Channel);
public sealed record ShareLinkView(Guid Id, Guid OfferId, Guid VariantId, string ProductSlug,
    string Channel, string? Code, long ProductPageLoads, DateTimeOffset CreatedAt, DateTimeOffset? RevokedAt,
    long ConfirmedOrders = 0, Guid? CategoryId = null, string? CategoryName = null, long SuccessfulCartAdds = 0,
    long QuotesCreated = 0,
    long PaymentAttemptsStarted = 0, long PaymentAttemptsFailed = 0, long PaymentAttemptsCaptured = 0,
    int PurchasedBoutiquesOmitted = 0, bool PurchasedBoutiquesHasMore = false)
{
    public IReadOnlyList<PurchasedBoutiqueConversion> PurchasedBoutiques { get; init; } = [];
    public IReadOnlyList<CampaignFitVariantCount> FitVariants { get; init; } = [];
    public int FitVariantsOmitted { get; init; }
    public bool FitVariantsHasMore { get; init; }
}
public sealed record CampaignFitVariantCount(Guid VariantId, string VariantLabel, long SizeSelections, long MeasurementGuideOpens);
public sealed record CampaignFitVariantReport(IReadOnlyList<CampaignFitVariantCount> Items, int Omitted);
public sealed record ShareLinkListResponse(IReadOnlyList<ShareLinkView> Items, bool HasMore = false, string? NextCursor = null);
public sealed record ShareLinkViewRequest(string Code, string Slug, Guid VariantId);
public sealed record CampaignInteractionRequest(string Code, string Slug, Guid LinkVariantId,
    Guid SelectedVariantId);
public sealed record ShareLinkResolveRequest(string Code, Guid VariantId);
public sealed record CampaignResolution(Guid? CampaignId);
public sealed record CampaignConversionQuery(Guid[] CampaignIds);
public sealed record PurchasedBoutiqueConversion(string SellerId, string SellerName, long ConfirmedOrders);
public sealed record CampaignConversionCount(Guid CampaignId, long ConfirmedOrders,
    long SuccessfulCartAdds, long QuotesCreated, long PaymentAttemptsStarted, long PaymentAttemptsFailed,
    long PaymentAttemptsCaptured,
    IReadOnlyList<PurchasedBoutiqueConversion> PurchasedBoutiques);
public sealed record CampaignConversionResponse(IReadOnlyList<CampaignConversionCount> Items);
public sealed record InventoryLookupRequest(Guid[] OfferIds);
public sealed record InventoryOffer(Guid Id, Guid VariantId, string SellerId, string Seller,
    long PriceMinor, int OnHand, int Reserved, int Available, long Version, bool Active, string Currency);
public sealed record InventoryLookupResponse(InventoryOffer[] Offers, Guid[] NotFoundOfferIds);
public sealed record CatalogTargetRequest(Guid[] VariantIds);
public sealed record CatalogShareTarget(Guid VariantId, Guid ProductId, string ProductSlug, Guid CategoryId, string CategoryName, string VariantLabel);
public sealed record CatalogTargetResponse(CatalogShareTarget[] Items);
public sealed record CheckoutCampaignCountsResponse(CheckoutCampaignConversionCount[] Items);
public sealed record CheckoutCampaignConversionCount(Guid CampaignId, long ConfirmedOrders,
    long SuccessfulCartAdds, long QuotesCreated, long PaymentAttemptsStarted, long PaymentAttemptsFailed,
    long PaymentAttemptsCaptured,
    IReadOnlyList<PurchasedBoutiqueConversion> PurchasedBoutiques, int PurchasedBoutiquesOmitted = 0,
    bool PurchasedBoutiquesHasMore = false);
