using Moda.Checkout;
using Moda.TestSupport;
using Npgsql;
using Xunit;

namespace Moda.Checkout.Tests;

public sealed class CheckoutIsolationTests
{
    public static bool HasCheckoutDatabase =>
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MODA_TEST_CHECKOUT_CONNECTION_STRING"));

    [Fact(SkipUnless = nameof(HasCheckoutDatabase), Skip = "Set MODA_TEST_CHECKOUT_CONNECTION_STRING to run PostgreSQL-backed checkout tests.")]
    public async Task Order_reads_are_customer_scoped_and_seller_views_are_filtered()
    {
        await using var database = await CreateDatabaseAsync();
        var store = new PostgresCheckoutStore(database.DataSource);
        var fixture = await SeedOrderAsync(database.DataSource, "confirmed");

        var customerOrder = await store.GetOrderAsync("customer-a", fixture.OrderId, CancellationToken.None);
        var crossCustomerOrder = await store.GetOrderAsync("customer-b", fixture.OrderId, CancellationToken.None);
        var fulfillmentView = await store.GetFulfillmentOrderAsync(fixture.OrderId, "seller-a", CancellationToken.None);
        var otherSellerView = await store.GetFulfillmentOrderAsync(fixture.OrderId, "seller-c", CancellationToken.None);
        var sellerHistory = await store.GetSellerOrdersAsync("seller-a", CancellationToken.None);

        Assert.NotNull(customerOrder);
        Assert.Equal(2, customerOrder.SellerOrders.Count);
        Assert.Null(crossCustomerOrder);
        var fulfillmentSeller = Assert.Single(Assert.IsType<CheckoutFulfillmentOrder>(fulfillmentView).SellerOrders);
        Assert.Equal("seller-a", fulfillmentSeller.SellerId);
        Assert.Equal(fixture.SellerAItemId, Assert.Single(fulfillmentSeller.Items).OrderItemId);
        Assert.Empty(Assert.IsType<CheckoutFulfillmentOrder>(otherSellerView).SellerOrders);
        Assert.Equal("seller-a", Assert.Single(sellerHistory).SellerId);
        Assert.Equal(fixture.SellerAItemId, Assert.Single(sellerHistory[0].Lines).OrderItemId);
    }

    [Fact(SkipUnless = nameof(HasCheckoutDatabase), Skip = "Set MODA_TEST_CHECKOUT_CONNECTION_STRING to run PostgreSQL-backed checkout tests.")]
    public async Task Quotes_group_delivery_per_seller_and_payment_attempts_match_order_splits()
    {
        await using var database = await CreateDatabaseAsync();
        var store = new PostgresCheckoutStore(database.DataSource);
        var customerId = "quote-customer";
        var addressId = Guid.NewGuid();
        var offerA = new InventoryOffer(Guid.NewGuid(), Guid.NewGuid(), "seller-a", "Seller A",
            10000, 10, 0, 10, 1, true, "TRY");
        var offerB = new InventoryOffer(Guid.NewGuid(), Guid.NewGuid(), "seller-b", "Seller B",
            20000, 10, 0, 10, 1, true, "TRY");
        await store.SetCartItemAsync(customerId, offerA.Id, 2, null, CancellationToken.None);
        await store.SetCartItemAsync(customerId, offerB.Id, 1, null, CancellationToken.None);
        var cart = await store.GetCartAsync(customerId, CancellationToken.None);
        var addresses = new FakeAddresses(addressId);
        var payments = new FakePayments();
        var application = new CheckoutApplication(store,
            new FakeInventory([offerA, offerB]),
            new FakeCatalog([offerA, offerB]),
            new FakeSellers(["seller-a", "seller-b"]),
            addresses,
            payments,
            new FakeCampaignAttribution(),
            new CheckoutOptions(300, 500, 30, false, true, 6000));

        var quote = await application.CreateQuoteAsync(customerId, cart.Version, addressId,
            "quote-idempotency", "tr", CancellationToken.None);

        Assert.Equal(40000, quote.MerchandiseSubtotalMinor);
        Assert.Equal(12000, quote.DeliverySubtotalMinor);
        Assert.Equal(52000, quote.PayableTotalMinor);
        Assert.Equal(2, quote.SellerGroups.Count);
        Assert.All(quote.SellerGroups, group => Assert.Equal(6000, group.DeliveryFeeMinor));
        Assert.Equal(new long[] { 20000, 20000 }, quote.SellerGroups.Select(group => group.MerchandiseSubtotalMinor));

        var fixture = await SeedOrderAsync(database.DataSource, "awaiting_payment");
        var inventory = new FakeInventory([offerA, offerB], fixture.ReservationId);
        var orderApplication = new CheckoutApplication(store,
            inventory,
            new FakeCatalog([offerA, offerB]),
            new FakeSellers(["seller-a", "seller-b"]),
            addresses,
            payments,
            new FakeCampaignAttribution(),
            new CheckoutOptions(300, 500, 30, false, true, 6000));

        await orderApplication.CreatePaymentAttemptAsync("customer-a", fixture.OrderId,
            "payment-idempotency", CancellationToken.None);

        var paymentRequest = Assert.IsType<CreatePaymentAttemptRequest>(payments.LastRequest);
        Assert.Equal(52000, paymentRequest.AmountMinor);
        Assert.Equal(12000, paymentRequest.NonSellerAmountMinor);
        Assert.Equal(2, paymentRequest.SellerSplits.Length);
        Assert.Equal(40000, paymentRequest.SellerSplits.Sum(split => split.AmountMinor));
        Assert.Equal(new[] { "seller-a", "seller-b" }, paymentRequest.SellerSplits.Select(split => split.SellerId).Order().ToArray());
    }

