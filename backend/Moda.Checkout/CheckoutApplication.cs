using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Moda.Checkout;

public sealed class CheckoutApplication(
    PostgresCheckoutStore store,
    IInventoryClient inventory,
    ICatalogClient catalog,
    IActiveSellerDirectory sellers,
    ICustomerAddressDirectory addresses,
    IPaymentsClient payments,
    ICampaignAttributionValidator campaignAttribution,
    CheckoutOptions options)
{
    private const string Currency = "TRY";

    public async Task<CartView> GetCartAsync(string customerId, string? language, CancellationToken cancellationToken)
    {
        var selectedLanguage = ParseLanguage(language);
        var cart = await store.GetCartAsync(customerId, cancellationToken);
        var resolved = await ResolveCartAsync(cart, selectedLanguage, cancellationToken);
        return ToCartView(cart, resolved);
    }

    public async Task<CartView> SetCartItemAsync(string customerId, Guid offerId, int quantity,
        string? campaignCode, string? language, CancellationToken cancellationToken)
    {
        var selectedLanguage = ParseLanguage(language);
        Guid? campaignId = null;
        if (IsCampaignCode(campaignCode))
        {
            try
            {
                var offer = (await inventory.LookupAsync([offerId], cancellationToken)).Offers
                    .SingleOrDefault(candidate => candidate.Id == offerId);
                if (offer is { Active: true })
                    campaignId = await campaignAttribution.ResolveAsync(campaignCode!, offer.VariantId, cancellationToken);
            }
            catch (HttpRequestException) { }
            catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested) { }
        }
        await store.SetCartItemAsync(customerId, offerId, quantity, campaignId, cancellationToken);
        return await GetCartAsync(customerId, selectedLanguage, cancellationToken);
    }

    public async Task<CartView> RemoveCartItemAsync(string customerId, Guid offerId,
        string? language, CancellationToken cancellationToken)
    {
        var selectedLanguage = ParseLanguage(language);
        await store.RemoveCartItemAsync(customerId, offerId, cancellationToken);
        return await GetCartAsync(customerId, selectedLanguage, cancellationToken);
    }

    public async Task<QuoteView> CreateQuoteAsync(string customerId, long requestedCartVersion, Guid addressId,
        string? idempotencyKey, string? language, CancellationToken cancellationToken)
    {
        var selectedLanguage = ParseLanguage(language);
        if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 128 ||
            idempotencyKey.Trim() != idempotencyKey || idempotencyKey.Any(char.IsControl))
            throw new CheckoutFailure(400, "invalid_idempotency_key", "Provide an Idempotency-Key with 1 to 128 printable characters.");
        if (requestedCartVersion < 0)
            throw new CheckoutFailure(400, "invalid_cart_version", "Cart version must be non-negative.");
        if (!options.SyntheticShippingEnabled)
            throw new CheckoutFailure(503, "shipping_fee_not_configured", "Delivery pricing is not configured for this environment.");
        if (addressId == Guid.Empty)
            throw new CheckoutFailure(400, "invalid_address_id", "Choose a saved delivery address.");

        var requestFingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            JsonSerializer.Serialize(new { cartVersion = requestedCartVersion, addressId }, CheckoutSerialization.Web))));
        var replay = await store.ReadQuoteByIdempotencyKeyAsync(customerId, idempotencyKey, requestFingerprint,
            cancellationToken);
        if (replay is not null) return ToQuoteView(replay);

        var address = await addresses.GetAddressAsync(customerId, addressId, cancellationToken);
        if (address is null)
            throw new CheckoutFailure(404, "address_not_found", "The delivery address was not found.");

        var cart = await store.GetCartAsync(customerId, cancellationToken);
        if (cart.Lines.Count == 0)
            throw new CheckoutFailure(409, "cart_empty", "Add an offer before requesting a quote.");
        if (cart.LockedOrderId is not null)
            throw new CheckoutFailure(409, "cart_locked", "The cart is being reserved for an order.");
        if (cart.Version != requestedCartVersion)
            throw new CheckoutFailure(409, "cart_changed", "The cart changed. Refresh it and request a new quote.");

        var resolved = await ResolveCartAsync(cart, selectedLanguage, cancellationToken);
        var quoteLines = new List<QuoteLine>(cart.Lines.Count);
        long subtotal = 0;
        foreach (var item in resolved)
        {
            var offer = item.Offer;
            var variant = item.Variant;
            if (offer is null || !offer.Active || !item.SellerIsActive || variant is null ||
                !string.Equals(offer.Currency, Currency, StringComparison.Ordinal) ||
                offer.PriceMinor <= 0 || item.CartLine.Quantity > offer.Available)
                throw new CheckoutFailure(409, "offer_unavailable", "One or more cart offers can no longer be quoted.");

            long lineSubtotal;
            try
            {
                lineSubtotal = checked(offer.PriceMinor * item.CartLine.Quantity);
                subtotal = checked(subtotal + lineSubtotal);
            }
            catch (OverflowException)
            {
                throw new CheckoutFailure(409, "offer_unavailable", "The cart total is outside the supported range.");
            }
            quoteLines.Add(new QuoteLine(offer.Id, offer.VariantId, offer.SellerId, offer.Seller,
                variant.ProductName, variant.VariantLabel, item.CartLine.Quantity,
                offer.PriceMinor, Currency, lineSubtotal));
        }
        if (subtotal <= 0)
            throw new CheckoutFailure(409, "offer_unavailable", "One or more cart offers can no longer be quoted.");

        var sellerCount = quoteLines.Select(line => line.SellerId).Distinct(StringComparer.Ordinal).Count();
        long deliverySubtotal;
        long payableTotal;
        try
        {
            deliverySubtotal = checked(options.SyntheticShippingFeeMinor * sellerCount);
            payableTotal = checked(subtotal + deliverySubtotal);
        }
        catch (OverflowException)
        {
            throw new CheckoutFailure(409, "order_total_invalid", "The checkout total is outside the supported range.");
        }
        var deliveryAddress = address;
        var quote = await store.CreateQuoteAsync(new QuoteToCreate(Guid.NewGuid(), customerId, cart.Id,
            cart.Version, subtotal, deliverySubtotal, payableTotal, deliveryAddress,
            options.SyntheticShippingFeeMinor, options.SyntheticShippingEnabled, options.QuoteTtlSeconds, quoteLines,
            idempotencyKey, requestFingerprint), cancellationToken);
        return ToQuoteView(quote);
    }

    private static QuoteView ToQuoteView(QuoteCreated quote)
    {
        var groups = quote.Lines.GroupBy(line => line.SellerId, StringComparer.Ordinal)
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(group =>
            {
                var merchandise = group.Aggregate(0L, (sum, line) => checked(sum + line.LineSubtotalMinor));
                return new QuoteSellerGroup(group.Key, group.First().SellerName, merchandise,
                    quote.TestDeliveryFeeMinor, checked(merchandise + quote.TestDeliveryFeeMinor),
                    group.OrderBy(line => line.ProductName, StringComparer.Ordinal).ThenBy(line => line.VariantLabel, StringComparer.Ordinal).ToArray());
            })
            .ToArray();
        return new QuoteView(quote.Id, quote.CartVersion, quote.IssuedAt, quote.ExpiresAt,
            Currency, quote.MerchandiseSubtotalMinor, quote.DeliverySubtotalMinor, quote.PayableTotalMinor,
            quote.SyntheticPricing, quote.DeliveryAddress, groups);
    }

    public async Task<OrderAccepted> PlaceOrderAsync(string customerId, string? idempotencyKey,
        Guid quoteId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 128 ||
            idempotencyKey.Trim() != idempotencyKey || idempotencyKey.Any(char.IsControl))
            throw new CheckoutFailure(400, "invalid_idempotency_key", "Provide an Idempotency-Key with 1 to 128 printable characters.");
        if (quoteId == Guid.Empty)
            throw new CheckoutFailure(400, "invalid_quote_id", "A quote ID is required.");

        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            JsonSerializer.Serialize(new { quoteId }, CheckoutSerialization.Web))));

        var existing = await store.GetOrderForIdempotencyKeyAsync(customerId, idempotencyKey, cancellationToken);
        if (existing is not null)
        {
            if (!string.Equals(existing.Value.Fingerprint, fingerprint, StringComparison.Ordinal))
                throw new CheckoutFailure(409, "idempotency_key_reused", "This idempotency key was already used for a different request.");
            var replay = await store.GetOrderAsync(customerId, existing.Value.OrderId, cancellationToken)
                ?? throw new InvalidOperationException("The order for a valid idempotency key is missing.");
            return new OrderAccepted(replay, true);
        }

        var shipping = await store.GetQuoteShippingSnapshotAsync(customerId, quoteId, cancellationToken);
        if (shipping is null)
            throw new CheckoutFailure(404, "quote_not_found", "The quote does not exist.");
        if (!options.SyntheticShippingEnabled || shipping.Value.TestDeliveryFeeMinor != options.SyntheticShippingFeeMinor)
            throw new CheckoutFailure(409, "quote_changed", "Delivery pricing changed after you reviewed the quote.");
        var currentAddress = await addresses.GetAddressAsync(customerId, shipping.Value.AddressId, cancellationToken);
        if (currentAddress is null || currentAddress.AddressVersion != shipping.Value.AddressVersion)
            throw new CheckoutFailure(409, "quote_changed", "The delivery address changed after you reviewed the quote.");
        return await store.CreateOrderAsync(customerId, idempotencyKey, fingerprint, quoteId,
            options.PaymentSimulatorEnabled, cancellationToken);
    }

    public Task<Guid?> ReviewVariantAsync(string customerId, Guid orderItemId, CancellationToken ct) =>
        store.ReviewVariantAsync(customerId, orderItemId, ct);

    public Task<OrderView?> GetOrderAsync(string customerId, Guid orderId, CancellationToken cancellationToken) =>
        store.GetOrderAsync(customerId, orderId, cancellationToken);

    public Task<CheckoutFulfillmentOrder?> GetFulfillmentOrderAsync(Guid orderId, string? sellerId,
        CancellationToken cancellationToken) => store.GetFulfillmentOrderAsync(orderId, sellerId, cancellationToken);

    public Task<IReadOnlyList<SellerOrderHistoryView>> GetSellerOrdersAsync(string sellerId,
        CancellationToken cancellationToken) => store.GetSellerOrdersAsync(sellerId, cancellationToken);

    public async Task<PaymentAttemptView> CreatePaymentAttemptAsync(string customerId, Guid orderId,
        string? idempotencyKey, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 128 ||
            idempotencyKey.Trim() != idempotencyKey || idempotencyKey.Any(char.IsControl))
            throw new CheckoutFailure(400, "invalid_idempotency_key", "Provide an Idempotency-Key with 1 to 128 printable characters.");
        if (orderId == Guid.Empty)
            throw new CheckoutFailure(400, "invalid_order_id", "An order ID is required.");

        var order = await store.GetOrderAsync(customerId, orderId, cancellationToken);
        if (order is null)
            throw new CheckoutFailure(404, "order_not_found", "The order was not found.");
        if (order.Status != "awaiting_payment" || order.ReservationExpiresAt is null ||
            order.ReservationExpiresAt <= DateTimeOffset.UtcNow)
            throw new CheckoutFailure(409, "order_not_payable", "The order is no longer awaiting payment.");

        await EnsureOrderSellersActiveAsync(order, cancellationToken);

        var reservation = await inventory.GetReservationByOrderAsync(orderId, cancellationToken);
        if (reservation is null || reservation.Status != "active" || reservation.ExpiresAt <= DateTimeOffset.UtcNow)
            throw new CheckoutFailure(409, "reservation_not_active", "The order no longer has an active stock reservation.");

        var splits = order.SellerOrders.Select(sellerOrder => new PaymentSellerSplit(
            sellerOrder.SellerOrderId, sellerOrder.SellerId, sellerOrder.MerchandiseSubtotalMinor)).ToArray();
        long splitTotal;
        try { splitTotal = splits.Aggregate(0L, (sum, split) => checked(sum + split.AmountMinor)); }
        catch (OverflowException)
        {
            throw new CheckoutFailure(409, "order_total_invalid", "The stored seller totals exceed the supported payment amount.");
        }
        if (splits.Length == 0 || splitTotal != order.MerchandiseSubtotalMinor ||
            checked(splitTotal + order.DeliverySubtotalMinor) != order.PayableTotalMinor || splits.Any(split => split.AmountMinor <= 0))
            throw new CheckoutFailure(409, "order_total_invalid", "The stored seller totals do not match the order total.");

        var attempt = await payments.CreateAttemptAsync(new CreatePaymentAttemptRequest(order.OrderId, customerId,
            idempotencyKey, order.PayableTotalMinor, order.Currency, order.ReservationExpiresAt.Value, splits,
            order.DeliverySubtotalMinor), cancellationToken);
        await store.RecordCampaignPaymentAttemptStartedAsync(orderId, attempt.AttemptId, cancellationToken);
        return attempt;
    }

    public async Task<SimulatedPaymentResult> SimulatePaymentAsync(string customerId, Guid orderId, Guid attemptId,
        CancellationToken cancellationToken)
    {
        var order = await store.GetOrderAsync(customerId, orderId, cancellationToken);
        if (order is null)
            throw new CheckoutFailure(404, "order_not_found", "The order was not found.");
        // A lost simulator response may be retried after capture confirmed the order;
        // Payments validates the order/attempt pair and replays its deterministic event.
        if (order.Status == "confirmed")
            return await payments.SimulateCaptureAsync(orderId, attemptId, cancellationToken);
        if (order.Status != "awaiting_payment")
            throw new CheckoutFailure(409, "order_not_payable", "The order is no longer awaiting payment.");
        await EnsureOrderSellersActiveAsync(order, cancellationToken);
        return await payments.SimulateCaptureAsync(orderId, attemptId, cancellationToken);
    }

    public async Task<SimulatedPaymentResult> SimulatePaymentFailureAsync(string customerId, Guid orderId, Guid attemptId,
        CancellationToken cancellationToken)
    {
        var order = await store.GetOrderAsync(customerId, orderId, cancellationToken);
        if (order is null)
            throw new CheckoutFailure(404, "order_not_found", "The order was not found.");
        if (order.Status != "awaiting_payment")
            throw new CheckoutFailure(409, "order_not_payable", "The order is no longer awaiting payment.");
        var result = await payments.SimulateFailureAsync(orderId, attemptId, cancellationToken);
        await store.RecordCampaignPaymentOutcomeAsync(orderId, attemptId, "failed", cancellationToken);
        return result;
    }

    public async Task<OrderView> CapturePaymentAsync(Guid orderId, CapturePaymentCommand command,
        CancellationToken cancellationToken)
    {
        if (command.AttemptId == Guid.Empty || orderId == Guid.Empty || string.IsNullOrWhiteSpace(command.EventId))
            throw new CheckoutFailure(400, "invalid_payment_event", "The payment event is missing its order, attempt or event ID.");
        var order = await store.GetOrderByIdForPaymentAsync(orderId, cancellationToken);
        if (order is null)
            throw new CheckoutFailure(404, "order_not_found", "The order was not found.");
        if (command.AmountMinor != order.PayableTotalMinor ||
            !string.Equals(command.Currency, order.Currency, StringComparison.Ordinal))
            throw new CheckoutFailure(409, "payment_amount_mismatch", "The captured amount does not match the stored order total.");

        if (order.Status == "confirmed")
        {
            await store.ConfirmPaymentAsync(orderId, command.AttemptId, command.EventId, command.AmountMinor, command.Currency, cancellationToken);
            return order;
        }
        if (order.Status != "awaiting_payment" || order.ReservationExpiresAt is null ||
            order.ReservationExpiresAt <= DateTimeOffset.UtcNow)
            throw new CheckoutFailure(409, "order_not_payable", "The order reservation has expired or is no longer payable.");

        await EnsureOrderSellersActiveAsync(order, cancellationToken);

        var reservation = await inventory.ConsumeAsync(orderId, new ConsumeReservationCommand(command.EventId), cancellationToken);
        if (reservation.Status != "consumed" || reservation.Code is not null)
        {
            if (reservation.Status == "expired" && reservation.ReservationId != Guid.Empty)
                await store.MarkOrderExpiredAsync(orderId, reservation.ReservationId, cancellationToken);
            throw new CheckoutFailure(409, reservation.Code ?? "reservation_not_consumable",
                "The stock reservation could not be consumed for this payment event.");
        }

        await store.ConfirmPaymentAsync(orderId, command.AttemptId, command.EventId, command.AmountMinor, command.Currency, cancellationToken);
        return await store.GetOrderByIdForPaymentAsync(orderId, cancellationToken)
            ?? throw new CheckoutFailure(404, "order_not_found", "The order was not found.");
    }

    public async Task<string?> ValidateReservationCommandAsync(ReservationCommand command, CancellationToken cancellationToken)
    {
        var lookup = await inventory.LookupAsync(command.Lines.Select(line => line.OfferId).Distinct().ToArray(), cancellationToken);
        var offerMap = lookup.Offers.ToDictionary(offer => offer.Id);
        if (command.Lines.Any(line => !offerMap.ContainsKey(line.OfferId)) || lookup.NotFoundOfferIds.Length > 0)
            return "offer_inactive";

        var offers = command.Lines.Select(line => offerMap[line.OfferId]).ToArray();
        if (offers.Any(offer => !offer.Active)) return "offer_inactive";
        if (command.Lines.Any(line =>
        {
            var offer = offerMap[line.OfferId];
            return offer.PriceMinor != line.ExpectedUnitPriceMinor ||
                !string.Equals(offer.Currency, line.Currency, StringComparison.Ordinal);
        })) return "quote_changed";

        var variants = await catalog.GetVariantsAsync(offers.Select(offer => offer.VariantId).Distinct().ToArray(), "tr", cancellationToken);
        if (offers.Any(offer => !variants.ContainsKey(offer.VariantId))) return "offer_inactive";

        var sellerIds = offers.Select(offer => offer.SellerId).Distinct(StringComparer.Ordinal).ToArray();
        var activeSellerIds = await sellers.GetActiveSellersAsync(sellerIds, cancellationToken);
        if (sellerIds.Any(sellerId => !activeSellerIds.Contains(sellerId))) return "offer_inactive";
        return null;
    }

    private async Task<IReadOnlyList<ResolvedCartLine>> ResolveCartAsync(
        CartSnapshot cart, string language, CancellationToken cancellationToken)
    {
        if (cart.Lines.Count == 0) return [];
        if (cart.Lines.Count > 100)
            throw new CheckoutFailure(409, "cart_item_limit", "The cart contains more offers than checkout supports.");

        var lookup = await inventory.LookupAsync(cart.Lines.Select(line => line.OfferId).Distinct().ToArray(), cancellationToken);
        var offerMap = lookup.Offers.ToDictionary(offer => offer.Id);
        var variantIds = offerMap.Values.Select(offer => offer.VariantId).Distinct().ToArray();
        var variantMap = await catalog.GetVariantsAsync(variantIds, language, cancellationToken);
        var sellerIds = offerMap.Values.Select(offer => offer.SellerId).Distinct(StringComparer.Ordinal).ToArray();
        var activeSellerIds = await sellers.GetActiveSellersAsync(sellerIds, cancellationToken);
        return cart.Lines.Select(line =>
        {
            offerMap.TryGetValue(line.OfferId, out var offer);
            VariantText? variant = null;
            if (offer is not null) variantMap.TryGetValue(offer.VariantId, out variant);
            return new ResolvedCartLine(line, offer, variant,
                offer is not null && activeSellerIds.Contains(offer.SellerId));
        }).ToArray();
    }

    private async Task EnsureOrderSellersActiveAsync(OrderView order, CancellationToken cancellationToken)
    {
        var sellerIds = order.SellerOrders.Select(sellerOrder => sellerOrder.SellerId)
            .Distinct(StringComparer.Ordinal).ToArray();
        var activeSellerIds = await sellers.GetActiveSellersAsync(sellerIds, cancellationToken);
        if (sellerIds.Any(sellerId => !activeSellerIds.Contains(sellerId)))
            throw new CheckoutFailure(409, "seller_unavailable",
                "One or more boutiques can no longer accept payment for this order.");
    }

    private static CartView ToCartView(CartSnapshot cart, IReadOnlyList<ResolvedCartLine> resolved) =>
        new(cart.Id, cart.Version, resolved.Select(item =>
        {
            var offer = item.Offer;
            var canShowSeller = offer is not null && item.SellerIsActive;
            var available = canShowSeller && offer!.Active && item.Variant is not null
                ? Math.Max(0, offer.Available)
                : 0;
            return new CartLineView(item.CartLine.Id, item.CartLine.OfferId, item.CartLine.Quantity,
                item.CartLine.Version, item.Variant?.ProductName, item.Variant?.VariantLabel,
                canShowSeller ? offer!.SellerId : null,
                canShowSeller ? offer!.Seller : null,
                canShowSeller ? offer!.PriceMinor : null,
                canShowSeller ? offer!.Currency : null,
                available);
        }).ToArray());

    private static string ParseLanguage(string? language)
    {
        if (string.IsNullOrWhiteSpace(language)) return "tr";
        var normalized = language.Trim().ToLowerInvariant();
        if (normalized is "tr" or "en") return normalized;
        throw new CheckoutFailure(400, "invalid_language", "lang must be 'tr' or 'en'.");
    }

    private static bool IsCampaignCode(string? code) => code is { Length: 43 } &&
        code.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');

    private sealed record ResolvedCartLine(CartLineRow CartLine, InventoryOffer? Offer,
        VariantText? Variant, bool SellerIsActive);
}
