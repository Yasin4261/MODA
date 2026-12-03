using System.Text.Json.Serialization;

namespace Moda.Checkout;

public sealed record CartLineRow(Guid Id, Guid OfferId, int Quantity, long Version);
public sealed record CartSnapshot(Guid Id, long Version, Guid? LockedOrderId, IReadOnlyList<CartLineRow> Lines);
public sealed record CartLineView(Guid Id, Guid OfferId, int Quantity, long Version,
    string? ProductName, string? VariantLabel, string? SellerId, string? SellerName,
    long? UnitPriceMinor, string? Currency, int Available);
public sealed record CartView(Guid Id, long Version, IReadOnlyList<CartLineView> Lines);
public sealed record QuantityInput(int Quantity);
public sealed record QuoteRequest(long CartVersion);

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

public sealed record QuoteLine(Guid OfferId, Guid VariantId, string SellerId, string SellerName,
    string ProductName, string VariantLabel, int Quantity, long UnitPriceMinor, string Currency,
    long LineSubtotalMinor);
public sealed record QuoteSellerGroup(string SellerId, string SellerName, long MerchandiseSubtotalMinor,
    IReadOnlyList<QuoteLine> Lines);
public sealed record QuoteView(Guid QuoteId, long CartVersion, DateTimeOffset IssuedAt, DateTimeOffset ExpiresAt,
    string Currency, long MerchandiseSubtotalMinor, IReadOnlyList<QuoteSellerGroup> SellerGroups);

public sealed record OrderLineView(Guid OrderItemId, Guid OfferId, Guid VariantId, string ProductName,
    string VariantLabel, int Quantity, long UnitPriceMinor, string Currency, long LineSubtotalMinor);
public sealed record SellerOrderView(Guid SellerOrderId, string SellerId, string SellerName, string Status,
    long MerchandiseSubtotalMinor, IReadOnlyList<OrderLineView> Lines);
public sealed record OrderView(Guid OrderId, string Status, string Currency, long MerchandiseSubtotalMinor,
    DateTimeOffset? ReservationExpiresAt, string? FailureCode, IReadOnlyList<SellerOrderView> SellerOrders);
public sealed record OrderAccepted(OrderView Order, bool Replayed);

public sealed record QuoteToCreate(Guid Id, string CustomerId, Guid CartId, long CartVersion,
    long MerchandiseSubtotalMinor, int TtlSeconds, IReadOnlyList<QuoteLine> Lines);
public sealed record QuoteCreated(Guid Id, long CartVersion, DateTimeOffset IssuedAt, DateTimeOffset ExpiresAt,
    long MerchandiseSubtotalMinor, IReadOnlyList<QuoteLine> Lines);
public sealed record PendingReservationWork(Guid OrderId, string CustomerId, Guid CartId,
    ReservationCommand Command, int AttemptCount);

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

public sealed record CheckoutOptions(int QuoteTtlSeconds, int WorkerPollMilliseconds, int WorkerLeaseSeconds)
{
    public static CheckoutOptions From(IConfiguration configuration)
    {
        var quoteTtl = Read(configuration["QuoteTtlSeconds"], 300, 30, 3600, "QuoteTtlSeconds");
        var poll = Read(configuration["WorkerPollMilliseconds"], 500, 100, 10000, "WorkerPollMilliseconds");
        var lease = Read(configuration["WorkerLeaseSeconds"], 30, 5, 300, "WorkerLeaseSeconds");
        return new(quoteTtl, poll, lease);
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
