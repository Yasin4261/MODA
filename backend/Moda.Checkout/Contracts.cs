using System.Text.Json.Serialization;

namespace Moda.Checkout;

public sealed record CartLineRow(Guid Id, Guid OfferId, int Quantity, long Version);
public sealed record CartSnapshot(Guid Id, long Version, Guid? LockedOrderId, Guid? CampaignId,
    bool CampaignCaptureClosed, IReadOnlyList<CartLineRow> Lines);
public sealed record CartLineView(Guid Id, Guid OfferId, int Quantity, long Version,
    string? ProductName, string? VariantLabel, string? SellerId, string? SellerName,
    long? UnitPriceMinor, string? Currency, int Available);
public sealed record CartView(Guid Id, long Version, IReadOnlyList<CartLineView> Lines);
public sealed record QuantityInput(int Quantity, string? CampaignCode = null);
public sealed record CampaignValidationRequest(string Code, Guid VariantId);
public sealed record CampaignValidationResponse(Guid? CampaignId);
public sealed record CampaignConversionQuery(Guid[] CampaignIds);
public sealed record CampaignPurchasedBoutiqueCount(string SellerId, string SellerName, long ConfirmedOrders);
public sealed record CampaignConversionCount(Guid CampaignId, long ConfirmedOrders,
    long SuccessfulCartAdds, long QuotesCreated, long PaymentAttemptsStarted, long PaymentAttemptsFailed,
    long PaymentAttemptsCaptured,
    IReadOnlyList<CampaignPurchasedBoutiqueCount> PurchasedBoutiques,
    int PurchasedBoutiquesOmitted = 0, bool PurchasedBoutiquesHasMore = false);
public sealed record CampaignConversionResponse(IReadOnlyList<CampaignConversionCount> Items);
public sealed record QuoteRequest(long CartVersion, Guid AddressId);
public sealed record CampaignInteractionMetrics(long SuccessfulCartAdds, long QuotesCreated,
    long PaymentAttemptsStarted, long PaymentAttemptsFailed, long PaymentAttemptsCaptured);

public sealed record VariantText(Guid VariantId, string ProductName, string VariantLabel);
public sealed record CatalogVariantResponse(VariantText[] Items);

public sealed record InventoryOffer(Guid Id, Guid VariantId, string SellerId, string Seller,
    long PriceMinor, int OnHand, int Reserved, int Available, long Version, bool Active, string Currency);
public sealed record OfferLookupResponse(InventoryOffer[] Offers, Guid[] NotFoundOfferIds);
public sealed record OfferLookupRequest(Guid[] OfferIds);
public sealed record SellerIdsRequest(string[] Ids);
public sealed record SellerIdsResponse(string[] Ids);

public sealed record ReservationLineRequest(Guid OrderItemId, Guid OfferId, int Quantity,
    long ExpectedUnitPriceMinor, string Currency);
public sealed record ReservationCommand(Guid OrderId, ReservationLineRequest[] Lines);
public sealed record ReservationLineResult(Guid OrderItemId, Guid OfferId, string SellerId, string Seller,
    int Quantity, long UnitPriceMinor, string Currency, string Status);
public sealed record ReservationResult(Guid ReservationId, Guid OrderId, string Status, string? Code,
    DateTimeOffset? ExpiresAt, ReservationLineResult[] Lines);
public sealed record ConsumeReservationCommand(string EventId);

public sealed record PaymentSellerSplit(Guid SellerOrderId, string SellerId, long AmountMinor);
public sealed record CreatePaymentAttemptRequest(Guid OrderId, string CustomerId, string IdempotencyKey,
    long AmountMinor, string Currency, DateTimeOffset ExpiresAt, PaymentSellerSplit[] SellerSplits,
    long NonSellerAmountMinor = 0);
public sealed record PaymentSellerSplitView(Guid SellerOrderId, string SellerId, long GrossAmountMinor,
    long CommissionAmountMinor, long SellerAmountMinor);
public sealed record PaymentAttemptView(Guid AttemptId, Guid OrderId, string Status, long AmountMinor,
    long NonSellerAmountMinor, string Currency, string Provider, DateTimeOffset ExpiresAt,
    PaymentSellerSplitView[] SellerSplits);
