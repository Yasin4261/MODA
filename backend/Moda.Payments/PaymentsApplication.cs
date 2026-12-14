using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Moda.Payments;

public sealed class PaymentsApplication(PaymentsStore store, ICheckoutPaymentsClient checkout, string webhookSecret)
{
    public async Task<PaymentAttemptCreated> CreateAttemptAsync(CreatePaymentAttemptRequest input,
        string? headerIdempotencyKey, CancellationToken cancellationToken)
    {
        if (input is null || input.OrderId == Guid.Empty || string.IsNullOrWhiteSpace(input.CustomerId) ||
            input.CustomerId.Length > 450 || input.CustomerId.Any(char.IsControl))
            throw new PaymentsFailure(400, "invalid_payment_attempt", "A valid order and customer are required.");
        if (string.IsNullOrWhiteSpace(input.IdempotencyKey) || input.IdempotencyKey.Length > 128 ||
            input.IdempotencyKey.Trim() != input.IdempotencyKey || input.IdempotencyKey.Any(char.IsControl) ||
            !string.Equals(input.IdempotencyKey, headerIdempotencyKey, StringComparison.Ordinal))
            throw new PaymentsFailure(400, "invalid_idempotency_key", "The request and Idempotency-Key header must contain the same printable key.");
        if (input.AmountMinor <= 0 || !string.Equals(input.Currency, "TRY", StringComparison.Ordinal) ||
            input.ExpiresAt <= DateTimeOffset.UtcNow)
            throw new PaymentsFailure(400, "invalid_payment_amount", "Payment attempts require a positive TRY amount and future reservation expiry.");
        if (input.SellerSplits is not { Length: > 0 and <= 100 } ||
            input.SellerSplits.Any(split => split.SellerOrderId == Guid.Empty || string.IsNullOrWhiteSpace(split.SellerId) ||
                split.SellerId.Length > 64 || split.SellerId.Any(char.IsControl) || split.AmountMinor <= 0) ||
            input.SellerSplits.Select(split => split.SellerOrderId).Distinct().Count() != input.SellerSplits.Length)
            throw new PaymentsFailure(400, "invalid_seller_splits", "Each seller order requires one positive split.");

        long sellerTotal;
        try { sellerTotal = input.SellerSplits.Aggregate(0L, (sum, split) => checked(sum + split.AmountMinor)); }
        catch (OverflowException)
        {
            throw new PaymentsFailure(400, "invalid_payment_amount", "Seller split totals exceed the supported payment amount.");
        }
        long allocatedTotal;
        try { allocatedTotal = checked(sellerTotal + input.NonSellerAmountMinor); }
        catch (OverflowException)
        {
            throw new PaymentsFailure(400, "invalid_payment_amount", "Seller and non-seller totals exceed the supported payment amount.");
        }
        if (input.NonSellerAmountMinor < 0 || allocatedTotal != input.AmountMinor)
            throw new PaymentsFailure(400, "seller_split_total_mismatch", "Seller splits and non-seller totals must add up to the order total.");

        var fingerprint = Fingerprint(input);
        return await store.CreateAttemptAsync(input, fingerprint, cancellationToken);
    }

