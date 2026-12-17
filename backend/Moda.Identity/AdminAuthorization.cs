namespace Moda.Identity;

public static class AdminCapabilities
{
    public const string IdentitySellersRead = "identity.sellers.read";
    public const string IdentitySellersDecide = "identity.sellers.decide";
    public const string IdentitySellersStatus = "identity.sellers.status";
    public const string IdentityGrantsManage = "identity.grants.manage";
    public const string IdentityAuditRead = "identity.audit.read";
    public const string CatalogProductsRead = "catalog.products.read";
    public const string CatalogProductsCreate = "catalog.products.create";
    public const string CatalogProductsEdit = "catalog.products.edit";
    public const string CatalogProductsPublish = "catalog.products.publish";
    public const string CatalogAuditRead = "catalog.audit.read";
    public const string IdentityMfaRecover = "identity.mfa.recover";
    public const string IdentityCustomersRead = "identity.customers.read";
    public const string IdentityCustomersStatus = "identity.customers.status";
    public const string PaymentsSettlementsSimulate = "payments.settlements.simulate";
    public const string PaymentsReconciliationRead = "payments.reconciliation.read";
    public const string PaymentsAuditRead = "payments.audit.read";
    public const string FulfillmentReturnsRead = "fulfillment.returns.read";
    public const string FulfillmentAuditRead = "fulfillment.audit.read";
    public const string EngagementReviewsModerate = "engagement.reviews.moderate";
    public const string OrdersTimelineRead = "orders.timeline.read";

    private static readonly IReadOnlyDictionary<string, AdminCapabilityDefinition> Registry =
        new Dictionary<string, AdminCapabilityDefinition>(StringComparer.Ordinal)
        {
            [IdentitySellersRead] = new(IdentitySellersRead, [AdminScopes.Global, AdminScopes.Seller], true),
            [IdentitySellersDecide] = new(IdentitySellersDecide, [AdminScopes.Global, AdminScopes.Seller], true),
            [IdentitySellersStatus] = new(IdentitySellersStatus, [AdminScopes.Global, AdminScopes.Seller], true),
            [IdentityGrantsManage] = new(IdentityGrantsManage, [AdminScopes.Global], true),
            [IdentityAuditRead] = new(IdentityAuditRead, [AdminScopes.Global, AdminScopes.Seller], true),
            [CatalogProductsRead] = new(CatalogProductsRead, [AdminScopes.Global, AdminScopes.Product], true),
            [CatalogProductsCreate] = new(CatalogProductsCreate, [AdminScopes.Global], true),
            [CatalogProductsEdit] = new(CatalogProductsEdit, [AdminScopes.Global, AdminScopes.Product], true),
            [CatalogProductsPublish] = new(CatalogProductsPublish, [AdminScopes.Global, AdminScopes.Product], true),
            [CatalogAuditRead] = new(CatalogAuditRead, [AdminScopes.Global, AdminScopes.Product], true),
            [IdentityMfaRecover] = new(IdentityMfaRecover, [AdminScopes.Account], true),
            [IdentityCustomersRead] = new(IdentityCustomersRead, [AdminScopes.Global, AdminScopes.Account], true),
            [IdentityCustomersStatus] = new(IdentityCustomersStatus, [AdminScopes.Global, AdminScopes.Account], true),
            [PaymentsSettlementsSimulate] = new(PaymentsSettlementsSimulate, [AdminScopes.Global], true),
            [PaymentsReconciliationRead] = new(PaymentsReconciliationRead, [AdminScopes.Global], true),
            [PaymentsAuditRead] = new(PaymentsAuditRead, [AdminScopes.Global], true),
            [FulfillmentReturnsRead] = new(FulfillmentReturnsRead, [AdminScopes.Global], true),
            [FulfillmentAuditRead] = new(FulfillmentAuditRead, [AdminScopes.Global], true),
            [EngagementReviewsModerate] = new(EngagementReviewsModerate, [AdminScopes.Global], true),
            [OrdersTimelineRead] = new(OrdersTimelineRead, [AdminScopes.Global], true),
        };

