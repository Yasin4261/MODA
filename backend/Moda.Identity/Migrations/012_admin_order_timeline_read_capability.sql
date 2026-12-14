ALTER TABLE admin_grants
    DROP CONSTRAINT IF EXISTS "admin_grants_Capability_check";

ALTER TABLE admin_grants
    DROP CONSTRAINT IF EXISTS admin_grants_capability_allowed;

ALTER TABLE admin_grants
    ADD CONSTRAINT admin_grants_capability_allowed CHECK ("Capability" IN (
        'identity.sellers.read',
        'identity.sellers.decide',
        'identity.sellers.status',
        'identity.customers.read',
        'identity.customers.status',
        'identity.grants.manage',
        'identity.audit.read',
        'catalog.products.read',
        'catalog.products.create',
        'catalog.products.edit',
        'catalog.products.publish',
        'catalog.audit.read',
        'identity.mfa.recover',
        'payments.settlements.simulate',
        'payments.reconciliation.read',
        'fulfillment.returns.read',
        'orders.timeline.read'
    ));

ALTER TABLE admin_grants
    ADD CONSTRAINT admin_grants_order_timeline_global CHECK (
        "Capability" <> 'orders.timeline.read' OR
        ("ScopeType" = 'global' AND "ScopeId" = '*')
    );