    private static Task<PostgresTestSchema> CreateDatabaseAsync() => PostgresTestSchema.CreateAsync(
        "MODA_TEST_CHECKOUT_CONNECTION_STRING",
        database => PostgresTestSchema.ApplyServiceMigrationsAsync(
            database, typeof(PostgresCheckoutStore).Assembly, "Moda.Checkout.CheckoutMigrations"));

    private static async Task<SeededOrder> SeedOrderAsync(NpgsqlDataSource database, string status)
    {
        var orderId = Guid.NewGuid();
        var cartId = Guid.NewGuid();
        var quoteId = Guid.NewGuid();
        var reservationId = Guid.NewGuid();
        var sellerAOrderId = Guid.NewGuid();
        var sellerBOrderId = Guid.NewGuid();
        var sellerAItemId = Guid.NewGuid();
        var sellerBItemId = Guid.NewGuid();
        await using var connection = await database.OpenConnectionAsync();

        await using (var command = new NpgsqlCommand("INSERT INTO carts(id,customer_id) VALUES($1,'customer-a')", connection))
        {
            command.Parameters.AddWithValue(cartId);
            await command.ExecuteNonQueryAsync();
        }
        await using (var command = new NpgsqlCommand("""
            INSERT INTO checkout_quotes(id,customer_id,cart_id,cart_version,currency,merchandise_subtotal_minor,
                delivery_subtotal_minor,payable_total_minor,issued_at,expires_at)
            VALUES($1,'customer-a',$2,1,'TRY',40000,12000,52000,clock_timestamp(),clock_timestamp()+interval '1 hour')
            """, connection))
        {
            command.Parameters.AddWithValue(quoteId);
            command.Parameters.AddWithValue(cartId);
            await command.ExecuteNonQueryAsync();
        }

        var confirmed = status == "confirmed";
        await using (var command = new NpgsqlCommand("""
            INSERT INTO checkout_orders(id,customer_id,idempotency_key,request_fingerprint,quote_id,cart_id,cart_version,
                status,currency,merchandise_subtotal_minor,delivery_subtotal_minor,payable_total_minor,reservation_id,
                reservation_expires_at,payment_event_id,paid_at)
            VALUES($1,'customer-a',$2,repeat('a',64),$3,$4,1,$5,'TRY',40000,12000,52000,$6,
                clock_timestamp()+interval '1 hour',$7,CASE WHEN $8 THEN clock_timestamp() ELSE NULL END)
            """, connection))
        {
            command.Parameters.AddWithValue(orderId);
            command.Parameters.AddWithValue($"order-{orderId:N}");
            command.Parameters.AddWithValue(quoteId);
            command.Parameters.AddWithValue(cartId);
            command.Parameters.AddWithValue(status);
            command.Parameters.AddWithValue(reservationId);
            command.Parameters.AddWithValue(confirmed ? $"event-{orderId:N}" : (object)DBNull.Value);
            command.Parameters.AddWithValue(confirmed);
            await command.ExecuteNonQueryAsync();
        }

        await using (var sellerOrders = new NpgsqlCommand("""
            INSERT INTO seller_orders(id,order_id,seller_id,seller_name,status,merchandise_subtotal_minor,delivery_fee_minor)
            VALUES($1,$2,'seller-a','Seller A',$3,20000,6000),($4,$2,'seller-b','Seller B',$3,20000,6000)
            """, connection))
        {
            sellerOrders.Parameters.AddWithValue(sellerAOrderId);
            sellerOrders.Parameters.AddWithValue(orderId);
            sellerOrders.Parameters.AddWithValue(status);
            sellerOrders.Parameters.AddWithValue(sellerBOrderId);
            await sellerOrders.ExecuteNonQueryAsync();
        }

        await using (var items = new NpgsqlCommand("""
            INSERT INTO checkout_order_items(id,seller_order_id,offer_id,variant_id,product_name,variant_label,
                quantity,unit_price_minor,currency,line_subtotal_minor)
            VALUES($1,$2,$3,$4,'Product A','One size',2,10000,'TRY',20000),
                  ($5,$6,$7,$8,'Product B','One size',1,20000,'TRY',20000)
            """, connection))
        {
            items.Parameters.AddWithValue(sellerAItemId);
            items.Parameters.AddWithValue(sellerAOrderId);
            items.Parameters.AddWithValue(Guid.NewGuid());
            items.Parameters.AddWithValue(Guid.NewGuid());
            items.Parameters.AddWithValue(sellerBItemId);
            items.Parameters.AddWithValue(sellerBOrderId);
            items.Parameters.AddWithValue(Guid.NewGuid());
            items.Parameters.AddWithValue(Guid.NewGuid());
            await items.ExecuteNonQueryAsync();
        }

        return new SeededOrder(orderId, reservationId, sellerAItemId);
    }

