namespace Moda.Payments;

public sealed record CreatePaymentAttemptRequest(Guid OrderId, string CustomerId, string IdempotencyKey,
    long AmountMinor, string Currency, DateTimeOffset ExpiresAt, PaymentSellerSplit[] SellerSplits,
    long NonSellerAmountMinor = 0);
public sealed record PaymentSellerSplit(Guid SellerOrderId, string SellerId, long AmountMinor);
public sealed record PaymentSellerSplitView(Guid SellerOrderId, string SellerId, long GrossAmountMinor,
    long CommissionAmountMinor, long SellerAmountMinor);
public sealed record PaymentAttemptView(Guid AttemptId, Guid OrderId, string Status, long AmountMinor,
    long NonSellerAmountMinor, string Currency, string Provider, DateTimeOffset ExpiresAt,
    PaymentSellerSplitView[] SellerSplits);
public sealed record PaymentAttemptCreated(PaymentAttemptView Attempt, bool Replayed);
public sealed record PaymentEventInput(string EventId, Guid AttemptId, long AmountMinor, string Currency, string Outcome);
public sealed record LocalCaptureRequest(Guid OrderId);
public sealed record SimulatedPaymentResult(Guid AttemptId, string Status, string EventId);
public sealed record CapturePaymentCommand(Guid AttemptId, string EventId, long AmountMinor, string Currency);
public sealed record PaymentEventResult(string Status, Guid? AttemptId, Guid? OrderId, string? Code);

public sealed class PaymentsFailure(int statusCode, string code, string title, string? detail = null)
    : Exception(detail ?? title)
{
    public int StatusCode { get; } = statusCode;
    public string Code { get; } = code;
    public string Title { get; } = title;
    public string? Detail { get; } = detail;
}

public static class PaymentsProblem
{
    public static IResult From(PaymentsFailure failure) => Results.Problem(
        statusCode: failure.StatusCode,
        title: failure.Title,
        detail: failure.Detail,
        extensions: new Dictionary<string, object?> { ["code"] = failure.Code });
}

internal sealed record PaymentAttemptData(Guid AttemptId, Guid OrderId, string CustomerId, string IdempotencyKey,
    string Fingerprint, long AmountMinor, long NonSellerAmountMinor, string Currency, string Status, DateTimeOffset ExpiresAt);
public sealed record PreparedPaymentEvent(string Status, Guid? AttemptId, Guid? OrderId, string? Code,
    bool ShouldConfirmCheckout);

internal static class PaymentsSerialization
{
    public static readonly System.Text.Json.JsonSerializerOptions Web = new(System.Text.Json.JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };
}
