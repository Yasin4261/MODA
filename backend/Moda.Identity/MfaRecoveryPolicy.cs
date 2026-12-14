using System.Collections.Frozen;

namespace Moda.Identity;

public static class MfaRecoveryPolicy
{
    public const int MaxAttempts = 5;

    public static readonly FrozenSet<string> VerificationMethods = new[]
    {
        "in_person_id_review",
        "on_file_phone_callback",
        "existing_account_records"
    }.ToFrozenSet(StringComparer.Ordinal);
}
