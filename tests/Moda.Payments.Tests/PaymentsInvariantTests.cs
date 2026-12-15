using Moda.Payments;
using Moda.TestSupport;
using Npgsql;
using Xunit;

namespace Moda.Payments.Tests;

public sealed class PaymentsInvariantTests
{
    private const string WebhookSecret = "test-only-webhook-secret-32-bytes-minimum";

    public static bool HasPaymentsDatabase =>
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MODA_TEST_PAYMENTS_CONNECTION_STRING"));

    [Fact(SkipUnless = nameof(HasPaymentsDatabase), Skip = "Set MODA_TEST_PAYMENTS_CONNECTION_STRING to run PostgreSQL-backed payment tests.")]
    public async Task Attempt_is_idempotent_and_only_one_successful_capture_is_accepted_per_order()
    {
        await using var database = await CreateDatabaseAsync();
        var store = new PaymentsStore(database.DataSource);
        var checkout = new FakeCheckout();
        var application = new PaymentsApplication(store, checkout, WebhookSecret);
        var request = NewAttempt(Guid.NewGuid(), "customer-a", "payment-key-1");

        var created = await application.CreateAttemptAsync(request, request.IdempotencyKey, CancellationToken.None);
        var replay = await application.CreateAttemptAsync(request, request.IdempotencyKey, CancellationToken.None);
        var duplicateAttempt = await Assert.ThrowsAsync<PaymentsFailure>(() => application.CreateAttemptAsync(
            request with { IdempotencyKey = "payment-key-2" }, "payment-key-2", CancellationToken.None));
        var splits = created.Attempt.SellerSplits;

        Assert.False(created.Replayed);
        Assert.True(replay.Replayed);
        Assert.Equal(created.Attempt.AttemptId, replay.Attempt.AttemptId);
        Assert.Equal(2, splits.Length);
        Assert.All(splits, split => Assert.Equal(0, split.CommissionAmountMinor));
        Assert.All(splits, split => Assert.Equal(split.GrossAmountMinor, split.SellerAmountMinor));
        Assert.Equal("payment_attempt_in_progress", duplicateAttempt.Code);

        var captured = new PaymentEventInput("capture-event-1", created.Attempt.AttemptId,
            request.AmountMinor, "TRY", "captured");
        var captureResult = await application.ReceiveEventAsync(captured,
            PaymentsApplication.Sign(captured, WebhookSecret), CancellationToken.None);
        var replayedCapture = await application.ReceiveEventAsync(captured,
            PaymentsApplication.Sign(captured, WebhookSecret), CancellationToken.None);
        var secondCapture = captured with { EventId = "capture-event-2" };
        var duplicateCapture = await application.ReceiveEventAsync(secondCapture,
            PaymentsApplication.Sign(secondCapture, WebhookSecret), CancellationToken.None);
        var persisted = await store.GetAttemptAsync(created.Attempt.AttemptId, CancellationToken.None);
        var anotherAttemptAfterCapture = await Assert.ThrowsAsync<PaymentsFailure>(() => application.CreateAttemptAsync(
            request with { IdempotencyKey = "payment-key-3" }, "payment-key-3", CancellationToken.None));

        Assert.Equal("processed", captureResult.Status);
        Assert.Equal("processed", replayedCapture.Status);
        Assert.Equal("duplicate", duplicateCapture.Status);
        Assert.Equal("payment_attempt_in_progress", anotherAttemptAfterCapture.Code);
        Assert.Equal(1, checkout.ConfirmCalls);
        Assert.Equal("captured", Assert.IsType<PaymentAttemptView>(persisted).Status);
    }

