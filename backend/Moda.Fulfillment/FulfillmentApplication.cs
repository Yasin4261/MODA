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
            // Writes synchronize Fulfillment's complete seller-order snapshot from Checkout.
            // The authenticated seller is still checked against the requested seller order below.
            var source = await RequireConfirmedOrderAsync(orderId, correlationId, cancellationToken);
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
            var source = await RequireConfirmedOrderAsync(orderId, correlationId, cancellationToken);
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
