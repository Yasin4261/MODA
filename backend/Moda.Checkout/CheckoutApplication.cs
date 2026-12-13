using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Moda.Checkout;

public sealed class CheckoutApplication(
    PostgresCheckoutStore store,
    IInventoryClient inventory,
    ICatalogClient catalog,
    IActiveSellerDirectory sellers,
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
        string? language, CancellationToken cancellationToken)
    {
        var selectedLanguage = ParseLanguage(language);
        await store.SetCartItemAsync(customerId, offerId, quantity, cancellationToken);
        return await GetCartAsync(customerId, selectedLanguage, cancellationToken);
    }

    public async Task<CartView> RemoveCartItemAsync(string customerId, Guid offerId,
        string? language, CancellationToken cancellationToken)
    {
        var selectedLanguage = ParseLanguage(language);
        await store.RemoveCartItemAsync(customerId, offerId, cancellationToken);
        return await GetCartAsync(customerId, selectedLanguage, cancellationToken);
    }

    public async Task<QuoteView> CreateQuoteAsync(string customerId, long requestedCartVersion,
        string? language, CancellationToken cancellationToken)
    {
        var selectedLanguage = ParseLanguage(language);
        if (requestedCartVersion < 0)
            throw new CheckoutFailure(400, "invalid_cart_version", "Cart version must be non-negative.");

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

        var quote = await store.CreateQuoteAsync(new QuoteToCreate(Guid.NewGuid(), customerId, cart.Id,
            cart.Version, subtotal, options.QuoteTtlSeconds, quoteLines), cancellationToken);
        var groups = quote.Lines.GroupBy(line => line.SellerId, StringComparer.Ordinal)
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => new QuoteSellerGroup(group.Key, group.First().SellerName,
                group.Aggregate(0L, (sum, line) => checked(sum + line.LineSubtotalMinor)),
                group.OrderBy(line => line.ProductName, StringComparer.Ordinal).ThenBy(line => line.VariantLabel, StringComparer.Ordinal).ToArray()))
            .ToArray();
        return new QuoteView(quote.Id, quote.CartVersion, quote.IssuedAt, quote.ExpiresAt,
            Currency, quote.MerchandiseSubtotalMinor, groups);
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
        return await store.CreateOrderAsync(customerId, idempotencyKey, fingerprint, quoteId, cancellationToken);
    }

    public Task<OrderView?> GetOrderAsync(string customerId, Guid orderId, CancellationToken cancellationToken) =>
        store.GetOrderAsync(customerId, orderId, cancellationToken);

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

    private sealed record ResolvedCartLine(CartLineRow CartLine, InventoryOffer? Offer,
        VariantText? Variant, bool SellerIsActive);
}