    private sealed record SeededOrder(Guid OrderId, Guid ReservationId, Guid SellerAItemId);

    private sealed class FakeInventory(IReadOnlyList<InventoryOffer> offers, Guid? reservationId = null) : IInventoryClient
    {
        public Task<OfferLookupResponse> LookupAsync(Guid[] offerIds, CancellationToken cancellationToken)
        {
            var matched = offers.Where(offer => offerIds.Contains(offer.Id)).ToArray();
            var found = matched.Select(offer => offer.Id).ToHashSet();
            return Task.FromResult(new OfferLookupResponse(matched, offerIds.Where(id => !found.Contains(id)).ToArray()));
        }

        public Task<ReservationResult?> GetReservationByOrderAsync(Guid orderId, CancellationToken cancellationToken) =>
            Task.FromResult<ReservationResult?>(reservationId is Guid id
                ? new ReservationResult(id, orderId, "active", null, DateTimeOffset.UtcNow.AddMinutes(5), [])
                : null);

        public Task<ReservationResult> ReserveAsync(ReservationCommand command, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<ReservationResult> ConsumeAsync(Guid orderId, ConsumeReservationCommand command, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class FakeCatalog(IReadOnlyList<InventoryOffer> offers) : ICatalogClient
    {
        public Task<IReadOnlyDictionary<Guid, VariantText>> GetVariantsAsync(Guid[] variantIds, string language,
            CancellationToken cancellationToken) => Task.FromResult<IReadOnlyDictionary<Guid, VariantText>>(
            offers.Where(offer => variantIds.Contains(offer.VariantId)).ToDictionary(
                offer => offer.VariantId, offer => new VariantText(offer.VariantId, $"Product {offer.SellerId}", "One size")));
    }

    private sealed class FakeSellers(IReadOnlyCollection<string> activeSellerIds) : IActiveSellerDirectory
    {
        public Task<HashSet<string>> GetActiveSellersAsync(string[] sellerIds, CancellationToken cancellationToken) =>
            Task.FromResult(sellerIds.Where(activeSellerIds.Contains).ToHashSet(StringComparer.Ordinal));
    }

    private sealed class FakeAddresses(Guid addressId) : ICustomerAddressDirectory
    {
        public Task<DeliveryAddressSnapshot?> GetAddressAsync(string customerId, Guid requestedAddressId,
            CancellationToken cancellationToken) => Task.FromResult<DeliveryAddressSnapshot?>(
            requestedAddressId == addressId
                ? new DeliveryAddressSnapshot(addressId, 1, "Test Customer", "+905550000000", "TR", "Istanbul",
                    "Kadikoy", "Moda", null, "1 Test Street", null, null)
                : null);
    }

    private sealed class FakePayments : IPaymentsClient
    {
        public CreatePaymentAttemptRequest? LastRequest { get; private set; }

        public Task<PaymentAttemptView> CreateAttemptAsync(CreatePaymentAttemptRequest request,
            CancellationToken cancellationToken)
        {
            LastRequest = request;
            return Task.FromResult(new PaymentAttemptView(Guid.NewGuid(), request.OrderId, "pending",
                request.AmountMinor, request.NonSellerAmountMinor, request.Currency, "local_simulator",
                request.ExpiresAt, request.SellerSplits.Select(split => new PaymentSellerSplitView(
                    split.SellerOrderId, split.SellerId, split.AmountMinor, 0, split.AmountMinor)).ToArray()));
        }

        public Task<SimulatedPaymentResult> SimulateCaptureAsync(Guid orderId, Guid attemptId,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<SimulatedPaymentResult> SimulateFailureAsync(Guid orderId, Guid attemptId,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class FakeCampaignAttribution : ICampaignAttributionValidator
    {
        public Task<Guid?> ResolveAsync(string code, Guid variantId, CancellationToken cancellationToken) =>
            Task.FromResult<Guid?>(null);
    }
}