    public async Task<PaymentEventResult> ReceiveEventAsync(PaymentEventInput input, string? signature,
        CancellationToken cancellationToken)
    {
        if (input is null || string.IsNullOrWhiteSpace(input.EventId) || input.EventId.Length > 160 ||
            input.EventId.Any(char.IsControl) || input.AttemptId == Guid.Empty || input.AmountMinor < 0 ||
            string.IsNullOrWhiteSpace(input.Currency) || input.Currency.Length > 8 || input.Currency.Any(char.IsControl))
            throw new PaymentsFailure(400, "invalid_payment_event", "The signed payment event is missing required fields.");
        if (input.Outcome is not ("captured" or "failed"))
            throw new PaymentsFailure(400, "unsupported_payment_event", "Only captured and failed events are accepted in the local simulator.");
        if (!VerifySignature(input, signature))
            throw new PaymentsFailure(401, "invalid_payment_signature", "The payment event signature is invalid.");

        var payloadHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Canonical(input))));
        var prepared = await store.PrepareEventAsync(input, payloadHash, cancellationToken);
        if (prepared.Status == "not_found")
            throw new PaymentsFailure(404, prepared.Code ?? "payment_attempt_not_found", "The payment attempt was not found.");
        if (!prepared.ShouldConfirmCheckout)
        {
            if (prepared.Status == "rejected")
            {
                var status = prepared.Code == "amount_or_currency_mismatch" ? 422 : 409;
                throw new PaymentsFailure(status, prepared.Code ?? "payment_event_rejected", "The payment event was rejected.");
            }
            return new(prepared.Status, prepared.AttemptId, prepared.OrderId, prepared.Code);
        }

        var confirmation = await checkout.ConfirmAsync(prepared.OrderId!.Value,
            new CapturePaymentCommand(input.AttemptId, input.EventId, input.AmountMinor, input.Currency), cancellationToken);
        if (confirmation.Success)
            return await store.CompleteEventAsync(input, true, null, cancellationToken);

        var result = await store.CompleteEventAsync(input, false,
            confirmation.Code ?? "order_not_payable", cancellationToken);
        throw new PaymentsFailure(confirmation.StatusCode is >= 400 and < 500 ? 409 : 503,
            result.Code ?? "order_not_payable", "The capture could not be applied to the reserved order.");
    }

    public async Task<SimulatedPaymentResult> SimulateCaptureAsync(Guid orderId, Guid attemptId,
        CancellationToken cancellationToken)
    {
        var attempt = await store.GetAttemptAsync(attemptId, cancellationToken);
        if (attempt is null || attempt.OrderId != orderId)
            throw new PaymentsFailure(404, "payment_attempt_not_found", "The payment attempt was not found for this order.");

        var input = new PaymentEventInput("local-sim-" + attemptId.ToString("N") + "-capture", attemptId,
            attempt.AmountMinor, attempt.Currency, "captured");
        var result = await ReceiveEventAsync(input, Sign(input), cancellationToken);
        return new(attemptId, result.Status, input.EventId);
    }

    public async Task<SimulatedPaymentResult> SimulateFailureAsync(Guid orderId, Guid attemptId,
        CancellationToken cancellationToken)
    {
        var attempt = await store.GetAttemptAsync(attemptId, cancellationToken);
        if (attempt is null || attempt.OrderId != orderId)
            throw new PaymentsFailure(404, "payment_attempt_not_found", "The payment attempt was not found for this order.");

        var input = new PaymentEventInput("local-sim-" + attemptId.ToString("N") + "-failure", attemptId,
            attempt.AmountMinor, attempt.Currency, "failed");
        var result = await ReceiveEventAsync(input, Sign(input), cancellationToken);
        return new(attemptId, result.Status, input.EventId);
    }

    public static string Canonical(PaymentEventInput input) => string.Join('\n',
        input.EventId,
        input.AttemptId.ToString("D"),
        input.AmountMinor.ToString(CultureInfo.InvariantCulture),
        input.Currency,
        input.Outcome);

    public static string Sign(PaymentEventInput input, string secret) => "sha256=" + Convert.ToHexString(
        HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(Canonical(input)))).ToLowerInvariant();

    private string Sign(PaymentEventInput input) => Sign(input, webhookSecret);

    private bool VerifySignature(PaymentEventInput input, string? signature)
    {
        if (string.IsNullOrWhiteSpace(signature) || !signature.StartsWith("sha256=", StringComparison.Ordinal)) return false;
        byte[] provided;
        try { provided = Convert.FromHexString(signature[7..]); }
        catch (FormatException) { return false; }
        var expected = HMACSHA256.HashData(Encoding.UTF8.GetBytes(webhookSecret), Encoding.UTF8.GetBytes(Canonical(input)));
        return provided.Length == expected.Length && CryptographicOperations.FixedTimeEquals(provided, expected);
    }

    private static string Fingerprint(CreatePaymentAttemptRequest input)
    {
        var canonical = new StringBuilder()
            .Append(input.OrderId.ToString("N")).Append('\n')
            .Append(input.CustomerId).Append('\n')
            .Append(input.AmountMinor.ToString(CultureInfo.InvariantCulture)).Append('|').Append(input.Currency).Append('\n')
            .Append(input.ExpiresAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        foreach (var split in input.SellerSplits.OrderBy(split => split.SellerOrderId))
            canonical.Append('\n').Append(split.SellerOrderId.ToString("N")).Append('|')
                .Append(split.SellerId).Append('|').Append(split.AmountMinor.ToString(CultureInfo.InvariantCulture));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical.ToString())));
    }
}
