namespace Moda.Fulfillment;

public sealed class FulfillmentApplication(
    ICheckoutOrderReader checkout,
    IFulfillmentStore store,
    ILogger<FulfillmentApplication> logger)
{
    public async Task<ShipmentView> CreateShipmentAsync(string sellerId, Guid orderId, Guid sellerOrderId,
        string? idempotencyKey, CreateShipmentInput? input, string? correlationId,
        CancellationToken cancellationToken)
    {
        var action = "shipment-created";
        Guid? auditOrderId = orderId;
        try
        {
            RequireSeller(sellerId);
            RequireIdempotencyKey(idempotencyKey);
            if (sellerOrderId == Guid.Empty)
                throw Invalid("invalid_seller_order_id", "A seller-order ID is required.");
            var normalized = ValidateShipmentInput(input);
            // Restrict the internal snapshot to the authenticated seller before it crosses the service boundary.
            var source = await RequireConfirmedOrderAsync(orderId, correlationId, cancellationToken, sellerId);
            auditOrderId = source.OrderId;
            var sellerOrder = RequireSellerOrder(source, sellerOrderId);
            if (!string.Equals(sellerOrder.SellerId, sellerId, StringComparison.Ordinal))
                throw new FulfillmentFailure(404, "seller_order_not_found", "The seller order was not found.");
            if (sellerOrder.Status != "confirmed")
                throw new FulfillmentFailure(409, "seller_order_not_fulfillable", "Only a confirmed seller order can be shipped.");
            var sellerItems = sellerOrder.Items.Select(item => item.OrderItemId).ToHashSet();
            if (normalized.Items.Any(item => !sellerItems.Contains(item.OrderItemId)))
                throw Invalid("invalid_shipment_item", "Every shipment line must belong to this seller order.");

            var fingerprint = Fingerprints.ForShipment(sellerOrderId.ToString("D"), normalized.Carrier,
                normalized.TrackingNumber, normalized.Items);
            return await store.CreateShipmentAsync(source, sellerOrder, sellerId, idempotencyKey!, fingerprint,
                normalized, correlationId, cancellationToken);
        }
        catch (FulfillmentFailure failure)
        {
            await TryAuditAsync(new("seller", sellerId, action, auditOrderId, sellerOrderId, null,
                AuditOutcome(failure), failure.Code, correlationId), cancellationToken);
            throw;
        }
    }

    public async Task<ShipmentView> MarkDeliveredAsync(string sellerId, Guid orderId, Guid sellerOrderId,
        Guid shipmentId, string? correlationId, CancellationToken cancellationToken)
    {
        const string action = "shipment-marked-delivered";
        Guid? auditOrderId = orderId;
        try
        {
            RequireSeller(sellerId);
            if (sellerOrderId == Guid.Empty || shipmentId == Guid.Empty)
                throw Invalid("invalid_shipment_id", "A seller-order and shipment ID are required.");
            var source = await RequireConfirmedOrderAsync(orderId, correlationId, cancellationToken, sellerId);
            auditOrderId = source.OrderId;
            var sellerOrder = RequireSellerOrder(source, sellerOrderId);
            if (!string.Equals(sellerOrder.SellerId, sellerId, StringComparison.Ordinal))
                throw new FulfillmentFailure(404, "seller_order_not_found", "The seller order was not found.");
            if (sellerOrder.Status != "confirmed")
                throw new FulfillmentFailure(409, "seller_order_not_fulfillable", "Only a confirmed seller order can be marked delivered.");
            return await store.MarkDeliveredAsync(source, sellerOrder, sellerId, shipmentId,
                correlationId, cancellationToken);
        }
        catch (FulfillmentFailure failure)
        {
            await TryAuditAsync(new("seller", sellerId, action, auditOrderId, sellerOrderId, shipmentId,
                AuditOutcome(failure), failure.Code, correlationId), cancellationToken);
            throw;
        }
    }

    public async Task<OrderShipmentsView> GetCustomerShipmentsAsync(string customerId, Guid orderId,
        string? correlationId, CancellationToken cancellationToken)
    {
        RequireCustomer(customerId);
        if (orderId == Guid.Empty) throw Invalid("invalid_order_id", "An order ID is required.");
        var source = await RequireConfirmedOrderAsync(orderId, correlationId, cancellationToken);
        if (!string.Equals(source.CustomerId, customerId, StringComparison.Ordinal))
            throw new FulfillmentFailure(404, "order_not_found", "The order was not found.");
        return await store.GetShipmentsAsync(orderId, cancellationToken);
    }

    public async Task<OrderShipmentsView> GetSellerShipmentsAsync(string sellerId, Guid orderId,
        Guid sellerOrderId, string? correlationId, CancellationToken cancellationToken)
    {
        RequireSeller(sellerId);
        if (orderId == Guid.Empty || sellerOrderId == Guid.Empty)
            throw Invalid("invalid_seller_order_id", "An order and seller-order ID are required.");
        var source = await RequireConfirmedOrderAsync(orderId, correlationId, cancellationToken, sellerId);
        var sellerOrder = RequireSellerOrder(source, sellerOrderId);
        if (!string.Equals(sellerOrder.SellerId, sellerId, StringComparison.Ordinal))
            throw new FulfillmentFailure(403, "seller_order_forbidden", "This seller order belongs to another boutique.");
        return new(orderId, await store.GetSellerShipmentsAsync(orderId, sellerOrderId, sellerId, cancellationToken));
    }

    public async Task<bool> HasReturnRequestAsync(Guid orderId, CancellationToken cancellationToken)
    {
        if (orderId == Guid.Empty) throw Invalid("invalid_order_id", "An order ID is required.");
        var source = await checkout.GetOrderAsync(orderId, string.Empty, cancellationToken);
        if (source is null)
            throw new FulfillmentFailure(404, "order_not_found", "The order was not found in Checkout.");
        ValidateSource(source, orderId);
        if (source.Status != "confirmed")
            throw new FulfillmentFailure(409, "order_not_fulfillable", "Only a confirmed order can be checked for return requests.");
        return await store.HasReturnRequestAsync(orderId, cancellationToken);
    }

    public async Task<ReturnRequestView> RequestReturnAsync(string customerId, Guid orderId,
        string? idempotencyKey, CreateReturnInput? input, string? correlationId,
        CancellationToken cancellationToken)
    {
        const string action = "return-requested";
        try
        {
            RequireCustomer(customerId);
            RequireIdempotencyKey(idempotencyKey);
            if (orderId == Guid.Empty) throw Invalid("invalid_order_id", "An order ID is required.");
            var normalized = ValidateReturnInput(input);
            var source = await RequireConfirmedOrderAsync(orderId, correlationId, cancellationToken);
            if (!string.Equals(source.CustomerId, customerId, StringComparison.Ordinal))
                throw new FulfillmentFailure(404, "order_not_found", "The order was not found.");
            var knownLines = source.SellerOrders.SelectMany(order => order.Items.Select(item => item.OrderItemId)).ToHashSet();
            if (normalized.Items.Any(item => !knownLines.Contains(item.OrderItemId)))
                throw Invalid("invalid_return_item", "Every return line must belong to this customer order.");
            var fingerprint = Fingerprints.ForReturn(orderId.ToString("D"), normalized.Reason, normalized.Items);
            return await store.CreateReturnRequestAsync(source, customerId, idempotencyKey!, fingerprint,
                normalized, correlationId, cancellationToken);
        }
        catch (FulfillmentFailure failure)
        {
            await TryAuditAsync(new("customer", customerId, action, orderId, null, null,
                AuditOutcome(failure), failure.Code, correlationId), cancellationToken);
            throw;
        }
    }

    public async Task<OrderReturnsView> GetCustomerReturnRequestsAsync(string customerId, Guid orderId,
        string? correlationId, CancellationToken cancellationToken)
    {
        RequireCustomer(customerId);
        if (orderId == Guid.Empty) throw Invalid("invalid_order_id", "An order ID is required.");
        var source = await RequireConfirmedOrderAsync(orderId, correlationId, cancellationToken);
        if (!string.Equals(source.CustomerId, customerId, StringComparison.Ordinal))
            throw new FulfillmentFailure(404, "order_not_found", "The order was not found.");
        return new(orderId, await store.GetReturnRequestsAsync(orderId, cancellationToken));
    }

    public const string AdminReturnQueueCapability = "fulfillment.returns.read";
    public const string SyntheticReturnReview = "synthetic_return_review";
    public const string InvalidCaseContext = "invalid_case_context";
    public const string InvalidReasonCode = "invalid_reason_code";
    public const string InvalidPagination = "invalid_pagination";
    public const string MissingRequestMarker = "missing_request_marker";
    public const string DeniedRoleOrGrant = "denied_role_or_grant";
    public const int DefaultAdminReturnQueueLimit = 25;
    public const int MaximumAdminReturnQueueLimit = 50;

    public async Task<AdminReturnQueuePage> ReadSyntheticReturnQueueAsync(int requestedLimit, string? cursorText,
        bool validQuery, AdminReturnQueueRequestContext context, CancellationToken cancellationToken)
    {
        var denial = !context.RequestMarkerPresent
            ? MissingRequestMarker
            : !IsValidAdminContext(context, requireAdminRole: true)
                ? DeniedRoleOrGrant
                : !IsValidCaseReference(context.CaseReference)
                    ? InvalidCaseContext
                    : !string.Equals(context.ReasonCode, SyntheticReturnReview, StringComparison.Ordinal)
                        ? InvalidReasonCode
                        : !validQuery || requestedLimit is < 1 or > MaximumAdminReturnQueueLimit ||
                          !AdminReturnQueueCursorCodec.TryDecode(cursorText, out _)
                            ? InvalidPagination
                            : null;

        if (denial is not null)
        {
            await store.RecordAdminReturnQueueAuditAsync(ToAdminAuditContext(context, denial), "denied", 0,
                cancellationToken);
            var status = denial is MissingRequestMarker or DeniedRoleOrGrant ? 403 : 400;
            throw new FulfillmentFailure(status, denial, "The return queue read request is invalid or unauthorized.");
        }

        AdminReturnRequestCursor? cursor = null;
        if (!AdminReturnQueueCursorCodec.TryDecode(cursorText, out cursor))
            throw new InvalidOperationException("Validated return queue cursor could not be decoded.");
        return await store.ReadSyntheticReturnRequestsAsync(requestedLimit, cursor,
            ToAdminAuditContext(context, SyntheticReturnReview), cancellationToken);
    }

    public Task RecordAdminReturnQueueDeniedReadAsync(AdminReturnQueueRequestContext context,
        CancellationToken cancellationToken)
    {
        var reason = !context.RequestMarkerPresent
            ? MissingRequestMarker
            : !IsValidAdminContext(context, requireAdminRole: false)
                ? DeniedRoleOrGrant
                : IsDeniedReasonCode(context.ReasonCode) ? context.ReasonCode! : InvalidReasonCode;
        return store.RecordAdminReturnQueueAuditAsync(ToAdminAuditContext(context, reason), "denied", 0,
            cancellationToken);
    }

    private static bool IsValidAdminContext(AdminReturnQueueRequestContext context, bool requireAdminRole)
    {
        var actorValid = context.ActorId is { Length: > 0 and <= 450 } && !context.ActorId.Any(char.IsControl);
        var roleValid = context.ActorType is "admin" or "seller" or "customer" or "other";
        return actorValid && roleValid && context.Capability == AdminReturnQueueCapability &&
            (!requireAdminRole || context.ActorType == "admin");
    }

    private static bool IsValidCaseReference(string? value) =>
        value is { Length: >= 3 and <= 64 } &&
        IsAsciiAlphaNumeric(value[0]) && IsAsciiAlphaNumeric(value[^1]) &&
        value.All(character => IsAsciiAlphaNumeric(character) || character is '-' or '_' or '.');

    private static bool IsAsciiAlphaNumeric(char value) =>
        value is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9';

    private static bool IsDeniedReasonCode(string? value) => value is InvalidCaseContext or InvalidReasonCode or
        InvalidPagination or MissingRequestMarker or DeniedRoleOrGrant;

    private static FulfillmentAdminAuditContext ToAdminAuditContext(AdminReturnQueueRequestContext context,
        string reasonCode)
    {
        var actorId = context.ActorId is { Length: > 0 and <= 450 } && !context.ActorId.Any(char.IsControl)
            ? context.ActorId
            : "unknown";
        var actorType = context.ActorType is "admin" or "seller" or "customer" or "other"
            ? context.ActorType
            : "other";
        var caseReference = IsValidCaseReference(context.CaseReference) ? context.CaseReference! : "missing-case";
        var correlationId = context.CorrelationId is { Length: > 0 and <= 128 } &&
            !context.CorrelationId.Any(char.IsControl)
            ? context.CorrelationId
            : Guid.NewGuid().ToString("N");
        return new(actorId, actorType, caseReference, reasonCode, correlationId);
    }

    private async Task<CheckoutFulfillmentOrder> RequireConfirmedOrderAsync(Guid orderId,
        string? correlationId, CancellationToken cancellationToken, string? sellerId = null)
    {
        var source = await checkout.GetOrderAsync(orderId, correlationId ?? string.Empty, cancellationToken, sellerId);
        if (source is null) throw new FulfillmentFailure(404, "order_not_found", "The order was not found.");
        ValidateSource(source, orderId);
        if (source.Status != "confirmed")
            throw new FulfillmentFailure(409, "order_not_fulfillable", "Only a confirmed order can be shipped or returned.");
        return source;
    }

    private static CheckoutFulfillmentSellerOrder RequireSellerOrder(CheckoutFulfillmentOrder source, Guid sellerOrderId) =>
        source.SellerOrders.SingleOrDefault(order => order.SellerOrderId == sellerOrderId)
        ?? throw new FulfillmentFailure(404, "seller_order_not_found", "The seller order was not found.");

    private static void ValidateSource(CheckoutFulfillmentOrder source, Guid expectedOrderId)
    {
        if (source.OrderId != expectedOrderId || string.IsNullOrWhiteSpace(source.CustomerId) ||
            source.SellerOrders is null || source.SellerOrders.Count == 0 || source.SellerOrders.Count > 100 ||
            source.SellerOrders.Any(order => order.SellerOrderId == Guid.Empty || string.IsNullOrWhiteSpace(order.SellerId) ||
                order.Items is null || order.Items.Count == 0 || order.Items.Count > 100 ||
                order.Items.Any(item => item.OrderItemId == Guid.Empty || item.Quantity <= 0)) ||
            source.SellerOrders.Select(order => order.SellerOrderId).Distinct().Count() != source.SellerOrders.Count ||
            source.SellerOrders.SelectMany(order => order.Items).Select(item => item.OrderItemId).Distinct().Count() !=
                source.SellerOrders.Sum(order => order.Items.Count))
            throw new FulfillmentFailure(503, "checkout_contract_invalid", "Checkout returned an invalid fulfillment snapshot.");
    }

    private static CreateShipmentInput ValidateShipmentInput(CreateShipmentInput? input)
    {
        if (input is null || string.IsNullOrWhiteSpace(input.Carrier) || input.Carrier.Trim().Length > 80 ||
            string.IsNullOrWhiteSpace(input.TrackingNumber) || input.TrackingNumber.Trim().Length > 128 ||
            input.Carrier.Any(char.IsControl) || input.TrackingNumber.Any(char.IsControl) ||
            input.Items is null || input.Items.Count == 0 || input.Items.Count > 100 ||
            input.Items.Any(item => item.OrderItemId == Guid.Empty || item.Quantity <= 0) ||
            input.Items.Select(item => item.OrderItemId).Distinct().Count() != input.Items.Count)
            throw Invalid("invalid_shipment", "Provide a carrier, tracking number, and distinct positive order-item quantities.");
        return input with { Carrier = input.Carrier.Trim(), TrackingNumber = input.TrackingNumber.Trim(),
            Items = input.Items.OrderBy(item => item.OrderItemId).ToArray() };
    }

    private static CreateReturnInput ValidateReturnInput(CreateReturnInput? input)
    {
        if (input is null || string.IsNullOrWhiteSpace(input.Reason) || input.Reason.Trim().Length > 500 ||
            input.Reason.Any(char.IsControl) || input.Items is null || input.Items.Count == 0 || input.Items.Count > 100 ||
            input.Items.Any(item => item.OrderItemId == Guid.Empty || item.Quantity <= 0) ||
            input.Items.Select(item => item.OrderItemId).Distinct().Count() != input.Items.Count)
            throw Invalid("invalid_return_request", "Provide a reason and distinct positive quantities for returned order items.");
        return input with { Reason = input.Reason.Trim(), Items = input.Items.OrderBy(item => item.OrderItemId).ToArray() };
    }

    private static void RequireSeller(string sellerId)
    {
        if (string.IsNullOrWhiteSpace(sellerId) || sellerId.Length > 128 || sellerId.Any(char.IsControl))
            throw new FulfillmentFailure(401, "seller_session_required", "A validated seller session is required.");
    }

    private static void RequireCustomer(string customerId)
    {
        if (string.IsNullOrWhiteSpace(customerId) || customerId.Length > 450 || customerId.Any(char.IsControl))
            throw new FulfillmentFailure(401, "customer_session_required", "A validated customer session is required.");
    }

    private static void RequireIdempotencyKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key) || key.Length > 128 || key.Trim() != key || key.Any(char.IsControl))
            throw Invalid("invalid_idempotency_key", "Provide an Idempotency-Key with 1 to 128 printable characters.");
    }

    private async Task TryAuditAsync(FulfillmentAudit audit, CancellationToken cancellationToken)
    {
        try { await store.RecordAuditAsync(audit, cancellationToken); }
        catch (Exception exception)
        {
            logger.LogError("Failed to persist fulfillment audit outcome {Outcome} for {Action} ({ExceptionType}).",
                audit.Outcome, audit.Action, exception.GetType().Name);
        }
    }

    private static string AuditOutcome(FulfillmentFailure failure) =>
        failure.StatusCode is 401 or 403 or 404 ? "denied" : "conflict";

    private static FulfillmentFailure Invalid(string code, string title) =>
        new(400, code, title);
}
