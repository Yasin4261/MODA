namespace Moda.Payments;

internal static class AdminCaseReferenceRules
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
