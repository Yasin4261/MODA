using Moda.TestSupport;
using Xunit;

namespace Moda.Inventory.Tests;

public sealed class InventoryReservationTests
{
    public static bool HasInventoryDatabase =>
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MODA_TEST_INVENTORY_CONNECTION_STRING"));

    [Fact(SkipUnless = nameof(HasInventoryDatabase), Skip = "Set MODA_TEST_INVENTORY_CONNECTION_STRING to run PostgreSQL adapter tests.")]
    public async Task Reservation_replay_and_consumption_change_stock_exactly_once()
    {
        await using var database = await PostgresTestSchema.CreateAsync(
            "MODA_TEST_INVENTORY_CONNECTION_STRING", Migrations.Apply);
        var offers = new PostgresOffers(database.DataSource);
        var reservations = new PostgresReservations(database.DataSource, new ReservationOptions(300));
        var offerId = await offers.Create(new CreateOffer(Guid.NewGuid(), "seller-a", "Seller A", new StockTerms(12500, 5)));
        var orderId = Guid.NewGuid();
        var request = new ReservationCommand(orderId,
        [
            new ReservationLineRequest(Guid.NewGuid(), offerId, 2, 12500, "TRY")
        ]);

        var first = await reservations.Reserve(request);
        var replay = await reservations.Reserve(request);
        var reusedKey = await reservations.Reserve(request with
        {
            Lines = [request.Lines![0] with { Quantity = 1 }]
        });

        Assert.Equal("active", first.Status);
        Assert.Equal(first.ReservationId, replay.ReservationId);
        Assert.Equal("idempotency_key_reused", reusedKey.Code);
        var held = Assert.Single((await reservations.Lookup([offerId])).Offers);
        Assert.Equal(5, held.OnHand);
        Assert.Equal(2, held.Reserved);
        Assert.Equal(3, held.Available);

        var consumed = await reservations.Consume(orderId, new ConsumeReservationCommand("capture-event-1"));
        var consumeReplay = await reservations.Consume(orderId, new ConsumeReservationCommand("capture-event-1"));
        var secondEvent = await reservations.Consume(orderId, new ConsumeReservationCommand("capture-event-2"));
        var after = Assert.Single((await reservations.Lookup([offerId])).Offers);

        Assert.Equal("consumed", consumed.Status);
        Assert.Equal("consumed", consumeReplay.Status);
        Assert.Equal("reservation_already_consumed", secondEvent.Code);
        Assert.Equal(3, after.OnHand);
        Assert.Equal(0, after.Reserved);
        Assert.Equal(3, after.Available);
    }

    [Fact(SkipUnless = nameof(HasInventoryDatabase), Skip = "Set MODA_TEST_INVENTORY_CONNECTION_STRING to run PostgreSQL adapter tests.")]
    public async Task Concurrent_reservations_cannot_sell_more_than_available_stock()
    {
        await using var database = await PostgresTestSchema.CreateAsync(
            "MODA_TEST_INVENTORY_CONNECTION_STRING", Migrations.Apply);
        var offers = new PostgresOffers(database.DataSource);
        var reservations = new PostgresReservations(database.DataSource, new ReservationOptions(300));
        var offerId = await offers.Create(new CreateOffer(Guid.NewGuid(), "seller-a", "Seller A", new StockTerms(9000, 1)));

        var attempts = new[]
        {
            reservations.Reserve(NewReservation(offerId, 9000)),
            reservations.Reserve(NewReservation(offerId, 9000))
        };
        var results = await Task.WhenAll(attempts);
        var offer = Assert.Single((await reservations.Lookup([offerId])).Offers);

        Assert.Single(results.Where(result => result.Status == "active"));
        Assert.Single(results.Where(result => result.Status == "rejected" && result.Code == "insufficient_stock"));
        Assert.Equal(1, offer.Reserved);
        Assert.Equal(0, offer.Available);
    }

    [Fact(SkipUnless = nameof(HasInventoryDatabase), Skip = "Set MODA_TEST_INVENTORY_CONNECTION_STRING to run PostgreSQL adapter tests.")]
    public async Task Offer_updates_require_the_owning_seller_and_current_version()
    {
        await using var database = await PostgresTestSchema.CreateAsync(
            "MODA_TEST_INVENTORY_CONNECTION_STRING", Migrations.Apply);
        var offers = new PostgresOffers(database.DataSource);
        var reservations = new PostgresReservations(database.DataSource, new ReservationOptions(300));
        var offerId = await offers.Create(new CreateOffer(Guid.NewGuid(), "seller-a", "Seller A", new StockTerms(12500, 5)));

        var otherSellerUpdate = await offers.Update(offerId,
            new EditOffer("seller-b", new StockTerms(9900, 8), Version: 1));
        var ownerUpdate = await offers.Update(offerId,
            new EditOffer("seller-a", new StockTerms(13000, 4), Version: 1));
        var staleVersionUpdate = await offers.Update(offerId,
            new EditOffer("seller-a", new StockTerms(14000, 4), Version: 1));
        var persisted = Assert.Single((await reservations.Lookup([offerId])).Offers);

        Assert.False(otherSellerUpdate);
        Assert.True(ownerUpdate);
        Assert.False(staleVersionUpdate);
        Assert.Equal(13000, persisted.PriceMinor);
        Assert.Equal(4, persisted.OnHand);
        Assert.Equal(2, persisted.Version);
    }

    private static ReservationCommand NewReservation(Guid offerId, long unitPriceMinor) =>
        new(Guid.NewGuid(), [new ReservationLineRequest(Guid.NewGuid(), offerId, 1, unitPriceMinor, "TRY")]);
}
