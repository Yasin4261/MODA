using System.Text;
using Npgsql;

internal static class ServiceSecrets
{
    private const int MinimumSecretBytes = 32;

    private static readonly HashSet<string> LocalDefaults = new(StringComparer.Ordinal)
    {
        "moda-local",
        "inventory-local",
        "identity-local",
        "checkout-local",
        "payments-local",
        "fulfillment-local",
        "promotions-local",
        "engagement-local",
        "local-engagement-key",
        "local-inventory-key",
        "local-identity-key",
        "local-identity-service-key",
        "local-checkout-key",
        "local-checkout-service-key",
        "local-promotions-key",
        "local-fulfillment-key",
        "local-payments-key",
        "local-payments-service-key",
        "local-checkout-admin-gateway-key-please-rotate-0001",
        "local-payments-admin-gateway-key-please-rotate-0001",
        "local-fulfillment-admin-key-please-rotate-0001",
        "local-checkout-promotions-read-key-please-rotate-0001",
        "local-payments-webhook-secret-please-rotate-0001",
    };

    public static string Require(string name, string? value, bool isDevelopment,
        bool requireMinimumLengthInDevelopment = false)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new InvalidOperationException($"{name} is required.");

        var byteCount = Encoding.UTF8.GetByteCount(value);
        if (!isDevelopment && (byteCount < MinimumSecretBytes || LocalDefaults.Contains(value)))
            throw new InvalidOperationException(
                $"{name} must be a non-local secret of at least 32 UTF-8 bytes outside Development.");
        if (requireMinimumLengthInDevelopment && byteCount < MinimumSecretBytes)
            throw new InvalidOperationException($"{name} must contain at least 32 UTF-8 bytes.");

        return value;
    }

    public static string RequireWithDevelopmentDefault(string name, string? value, string developmentDefault,
        bool isDevelopment, bool requireMinimumLengthInDevelopment = false)
    {
        if (string.IsNullOrWhiteSpace(value))
            value = isDevelopment ? developmentDefault : null;
        return Require(name, value, isDevelopment, requireMinimumLengthInDevelopment);
    }

    public static void RequireDistinct(bool isDevelopment, params (string Name, string Value)[] secrets)
    {
        if (isDevelopment) return;

        var seen = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, value) in secrets)
        {
            if (seen.TryGetValue(value, out var previousName))
                throw new InvalidOperationException($"{name} must differ from {previousName} outside Development.");
            seen.Add(value, name);
        }
    }

    public static string RequireDatabasePassword(string connectionString, bool isDevelopment)
    {
        var password = new NpgsqlConnectionStringBuilder(connectionString).Password;
        return Require("ConnectionStrings:Store password", password, isDevelopment);
    }
}