    public static IReadOnlyCollection<AdminCapabilityDefinition> RegistryEntries => Registry.Values.ToArray();

    public static bool TryGet(string? capability, out AdminCapabilityDefinition definition)
    {
        if (capability is not null && Registry.TryGetValue(capability.Trim(), out definition!)) return true;
        definition = default!;
        return false;
    }

    public static bool IsKnown(string? capability) => TryGet(capability, out _);
}

public static class AdminScopes
{
    public const string Global = "global";
    public const string Seller = "seller";
    public const string Product = "product";
    public const string Account = "account";
    public const string GlobalId = "*";

    public static bool IsKnown(string? scopeType) => scopeType is Global or Seller or Product or Account;

    public static bool TryNormalize(string? scopeType, string? scopeId, out AdminScope scope)
    {
        var normalizedType = scopeType?.Trim().ToLowerInvariant();
        var normalizedId = scopeId?.Trim();
        if (!IsKnown(normalizedType) || string.IsNullOrWhiteSpace(normalizedId) || normalizedId.Length > 450)
        {
            scope = null!;
            return false;
        }

        if (normalizedType == Global && normalizedId != GlobalId ||
            normalizedType != Global && normalizedId == GlobalId)
        {
            scope = null!;
            return false;
        }

        if (normalizedType == Product)
        {
            if (!Guid.TryParse(normalizedId, out var productId))
            {
                scope = null!;
                return false;
            }
            normalizedId = productId.ToString("D");
        }

        scope = new AdminScope(normalizedType!, normalizedId);
        return true;
    }
}

public sealed record AdminScope(string Type, string Id);

public sealed record AdminCapabilityDefinition(string Name, string[] AllowedScopeTypes, bool Delegable);

public static class AdminAuthorization
{
    public const string BootstrapActor = "system:bootstrap";

    public static bool TryValidate(
        string? capability,
        string? scopeType,
        string? scopeId,
        out AdminCapabilityDefinition definition,
        out AdminScope scope)
    {
        if (!AdminCapabilities.TryGet(capability, out definition) ||
            !AdminScopes.TryNormalize(scopeType, scopeId, out scope) ||
            !definition.AllowedScopeTypes.Contains(scope.Type))
        {
            definition = default!;
            scope = null!;
            return false;
        }

        return true;
    }

    public static bool Matches(
        AdminGrant grant,
        string capability,
        string scopeType,
        string scopeId,
        DateTimeOffset? now = null)
    {
        if (grant.RevokedAt is not null ||
            grant.GrantedAt > (now ?? DateTimeOffset.UtcNow) ||
            !TryValidate(capability, scopeType, scopeId, out _, out var requested)) return false;

        return string.Equals(grant.Capability, capability.Trim(), StringComparison.Ordinal) &&
            (string.Equals(grant.ScopeType, AdminScopes.Global, StringComparison.Ordinal) &&
             string.Equals(grant.ScopeId, AdminScopes.GlobalId, StringComparison.Ordinal) ||
             string.Equals(grant.ScopeType, requested.Type, StringComparison.Ordinal) &&
             string.Equals(grant.ScopeId, requested.Id, StringComparison.Ordinal));
    }

    public static bool CanDelegate(
        IEnumerable<AdminGrant> delegatorGrants,
        string actorUserId,
        string targetUserId,
        string capability,
        string scopeType,
        string scopeId,
        DateTimeOffset? now = null)
    {
        if (string.IsNullOrWhiteSpace(actorUserId) || string.IsNullOrWhiteSpace(targetUserId) ||
            string.Equals(actorUserId, targetUserId, StringComparison.Ordinal) ||
            !TryValidate(capability, scopeType, scopeId, out var definition, out _) || !definition.Delegable)
            return false;

        var current = delegatorGrants.ToArray();
        var hasGrantManagement = current.Any(grant => Matches(
            grant, AdminCapabilities.IdentityGrantsManage, AdminScopes.Global, AdminScopes.GlobalId, now));
        return hasGrantManagement;
    }
}