public sealed record SimulatedPaymentResult(Guid AttemptId, string Status, string EventId);
public sealed record CapturePaymentCommand(Guid AttemptId, string EventId, long AmountMinor, string Currency);

public sealed record QuoteLine(Guid OfferId, Guid VariantId, string SellerId, string SellerName,
    string ProductName, string VariantLabel, int Quantity, long UnitPriceMinor, string Currency,
    long LineSubtotalMinor);
public sealed record QuoteSellerGroup(string SellerId, string SellerName, long MerchandiseSubtotalMinor,
    long DeliveryFeeMinor, long TotalMinor, IReadOnlyList<QuoteLine> Lines);
public sealed record DeliveryAddressSnapshot(Guid AddressId, long AddressVersion, string Recipient, string Phone,
    string CountryCode, string City, string District, string Neighborhood, string? PostalCode,
    string AddressLine1, string? AddressLine2, string? DeliveryInstructions);
public sealed record DeliveryDestinationSnapshot(string Recipient, string Phone, string CountryCode, string City,
    string District, string Neighborhood, string? PostalCode, string AddressLine1, string? AddressLine2,
    string? DeliveryInstructions);
public sealed record QuoteView(Guid QuoteId, long CartVersion, DateTimeOffset IssuedAt, DateTimeOffset ExpiresAt,
    string Currency, long MerchandiseSubtotalMinor, long DeliverySubtotalMinor, long PayableTotalMinor,
    bool SyntheticPricing, DeliveryAddressSnapshot DeliveryAddress, IReadOnlyList<QuoteSellerGroup> SellerGroups);

public sealed record OrderLineView(Guid OrderItemId, Guid OfferId, Guid VariantId, string ProductName,
    string VariantLabel, int Quantity, long UnitPriceMinor, string Currency, long LineSubtotalMinor);
public sealed record SellerOrderView(Guid SellerOrderId, string SellerId, string SellerName, string Status,
    long MerchandiseSubtotalMinor, long DeliveryFeeMinor, long TotalMinor, IReadOnlyList<OrderLineView> Lines);
public sealed record OrderView(Guid OrderId, string Status, string Currency, long MerchandiseSubtotalMinor,
    long DeliverySubtotalMinor, long PayableTotalMinor, bool SyntheticPricing, DeliveryAddressSnapshot? DeliveryAddress,
    DateTimeOffset? ReservationExpiresAt, string? FailureCode, IReadOnlyList<SellerOrderView> SellerOrders);
public sealed record CheckoutFulfillmentOrder(Guid OrderId, string CustomerId, string Status, bool IsSynthetic,
    IReadOnlyList<CheckoutFulfillmentSellerOrder> SellerOrders);
public sealed record CheckoutFulfillmentSellerOrder(Guid SellerOrderId, string SellerId, string SellerName,
    string Status, DeliveryDestinationSnapshot? DeliveryAddress, IReadOnlyList<CheckoutFulfillmentOrderItem> Items);
public sealed record CheckoutFulfillmentOrderItem(Guid OrderItemId, int Quantity);
public sealed record SellerOrderHistoryView(Guid OrderId, Guid SellerOrderId, string SellerId, string SellerName,
    string Status, long MerchandiseSubtotalMinor, DeliveryDestinationSnapshot? DeliveryAddress,
    IReadOnlyList<OrderLineView> Lines);
public sealed record OrderAccepted(OrderView Order, bool Replayed);

public sealed record QuoteToCreate(Guid Id, string CustomerId, Guid CartId, long CartVersion,
    long MerchandiseSubtotalMinor, long DeliverySubtotalMinor, long PayableTotalMinor,
    DeliveryAddressSnapshot DeliveryAddress, long TestDeliveryFeeMinor, bool SyntheticPricing, int TtlSeconds,
    IReadOnlyList<QuoteLine> Lines, string IdempotencyKey, string RequestFingerprint);
