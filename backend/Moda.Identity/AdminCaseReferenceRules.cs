namespace Moda.Identity;

internal static class IdentityCaseReferenceRules
{
    public static bool IsAdminCustomerReference(string? value) =>
        value is { Length: >= 3 and <= 64 } &&
        value.All(character => IsAsciiAlphaNumeric(character) || character is '-' or '_' or '.' or ':' or '/') &&
        !ContainsPaymentNumberLikeSequence(value);

    public static bool IsMfaRecoveryReference(string? value, int maximumLength) =>
        HasMfaReferenceSyntax(value, maximumLength) && !ContainsPaymentNumberLikeSequence(value!);

    // Evidence references follow the existing MFA policy; the card-like case-reference
    // rule intentionally does not apply to this separate evidence identifier.
    public static bool IsMfaVerificationReference(string? value, int maximumLength) =>
        HasMfaReferenceSyntax(value, maximumLength);

    public static string NormalizeAdminCustomerReference(string? value) =>
        IsAdminCustomerReference(value) ? value! : "missing-case";

    public static string NormalizeMfaRecoveryReference(string? value) =>
        IsMfaRecoveryReference(value, 64) ? value! : "missing-case";

    private static bool HasMfaReferenceSyntax(string? value, int maximumLength) =>
        value is { Length: > 0 } && value.Length <= maximumLength && IsAsciiAlphaNumeric(value[0]) &&
        value.All(character => IsAsciiAlphaNumeric(character) || character is '-' or '_' or '.' or ':' or '/');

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
