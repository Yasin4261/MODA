namespace Moda.Payments;

public sealed record PaymentOrderTimelineAttempt(Guid AttemptId, string Status, long AmountMinor,
    string Currency, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, DateTimeOffset? CapturedAt);
public sealed record PaymentOrderTimelineEvent(Guid AttemptId, string Outcome, string Status,
    DateTimeOffset ReceivedAt, DateTimeOffset? ProcessedAt);
public sealed record PaymentOrderTimeline(IReadOnlyList<PaymentOrderTimelineAttempt> Attempts,
    IReadOnlyList<PaymentOrderTimelineEvent> Events);
public sealed record AdminOrderTimelineRequestContext(bool RequestMarkerPresent, string? ActorId,
    string? ActorType, string? Capability, string? CaseReference, string? ReasonCode, string? CorrelationId);
public sealed record AdminOrderTimelineAuditContext(string ActorId, string ActorType, Guid OrderId,
    string CaseReference, string ReasonCode, string CorrelationId);

public sealed class AdminPaymentOrderTimelineApplication(PaymentsStore store)
{
    public const string Capability = "orders.timeline.read";
    public const string SyntheticReview = "synthetic_order_timeline_review";
    public const string InvalidCaseContext = "invalid_case_context";
    public const string InvalidReasonCode = "invalid_reason_code";
    public const string MissingRequestMarker = "missing_request_marker";
    public const string DeniedRoleOrGrant = "denied_role_or_grant";

    public async Task<PaymentOrderTimeline> ReadAsync(Guid orderId,
        AdminOrderTimelineRequestContext context, CancellationToken cancellationToken)
    {
        var denial = GetDenial(context);
        if (denial is not null)
        {
            await RecordDeniedReadAsync(orderId, context, denial, cancellationToken);
            var status = denial is MissingRequestMarker or DeniedRoleOrGrant ? 403 : 400;
            throw new PaymentsFailure(status, denial, "The order timeline read request is invalid or unauthorized.");
        }

        return await store.ReadAdminOrderTimelineAsync(orderId, ToAudit(context, orderId), cancellationToken);
    }

    public Task RecordDeniedReadAsync(Guid orderId, AdminOrderTimelineRequestContext context,
        string reasonCode, CancellationToken cancellationToken)
    {
        var reason = IsDeniedReasonCode(reasonCode) ? reasonCode : InvalidReasonCode;
        return store.RecordAdminOrderTimelineAuditAsync(ToAudit(context, orderId, reason), "denied", 0,
            cancellationToken);
    }

    private static string? GetDenial(AdminOrderTimelineRequestContext context)
    {
        if (!context.RequestMarkerPresent) return MissingRequestMarker;
        if (!IsValidActor(context.ActorId) || context.ActorType != "admin" || context.Capability != Capability)
            return DeniedRoleOrGrant;
        if (!IsValidCaseReference(context.CaseReference)) return InvalidCaseContext;
        if (context.ReasonCode != SyntheticReview) return InvalidReasonCode;
        return null;
    }

    public static bool IsValidCaseReference(string? value) =>
        value is { Length: >= 3 and <= 64 } && IsAsciiAlphaNumeric(value[0]) && IsAsciiAlphaNumeric(value[^1]) &&
        value.All(character => IsAsciiAlphaNumeric(character) || character is '-' or '_' or '.');

    private static bool IsDeniedReasonCode(string? value) => value is InvalidCaseContext or InvalidReasonCode or
        MissingRequestMarker or DeniedRoleOrGrant;

    private static bool IsValidActor(string? value) =>
        value is { Length: > 0 and <= 450 } && !value.Any(char.IsControl);

    private static bool IsAsciiAlphaNumeric(char value) =>
        value is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9';

    private static AdminOrderTimelineAuditContext ToAudit(AdminOrderTimelineRequestContext context,
        Guid orderId, string? reasonCode = null)
    {
        var actorId = IsValidActor(context.ActorId) ? context.ActorId! : "unknown";
        var actorType = context.ActorType is "admin" or "seller" or "customer" or "other"
            ? context.ActorType!
            : "other";
        var caseReference = IsValidCaseReference(context.CaseReference) ? context.CaseReference! : "missing-case";
        var correlationId = context.CorrelationId is { Length: > 0 and <= 128 } && !context.CorrelationId.Any(char.IsControl)
            ? context.CorrelationId
            : Guid.NewGuid().ToString("N");
        return new(actorId, actorType, orderId, caseReference,
            reasonCode ?? context.ReasonCode ?? InvalidReasonCode, correlationId);
    }
}