public sealed record QuoteCreated(Guid Id, long CartVersion, DateTimeOffset IssuedAt, DateTimeOffset ExpiresAt,
    long MerchandiseSubtotalMinor, long DeliverySubtotalMinor, long PayableTotalMinor,
    DeliveryAddressSnapshot DeliveryAddress, long TestDeliveryFeeMinor, bool SyntheticPricing,
    IReadOnlyList<QuoteLine> Lines);
public readonly record struct QuoteShippingSnapshot(Guid AddressId, long AddressVersion, long TestDeliveryFeeMinor);
public readonly record struct OrderIdempotencyResult(Guid OrderId, string Fingerprint);
public sealed record PendingReservationWork(Guid OrderId, string CustomerId, Guid CartId,
    ReservationCommand Command, int AttemptCount, string? TraceParent = null);

public sealed record CheckoutOrderStatusEvent(long EventId, string? PreviousStatus, string Status,
    DateTimeOffset OccurredAt, bool IsBaseline);
public sealed record CheckoutSyntheticOrderTimeline(Guid OrderId, string Status, string Currency,
    long PayableTotalMinor, DateTimeOffset CreatedAt, bool IsSynthetic,
    IReadOnlyList<CheckoutOrderStatusEvent> StatusEvents);
public sealed record AdminOrderTimelineRequestContext(bool RequestMarkerPresent, string? ActorId,
    string? ActorType, string? Capability, string? CaseReference, string? ReasonCode, string? CorrelationId);
public sealed record AdminOrderTimelineAuditContext(string ActorId, string ActorType, Guid OrderId,
    string CaseReference, string ReasonCode, string CorrelationId);

public sealed class CheckoutFailure(int statusCode, string code, string title, string? detail = null)
    : Exception(detail ?? title)
{
    public int StatusCode { get; } = statusCode;
    public string Code { get; } = code;
    public string Title { get; } = title;
    public string? Detail { get; } = detail;
}

public static class CheckoutProblem
{
    public static IResult From(CheckoutFailure failure) => Results.Problem(
        statusCode: failure.StatusCode,
        title: failure.Title,
        detail: failure.Detail,
        extensions: new Dictionary<string, object?> { ["code"] = failure.Code });
}

public sealed record CheckoutOptions(int QuoteTtlSeconds, int WorkerPollMilliseconds, int WorkerLeaseSeconds,
    bool PaymentSimulatorEnabled, bool SyntheticShippingEnabled, long SyntheticShippingFeeMinor)
{
    public static CheckoutOptions From(IConfiguration configuration)
    {
        var quoteTtl = Read(configuration["QuoteTtlSeconds"], 300, 30, 3600, "QuoteTtlSeconds");
        var poll = Read(configuration["WorkerPollMilliseconds"], 500, 100, 10000, "WorkerPollMilliseconds");
        var lease = Read(configuration["WorkerLeaseSeconds"], 30, 5, 300, "WorkerLeaseSeconds");
        var paymentSimulatorEnabled = bool.TryParse(configuration["PaymentSimulatorEnabled"], out var simulatorEnabled) && simulatorEnabled;
        var shippingEnabled = bool.TryParse(configuration["SyntheticShippingEnabled"], out var enabled) && enabled;
        var shippingFee = long.TryParse(configuration["SyntheticShippingFeeMinor"], out var parsedFee) ? parsedFee : 6000;
        if (shippingFee <= 0 || shippingFee > 1_000_000)
            throw new InvalidOperationException("SyntheticShippingFeeMinor must be between 1 and 1000000 minor units.");
        return new(quoteTtl, poll, lease, paymentSimulatorEnabled, shippingEnabled, shippingFee);
    }

    private static int Read(string? value, int fallback, int minimum, int maximum, string name)
    {
        if (value is null) return fallback;
        if (!int.TryParse(value, out var parsed) || parsed < minimum || parsed > maximum)
            throw new InvalidOperationException($"{name} must be between {minimum} and {maximum}.");
        return parsed;
    }
}

internal static class CheckoutSerialization
{
    public static readonly System.Text.Json.JsonSerializerOptions Web = new(System.Text.Json.JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };
}