    [Fact(SkipUnless = nameof(HasPaymentsDatabase), Skip = "Set MODA_TEST_PAYMENTS_CONNECTION_STRING to run PostgreSQL-backed payment tests.")]
    public async Task Late_success_after_failure_enters_reconciliation_without_confirming_checkout()
    {
        await using var database = await CreateDatabaseAsync();
        var store = new PaymentsStore(database.DataSource);
        var checkout = new FakeCheckout();
        var application = new PaymentsApplication(store, checkout, WebhookSecret);
        var request = NewAttempt(Guid.NewGuid(), "customer-b", "payment-key-late");
        var attempt = await application.CreateAttemptAsync(request, request.IdempotencyKey, CancellationToken.None);
        var failed = new PaymentEventInput("failure-event", attempt.Attempt.AttemptId,
            request.AmountMinor, "TRY", "failed");
        await application.ReceiveEventAsync(failed, PaymentsApplication.Sign(failed, WebhookSecret), CancellationToken.None);

        var lateCapture = new PaymentEventInput("late-capture-event", attempt.Attempt.AttemptId,
            request.AmountMinor, "TRY", "captured");
        var failure = await Assert.ThrowsAsync<PaymentsFailure>(() => application.ReceiveEventAsync(
            lateCapture, PaymentsApplication.Sign(lateCapture, WebhookSecret), CancellationToken.None));
        var persisted = await store.GetAttemptAsync(attempt.Attempt.AttemptId, CancellationToken.None);

        Assert.Equal("late_capture_after_failure", failure.Code);
        Assert.Equal("reconciliation_required", Assert.IsType<PaymentAttemptView>(persisted).Status);
        Assert.Equal(0, checkout.ConfirmCalls);
    }

    [Fact]
    public async Task Invalid_signature_is_rejected_before_database_or_checkout_access()
    {
        await using var dataSource = NpgsqlDataSource.Create(
            "Host=127.0.0.1;Database=does-not-connect;Username=unused;Timeout=1");
        var checkout = new FakeCheckout();
        var application = new PaymentsApplication(new PaymentsStore(dataSource), checkout, WebhookSecret);
        var input = new PaymentEventInput("unknown-event", Guid.NewGuid(), 10000, "TRY", "captured");

        var failure = await Assert.ThrowsAsync<PaymentsFailure>(() => application.ReceiveEventAsync(
            input, "sha256=00", CancellationToken.None));

        Assert.Equal("invalid_payment_signature", failure.Code);
        Assert.Equal(0, checkout.ConfirmCalls);
    }

    [Fact]
    public async Task Seller_split_mismatch_is_rejected_before_persistence()
    {
        await using var dataSource = NpgsqlDataSource.Create(
            "Host=127.0.0.1;Database=does-not-connect;Username=unused;Timeout=1");
        var application = new PaymentsApplication(new PaymentsStore(dataSource), new FakeCheckout(), WebhookSecret);
        var request = NewAttempt(Guid.NewGuid(), "customer-c", "payment-key-mismatch") with
        {
            AmountMinor = 51000
        };

        var failure = await Assert.ThrowsAsync<PaymentsFailure>(() => application.CreateAttemptAsync(
            request, request.IdempotencyKey, CancellationToken.None));

        Assert.Equal("seller_split_total_mismatch", failure.Code);
    }

    private static Task<PostgresTestSchema> CreateDatabaseAsync() => PostgresTestSchema.CreateAsync(
        "MODA_TEST_PAYMENTS_CONNECTION_STRING",
        database => PostgresTestSchema.ApplyServiceMigrationsAsync(
            database, typeof(PaymentsStore).Assembly, "Moda.Payments.PaymentsMigrations"));

    private static CreatePaymentAttemptRequest NewAttempt(Guid orderId, string customerId, string key) =>
        new(orderId, customerId, key, 52000, "TRY", DateTimeOffset.UtcNow.AddMinutes(5),
            [
                new PaymentSellerSplit(Guid.NewGuid(), "seller-a", 20000),
                new PaymentSellerSplit(Guid.NewGuid(), "seller-b", 20000)
            ], NonSellerAmountMinor: 12000);

    private sealed class FakeCheckout : ICheckoutPaymentsClient
    {
        public int ConfirmCalls { get; private set; }

        public Task<(bool Success, int StatusCode, string? Code)> ConfirmAsync(Guid orderId,
            CapturePaymentCommand command, CancellationToken cancellationToken)
        {
            ConfirmCalls++;
            return Task.FromResult<(bool, int, string?)>((true, 200, null));
        }
    }
}
