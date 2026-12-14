using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Moda.Fulfillment;

// This is the exact read-only contract expected from Checkout. Fulfillment persists
// only a local projection of these IDs and quantities; Checkout remains authoritative.
public sealed record CheckoutFulfillmentOrder(Guid OrderId, string CustomerId, string Status,
    IReadOnlyList<CheckoutFulfillmentSellerOrder> SellerOrders);
public sealed record CheckoutFulfillmentSellerOrder(Guid SellerOrderId, string SellerId, string SellerName,
    string Status, CheckoutDeliveryDestination? DeliveryAddress, IReadOnlyList<CheckoutFulfillmentOrderItem> Items);
public sealed record CheckoutDeliveryDestination(string Recipient, string Phone, string CountryCode, string City,
    string District, string Neighborhood, string? PostalCode, string AddressLine1, string? AddressLine2,
    string? DeliveryInstructions);
public sealed record CheckoutFulfillmentOrderItem(Guid OrderItemId, int Quantity);

public sealed record ShipmentLineInput(Guid OrderItemId, int Quantity);
public sealed record CreateShipmentInput(string Carrier, string TrackingNumber, IReadOnlyList<ShipmentLineInput> Items);
public sealed record ReturnLineInput(Guid OrderItemId, int Quantity);
public sealed record CreateReturnInput(string Reason, IReadOnlyList<ReturnLineInput> Items);

public sealed record ShipmentItemView(Guid OrderItemId, int Quantity);
public sealed record ShipmentView(Guid ShipmentId, Guid OrderId, Guid SellerOrderId, string SellerId,
    string SellerName, string Carrier, string TrackingNumber, string Status, DateTimeOffset CreatedAt,
    DateTimeOffset? DeliveredAt, IReadOnlyList<ShipmentItemView> Items);
public sealed record OrderShipmentsView(Guid OrderId, IReadOnlyList<ShipmentView> Shipments);
public sealed record ReturnItemView(Guid OrderItemId, Guid SellerOrderId, string SellerId, string SellerName, int Quantity);
public sealed record ReturnRequestView(Guid ReturnRequestId, Guid OrderId, string Status, string Reason,
    DateTimeOffset CreatedAt, IReadOnlyList<ReturnItemView> Items);
public sealed record OrderReturnsView(Guid OrderId, IReadOnlyList<ReturnRequestView> Requests);

public sealed class FulfillmentFailure(int statusCode, string code, string title, string? detail = null)
    : Exception(detail ?? title)
{
    public int StatusCode { get; } = statusCode;
    public string Code { get; } = code;
    public string Title { get; } = title;
    public string? Detail { get; } = detail;
}

public static class FulfillmentProblem
{
    public static IResult From(FulfillmentFailure failure) => Results.Problem(
        statusCode: failure.StatusCode,
        title: failure.Title,
        detail: failure.Detail,
        extensions: new Dictionary<string, object?> { ["code"] = failure.Code });
}

internal static class Fingerprints
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static string ForShipment(string sellerOrderId, string carrier, string trackingNumber,
        IEnumerable<ShipmentLineInput> items)
    {
        var canonical = new
        {
            sellerOrderId,
            carrier = carrier.Trim(),
            trackingNumber = trackingNumber.Trim(),
            items = items.OrderBy(item => item.OrderItemId).Select(item => new { item.OrderItemId, item.Quantity }).ToArray()
        };
        return Hash(canonical);
    }

    public static string ForReturn(string orderId, string reason, IEnumerable<ReturnLineInput> items)
    {
        var canonical = new
        {
            orderId,
            reason = reason.Trim(),
            items = items.OrderBy(item => item.OrderItemId).Select(item => new { item.OrderItemId, item.Quantity }).ToArray()
        };
        return Hash(canonical);
    }

    private static string Hash<T>(T value) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, Json))).ToLowerInvariant();
}
