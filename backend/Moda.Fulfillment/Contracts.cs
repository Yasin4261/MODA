using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Moda.Fulfillment;

// This is the exact read-only contract expected from Checkout. Fulfillment persists
// only a local projection of these IDs and quantities; Checkout remains authoritative.
public sealed record CheckoutFulfillmentOrder(Guid OrderId, string CustomerId, string Status, bool IsSynthetic,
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
public sealed record AdminReturnQueueRequestContext(bool RequestMarkerPresent, string? ActorId, string? ActorType,
    string? Capability, string? CaseReference, string? ReasonCode, string? CorrelationId);
public sealed record FulfillmentAdminAuditContext(string ActorId, string ActorType,
    string CaseReference, string ReasonCode, string CorrelationId);
public sealed record AdminReturnRequestCursor(DateTimeOffset CreatedAt, Guid ReturnRequestId);
public sealed record AdminReturnQueueItem(Guid ReturnRequestId, Guid OrderId, DateTimeOffset CreatedAt,
    string Status, string Reason, IReadOnlyList<ReturnItemView> Items);
public sealed record AdminReturnQueuePage(IReadOnlyList<AdminReturnQueueItem> Items, string? NextCursor, int Limit);
public sealed record FulfillmentOrderTimelineLine(Guid OrderItemId, Guid SellerOrderId, string SellerId, int Quantity);
public sealed record FulfillmentOrderTimelineShipment(Guid ShipmentId, Guid SellerOrderId, string SellerId,
    string Status, DateTimeOffset CreatedAt, DateTimeOffset? DeliveredAt,
    IReadOnlyList<FulfillmentOrderTimelineLine> Items);
public sealed record FulfillmentOrderTimelineReturn(Guid ReturnRequestId, string Status, DateTimeOffset CreatedAt,
    IReadOnlyList<FulfillmentOrderTimelineLine> Items);
public sealed record FulfillmentOrderTimeline(IReadOnlyList<FulfillmentOrderTimelineShipment> Shipments,
    IReadOnlyList<FulfillmentOrderTimelineReturn> Returns);
public sealed record AdminOrderTimelineRequestContext(bool RequestMarkerPresent, string? ActorId,
    string? ActorType, string? Capability, string? CaseReference, string? ReasonCode, string? CorrelationId,
    bool CheckoutVerifiedSynthetic);
public sealed record AdminOrderTimelineAuditContext(string ActorId, string ActorType, Guid OrderId,
    string CaseReference, string ReasonCode, string CorrelationId);

internal static class AdminReturnQueueCursorCodec
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static bool TryDecode(string? value, out AdminReturnRequestCursor? cursor)
    {
        cursor = null;
        if (value is null) return true;
        if (value.Length is 0 or > 512) return false;
        try
        {
            var base64 = value.Replace('-', '+').Replace('_', '/');
            base64 += new string('=', (4 - base64.Length % 4) % 4);
            cursor = JsonSerializer.Deserialize<AdminReturnRequestCursor>(Convert.FromBase64String(base64), Json);
            if (cursor is null || cursor.CreatedAt == default || cursor.ReturnRequestId == Guid.Empty)
            {
                cursor = null;
                return false;
            }
            return true;
        }
        catch (Exception exception) when (exception is FormatException or JsonException)
        {
            cursor = null;
            return false;
        }
    }

    public static string Encode(AdminReturnRequestCursor cursor)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(cursor, Json);
        return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }
}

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
