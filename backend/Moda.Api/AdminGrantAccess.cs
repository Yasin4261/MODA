using System.Security.Claims;
using System.Text.Json;

record AdminGrantClaim(string Capability, string ScopeType, string ScopeId);

interface IAdminGrantAuthorization
{
    bool Has(ClaimsPrincipal user, string capability, string scopeType = "global", string scopeId = "*");
    bool HasGlobal(ClaimsPrincipal user, string capability);
    HashSet<string> ScopedIds(ClaimsPrincipal user, string capability, string scopeType);
}

sealed class ClaimsAdminGrantAuthorization : IAdminGrantAuthorization
{
    public bool Has(ClaimsPrincipal user, string capability, string scopeType = "global", string scopeId = "*") =>
        AdminGrantAccess.Has(user, capability, scopeType, scopeId);

    public bool HasGlobal(ClaimsPrincipal user, string capability) => AdminGrantAccess.HasGlobal(user, capability);

    public HashSet<string> ScopedIds(ClaimsPrincipal user, string capability, string scopeType) =>
        AdminGrantAccess.ScopedIds(user, capability, scopeType);
}

static class AdminGrantAccess
{
    private const string ClaimType = "moda:admin-grant";

    public static bool Has(ClaimsPrincipal user, string capability, string scopeType = "global", string scopeId = "*") =>
        Grants(user).Any(grant => grant.Capability == capability &&
            (grant.ScopeType == "global" && grant.ScopeId == "*" ||
             grant.ScopeType == scopeType && grant.ScopeId == scopeId));

    public static bool HasGlobal(ClaimsPrincipal user, string capability) =>
        Grants(user).Any(grant => grant.Capability == capability && grant.ScopeType == "global" && grant.ScopeId == "*");

    public static HashSet<string> ScopedIds(ClaimsPrincipal user, string capability, string scopeType) =>
        Grants(user).Where(grant => grant.Capability == capability && grant.ScopeType == scopeType)
            .Select(grant => grant.ScopeId).ToHashSet(StringComparer.Ordinal);

    private static IEnumerable<AdminGrantClaim> Grants(ClaimsPrincipal user)
    {
        foreach (var claim in user.FindAll(ClaimType))
        {
            AdminGrantClaim? grant;
            try { grant = JsonSerializer.Deserialize<AdminGrantClaim>(claim.Value); }
            catch (JsonException) { continue; }
            if (grant is not null) yield return grant;
        }
    }
}
