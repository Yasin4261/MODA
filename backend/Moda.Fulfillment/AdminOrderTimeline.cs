namespace Moda.Fulfillment;

public sealed class AdminOrderTimelineApplication(IFulfillmentStore store)
{
    public const string Capability = "orders.timeline.read";
    public const string SyntheticReview = "synthetic_order_timeline_review";
    public const string InvalidCaseContext = "invalid_case_context";
    public const string InvalidReasonCode = "invalid_reason_code";
    public const string MissingRequestMarker = "missing_request_marker";
    public const string DeniedRoleOrGrant = "denied_role_or_grant";
    public const string MissingVerifiedOrderProvenance = "missing_verified_order_provenance";

    public async Task<FulfillmentOrderTimeline?> ReadAsync(Guid orderId,
        AdminOrderTimelineRequestContext context, CancellationToken cancellationToken)
    {
        var denial = GetDenial(context);
        if (denial is not null)
        {
            await RecordDeniedReadAsync(orderId, context, denial, cancellationToken);
            var status = denial is MissingRequestMarker or DeniedRoleOrGrant or MissingVerifiedOrderProvenance ? 403 : 400;
            throw new FulfillmentFailure(status, denial,
                "The order timeline read request is invalid or unauthorized.");
        }
        return await store.ReadAdminOrderTimelineAsync(orderId, ToAudit(context, orderId), cancellationToken);
    }

    public Task RecordDeniedReadAsync(Guid orderId, AdminOrderTimelineRequestContext context,
        string reasonCode, CancellationToken cancellationToken)
    {
        var safeReason = IsDeniedReasonCode(reasonCode) ? reasonCode : InvalidReasonCode;
        return store.RecordAdminOrderTimelineAuditAsync(ToAudit(context, orderId, safeReason), "denied", 0,
            cancellationToken);
    }

    private static string? GetDenial(AdminOrderTimelineRequestContext context)
    {
        if (!context.RequestMarkerPresent) return MissingRequestMarker;
        if (!IsValidActor(context.ActorId) || context.ActorType != "admin" || context.Capability != Capability)
            return DeniedRoleOrGrant;
        if (!IsValidCaseReference(context.CaseReference))
            return InvalidCaseContext;
        if (context.ReasonCode != SyntheticReview) return InvalidReasonCode;
        if (!context.CheckoutVerifiedSynthetic) return MissingVerifiedOrderProvenance;
        return null;
    }

    private static bool IsDeniedReasonCode(string? value) => value is InvalidCaseContext or InvalidReasonCode or
        MissingRequestMarker or DeniedRoleOrGrant or MissingVerifiedOrderProvenance;

    private static bool IsValidActor(string? value) =>
        value is { Length: > 0 and <= 450 } && !value.Any(char.IsControl);

    private static bool IsValidCaseReference(string? value) => FulfillmentCaseReferenceRules.IsValid(value);

    private static AdminOrderTimelineAuditContext ToAudit(AdminOrderTimelineRequestContext context,
        Guid orderId, string? reasonCode = null)
    {
        var actorId = IsValidActor(context.ActorId) ? context.ActorId! : "unknown";
        var actorType = context.ActorType is "admin" or "seller" or "customer" or "other"
            ? context.ActorType!
            : "other";
        var caseReference = IsValidCaseReference(context.CaseReference)
            ? context.CaseReference!
            : "missing-case";
        var correlationId = context.CorrelationId is { Length: > 0 and <= 128 } && !context.CorrelationId.Any(char.IsControl)
            ? context.CorrelationId
            : Guid.NewGuid().ToString("N");
        return new(actorId, actorType, orderId, caseReference,
            reasonCode ?? context.ReasonCode ?? InvalidReasonCode, correlationId);
    }
}

internal static class FulfillmentCaseReferenceRules
{
    public static bool IsValid(string? value) =>
        value is { Length: >= 3 and <= 64 } && IsAsciiAlphaNumeric(value[0]) && IsAsciiAlphaNumeric(value[^1]) &&
        value.All(character => IsAsciiAlphaNumeric(character) || character is '-' or '_' or '.') &&
        !ContainsPaymentNumberLikeSequence(value);

    private static bool ContainsPaymentNumberLikeSequence(string value)
    {
        var sequenceDigits = 0;
        for (var index = 0; index < value.Length; index++)
        {
            var character = value[index];
            if (IsAsciiDigit(character))
            {
                if (++sequenceDigits >= 12) return true;
                continue;
            }

            if ((character is '-' or '_' or '.') && index > 0 && index + 1 < value.Length &&
                IsAsciiDigit(value[index - 1]) && IsAsciiDigit(value[index + 1])) continue;
            sequenceDigits = 0;
        }

        return false;
    }

    private static bool IsAsciiAlphaNumeric(char value) =>
        value is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9';

    private static bool IsAsciiDigit(char value) => value is >= '0' and <= '9';
}
