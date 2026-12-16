using System.Diagnostics;

namespace Moda.Checkout;

public sealed class ReservationWorker(
    PostgresCheckoutStore store,
    IInventoryClient inventory,
    CheckoutApplication checkout,
    CheckoutOptions options,
    ILogger<ReservationWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var nextExpiryReconciliation = DateTimeOffset.MinValue;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                for (var processed = 0; processed < 20; processed++)
                {
                    var work = await store.ClaimReservationAsync(options.WorkerLeaseSeconds, stoppingToken);
                    if (work is null) break;
                    await ProcessReservationAsync(work, stoppingToken);
                }

                if (DateTimeOffset.UtcNow >= nextExpiryReconciliation)
                {
                    await ReconcileExpiredAsync(stoppingToken);
                    nextExpiryReconciliation = DateTimeOffset.UtcNow.AddSeconds(5);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogError("Checkout background pass failed ({ExceptionType}).", exception.GetType().Name);
            }

            try { await Task.Delay(TimeSpan.FromMilliseconds(options.WorkerPollMilliseconds), stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }

    private async Task ProcessReservationAsync(PendingReservationWork work, CancellationToken cancellationToken)
    {
        var startedAt = Stopwatch.GetTimestamp();
        var outcome = "retry";
        using var activity = ReservationWorkerTelemetry.Start(work);
        try
        {
            var result = await inventory.GetReservationByOrderAsync(work.OrderId, cancellationToken);
            if (result is null || string.Equals(result.Status, "pending", StringComparison.OrdinalIgnoreCase))
            {
                var failure = await checkout.ValidateReservationCommandAsync(work.Command, cancellationToken);
                if (failure is not null)
                {
                    await store.FailReservationAsync(work.OrderId, failure, cancellationToken);
                    outcome = "rejected";
                    logger.LogInformation("Pre-reservation checks rejected order {OrderId} with code {FailureCode}.",
                        work.OrderId, failure);
                    return;
                }
                result = await inventory.ReserveAsync(work.Command, cancellationToken);
            }
            if (result.Code == "idempotency_key_reused")
            {
                await store.FailReservationAsync(work.OrderId, "reservation_conflict", cancellationToken);
                outcome = "conflict";
                logger.LogError("Inventory idempotency fingerprint conflicted for order {OrderId}.", work.OrderId);
                return;
            }
            if (!MatchesCommand(work.Command, result))
                throw new InvalidOperationException("Inventory reservation result did not match the stored order command.");
            await store.CompleteReservationAsync(work.OrderId, result, cancellationToken);
            outcome = string.Equals(result.Status, "active", StringComparison.OrdinalIgnoreCase)
                ? "completed"
                : "rejected";
        }
        catch (CheckoutFailure failure) when (failure.StatusCode is 400 or 409)
        {
            await store.FailReservationAsync(work.OrderId, failure.Code, cancellationToken);
            outcome = failure.StatusCode == 409 ? "conflict" : "rejected";
            logger.LogWarning("Inventory rejected reservation for order {OrderId} with code {FailureCode}.", work.OrderId, failure.Code);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            outcome = "cancelled";
            throw;
        }
        catch (Exception exception)
        {
            await store.RetryReservationAsync(work.OrderId, exception.GetType().Name, cancellationToken);
            outcome = "retry";
            logger.LogWarning("Reservation delivery will retry for order {OrderId} after {ExceptionType}.",
                work.OrderId, exception.GetType().Name);
        }
        finally
        {
            ReservationWorkerTelemetry.Record(outcome, Stopwatch.GetElapsedTime(startedAt).TotalSeconds);
        }
    }

    private async Task ReconcileExpiredAsync(CancellationToken cancellationToken)
    {
        var candidates = await store.FindExpiredOrderCandidatesAsync(100, cancellationToken);
        foreach (var orderId in candidates)
        {
            try
            {
                var reservation = await inventory.GetReservationByOrderAsync(orderId, cancellationToken);
                if (reservation is null) continue;
                if (string.Equals(reservation.Status, "expired", StringComparison.OrdinalIgnoreCase))
                {
                    await store.MarkOrderExpiredAsync(orderId, reservation.ReservationId, cancellationToken);
                    logger.LogInformation("Reconciled expired reservation for order {OrderId}.", orderId);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                logger.LogWarning("Reservation expiry reconciliation will retry for order {OrderId} after {ExceptionType}.",
                    orderId, exception.GetType().Name);
            }
        }
    }

    private static bool MatchesCommand(ReservationCommand command, ReservationResult result)
    {
        if (command.OrderId != result.OrderId) return false;
        if (result.Status is "rejected" or "pending") return true;
        if (result.Lines.Length != command.Lines.Length) return false;
        var actual = result.Lines.ToDictionary(line => line.OrderItemId);
        foreach (var expected in command.Lines)
        {
            if (!actual.TryGetValue(expected.OrderItemId, out var line) ||
                line.OfferId != expected.OfferId || line.Quantity != expected.Quantity ||
                line.UnitPriceMinor != expected.ExpectedUnitPriceMinor ||
                !string.Equals(line.Currency, expected.Currency, StringComparison.Ordinal))
                return false;
        }
        return true;
    }
}
