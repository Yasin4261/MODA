import { useEffect, useMemo, useState, type FormEvent } from 'react'
import { hasAdminCapability, hasGlobalAdminGrant, request, type Session } from './catalog'
import { useText } from './language'

type ScopeType = 'global' | 'seller' | 'product' | 'account'
type AuditService = 'all' | 'identity' | 'catalog' | 'payments' | 'fulfillment'
type SearchableAuditService = Exclude<AuditService, 'all'>

type AdminGrant = {
  id: string
  capability: string
  scopeType: ScopeType
  scopeId: string
  reason: string | null
  grantedByUserId: string | null
  grantedAt: string
}

type GrantCapability = {
  name: string
  scopes: ScopeType[]
}

type AuditFilters = {
  actorUserId: string
  action: string
  targetType: string
  targetId: string
  outcome: string
  from: string
  until: string
  correlationId: string
}

type AuditItem = {
  id: string
  occurredAt: string
  actorUserId: string
  actorType: string
  permission: string
  action: string
  targetType: string
  targetId: string | null
  scopeType: string
  scopeId: string | null
  reason: string | null
  outcome: string
  correlationId: string
}

type AuditFeed = {
  items: AuditItem[]
  nextCursor: string | null
  loading: boolean
  error: string
}

const capabilityOptions: GrantCapability[] = [
  { name: 'identity.sellers.read', scopes: ['global', 'seller'] },
  { name: 'identity.sellers.decide', scopes: ['global', 'seller'] },
  { name: 'identity.sellers.status', scopes: ['global', 'seller'] },
  { name: 'identity.customers.read', scopes: ['global', 'account'] },
  { name: 'identity.customers.status', scopes: ['global', 'account'] },
  { name: 'identity.mfa.recover', scopes: ['account'] },
  { name: 'identity.grants.manage', scopes: ['global'] },
  { name: 'identity.audit.read', scopes: ['global', 'seller'] },
  { name: 'catalog.products.read', scopes: ['global', 'product'] },
  { name: 'catalog.products.create', scopes: ['global'] },
  { name: 'catalog.products.edit', scopes: ['global', 'product'] },
  { name: 'catalog.products.publish', scopes: ['global', 'product'] },
  { name: 'catalog.audit.read', scopes: ['global', 'product'] },
  { name: 'payments.settlements.simulate', scopes: ['global'] },
  { name: 'payments.reconciliation.read', scopes: ['global'] },
  { name: 'payments.audit.read', scopes: ['global'] },
  { name: 'fulfillment.returns.read', scopes: ['global'] },
  { name: 'fulfillment.audit.read', scopes: ['global'] },
  { name: 'orders.timeline.read', scopes: ['global'] },
  { name: 'engagement.reviews.moderate', scopes: ['global'] },
]

const emptyFilters: AuditFilters = {
  actorUserId: '',
  action: '',
  targetType: '',
  targetId: '',
  outcome: '',
  from: '',
  until: '',
  correlationId: '',
}

const emptyFeed: AuditFeed = { items: [], nextCursor: null, loading: false, error: '' }

function displayDate(value: string) {
  const parsed = new Date(value)
  return Number.isNaN(parsed.valueOf()) ? value : parsed.toLocaleString()
}

function displayValue(value: string | null | undefined) {
  return value || '—'
}

function normalizeAuditItem(item: Record<string, unknown>): AuditItem {
  return {
    id: String(item.id ?? item.eventId ?? ''),
    occurredAt: String(item.createdAt ?? item.occurredAt ?? ''),
    actorUserId: String(item.actorUserId ?? item.actorId ?? ''),
    actorType: String(item.actorType ?? ''),
    permission: String(item.permission ?? ''),
    action: String(item.action ?? ''),
    targetType: String(item.targetType ?? ''),
    targetId: item.targetId == null ? null : String(item.targetId),
    scopeType: String(item.scopeType ?? ''),
    scopeId: item.scopeId == null ? null : String(item.scopeId),
    reason: item.reason == null ? null : String(item.reason),
    outcome: String(item.outcome ?? ''),
    correlationId: String(item.correlationId ?? ''),
  }
}

function appendAuditQuery(filters: AuditFilters, cursor: string | null, boundedDateRange = false) {
  const query = new URLSearchParams()
  const values: Array<[keyof AuditFilters, string]> = [
    ['actorUserId', filters.actorUserId],
    ['action', filters.action],
    ['targetType', filters.targetType],
    ['targetId', filters.targetId],
    ['outcome', filters.outcome],
    ['correlationId', filters.correlationId],
  ]
  for (const [key, value] of values) if (value.trim()) query.set(key, value.trim())
  if (filters.from) query.set('from', `${filters.from}T00:00:00.000Z`)
  if (filters.until) {
    const until = new Date(`${filters.until}T00:00:00.000Z`)
    if (boundedDateRange) until.setUTCDate(until.getUTCDate() + 1)
    else until.setUTCHours(23, 59, 59, 999)
    query.set('until', until.toISOString())
  }
  if (cursor) query.set('cursor', cursor)
  query.set('limit', '25')
  return query.toString()
}

function AuditTable({ service, feed }: { service: 'Identity' | 'Catalog' | 'Payments' | 'Fulfillment'; feed: AuditFeed }) {
  const t = useText()
  return <section className="workspace admin-audit-feed" aria-labelledby={`admin-${service.toLowerCase()}-audit-heading`}>
    <h3 id={`admin-${service.toLowerCase()}-audit-heading`}>{t(`${service} audit events`)}</h3>
    {feed.loading && <p role="status">{t('Loading audit events…')}</p>}
    {feed.error && <p role="alert">{t('Could not load audit events.')} {t(feed.error)}</p>}
    {!feed.loading && !feed.error && feed.items.length === 0 && <p role="status">{t('No audit events matched these filters.')}</p>}
    {feed.items.length > 0 && <div className="admin-audit-table-wrap" style={{ overflowX: 'auto' }}>
      <table className="admin-audit-table">
        <caption className="visually-hidden">{t(`${service} audit events`)}</caption>
        <thead><tr>
          <th scope="col">{t('Date')}</th>
          <th scope="col">{t('Actor')}</th>
          <th scope="col">{t('Permission')}</th>
          <th scope="col">{t('Action')}</th>
          <th scope="col">{t('Target')}</th>
          <th scope="col">{t('Outcome')}</th>
          <th scope="col">{t('Reason')}</th>
          <th scope="col">{t('Correlation ID')}</th>
        </tr></thead>
        <tbody>{feed.items.map(item => <tr key={`${service}-${item.id}-${item.occurredAt}`}>
          <td>{displayDate(item.occurredAt)}</td>
          <td>{item.actorUserId || item.actorType || '—'}</td>
          <td>{item.permission}</td>
          <td>{item.action}</td>
          <td>{displayValue(item.targetType)}{item.targetId ? ` · ${item.targetId}` : ''}</td>
          <td>{item.outcome}</td>
          <td>{displayValue(item.reason)}</td>
          <td>{item.correlationId}</td>
        </tr>)}</tbody>
      </table>
    </div>}
  </section>
}

export type AdminAccessProps = {
  session: Session
  initialTargetUserId?: string
}

export function AdminAccess({ session, initialTargetUserId = '' }: AdminAccessProps) {
  const t = useText()
  const canManageGrants = hasGlobalAdminGrant(session, 'identity.grants.manage')
  const canReadIdentityAudit = hasAdminCapability(session, 'identity.audit.read')
  const canReadCatalogAudit = hasAdminCapability(session, 'catalog.audit.read')
  const canReadPaymentsAudit = hasGlobalAdminGrant(session, 'payments.audit.read')
  const canReadFulfillmentAudit = hasGlobalAdminGrant(session, 'fulfillment.audit.read')
  const canReadAnyAudit = canReadIdentityAudit || canReadCatalogAudit || canReadPaymentsAudit || canReadFulfillmentAudit
  const [targetUserId, setTargetUserId] = useState(initialTargetUserId)
  const [grants, setGrants] = useState<AdminGrant[]>([])
  const [grantsLoading, setGrantsLoading] = useState(false)
  const [grantsError, setGrantsError] = useState('')
  const [grantMessage, setGrantMessage] = useState('')
  const [capability, setCapability] = useState(capabilityOptions[0].name)
  const [scopeType, setScopeType] = useState<ScopeType>(capabilityOptions[0].scopes[0])
  const [scopeId, setScopeId] = useState('*')
  const [reason, setReason] = useState('')
  const [revokingId, setRevokingId] = useState<string | null>(null)
  const [revokeReason, setRevokeReason] = useState('')
  const [grantBusy, setGrantBusy] = useState(false)

  const [draftFilters, setDraftFilters] = useState<AuditFilters>(emptyFilters)
  const [appliedFilters, setAppliedFilters] = useState<AuditFilters>(emptyFilters)
  const [auditService, setAuditService] = useState<AuditService>('all')
  const [identityCursor, setIdentityCursor] = useState<string | null>(null)
  const [catalogCursor, setCatalogCursor] = useState<string | null>(null)
  const [paymentsCursor, setPaymentsCursor] = useState<string | null>(null)
  const [fulfillmentCursor, setFulfillmentCursor] = useState<string | null>(null)
  const [identityHistory, setIdentityHistory] = useState<Array<string | null>>([])
  const [catalogHistory, setCatalogHistory] = useState<Array<string | null>>([])
  const [paymentsHistory, setPaymentsHistory] = useState<Array<string | null>>([])
  const [fulfillmentHistory, setFulfillmentHistory] = useState<Array<string | null>>([])
  const [draftCaseReference, setDraftCaseReference] = useState('')
  const [appliedCaseReference, setAppliedCaseReference] = useState('')
  const [auditRefresh, setAuditRefresh] = useState(0)
  const [identityFeed, setIdentityFeed] = useState<AuditFeed>(emptyFeed)
  const [catalogFeed, setCatalogFeed] = useState<AuditFeed>(emptyFeed)
  const [paymentsFeed, setPaymentsFeed] = useState<AuditFeed>(emptyFeed)
  const [fulfillmentFeed, setFulfillmentFeed] = useState<AuditFeed>(emptyFeed)

  const selectedCapability = useMemo(
    () => capabilityOptions.find(option => option.name === capability) ?? capabilityOptions[0],
    [capability],
  )

  useEffect(() => {
    if (selectedCapability.scopes.includes(scopeType)) return
    const nextScope = selectedCapability.scopes[0]
    setScopeType(nextScope)
    setScopeId(nextScope === 'global' ? '*' : '')
  }, [scopeType, selectedCapability])

  async function loadGrants(preserveMessage = false) {
    if (!canManageGrants) {
      setGrantsError(t('You do not have permission to manage Admin grants.'))
      return
    }
    const id = targetUserId.trim()
    if (!id) {
      setGrantsError(t('Enter an Admin user ID before loading grants.'))
      return
    }
    if (id === session.id) {
      setGrantsError(t('You cannot manage your own Admin grants.'))
      return
    }
    setGrantsLoading(true)
    setGrantsError('')
    if (!preserveMessage) setGrantMessage('')
    try {
      const response = await request(`admin/accounts/${encodeURIComponent(id)}/grants`, 'GET')
      const data = await response.json() as { items?: AdminGrant[] }
      setGrants(data.items ?? [])
    } catch (error) {
      setGrants([])
      setGrantsError(error instanceof Error ? t(error.message) : t('The grant list could not be loaded.'))
    } finally {
      setGrantsLoading(false)
    }
  }

  async function updateGrant(granted: boolean, selected?: AdminGrant) {
    if (!canManageGrants) {
      setGrantMessage(t('You do not have permission to manage Admin grants.'))
      return
    }
    const id = targetUserId.trim()
    const selectedCapabilityName = selected?.capability ?? capability
    const selectedScopeType = selected?.scopeType ?? scopeType
    const selectedScopeId = selected?.scopeId ?? (scopeType === 'global' ? '*' : scopeId.trim())
    const selectedReason = selected?.reason ?? reason.trim()
    if (!id) {
      setGrantMessage(t('Enter an Admin user ID before changing grants.'))
      return
    }
    if (id === session.id) {
      setGrantMessage(t('You cannot grant or revoke your own Admin access.'))
      return
    }
    if (!selectedReason) {
      setGrantMessage(t(granted ? 'Enter a reason before granting access.' : 'Enter a reason before revoking access.'))
      return
    }
    if (!selectedScopeId) {
      setGrantMessage(t('Enter a scope ID for this capability.'))
      return
    }
    setGrantBusy(true)
    setGrantMessage('')
    try {
      await request(`admin/accounts/${encodeURIComponent(id)}/grants`, 'PUT', {
        changes: [{
          capability: selectedCapabilityName,
          scopeType: selectedScopeType,
          scopeId: selectedScopeId,
          granted,
          reason: selectedReason,
        }],
      })
      setGrantMessage(t(granted ? 'Grant added.' : 'Grant revoked.'))
      setRevokingId(null)
      setRevokeReason('')
      if (!selected) setReason('')
      await loadGrants(true)
    } catch (error) {
      setGrantMessage(error instanceof Error ? t(error.message) : t('The grant change was denied.'))
    } finally {
      setGrantBusy(false)
    }
  }

  useEffect(() => {
    if (session.role !== 'Admin') return
    const controller = new AbortController()
    const access = {
      identity: canReadIdentityAudit,
      catalog: canReadCatalogAudit,
      payments: canReadPaymentsAudit,
      fulfillment: canReadFulfillmentAudit,
    }
    const feeds = {
      identity: [identityFeed, setIdentityFeed] as const,
      catalog: [catalogFeed, setCatalogFeed] as const,
      payments: [paymentsFeed, setPaymentsFeed] as const,
      fulfillment: [fulfillmentFeed, setFulfillmentFeed] as const,
    }
    const cursors: Record<SearchableAuditService, string | null> = {
      identity: identityCursor, catalog: catalogCursor, payments: paymentsCursor, fulfillment: fulfillmentCursor,
    }
    const services: SearchableAuditService[] = auditService === 'all'
      ? (Object.keys(access) as SearchableAuditService[]).filter(service => access[service])
      : [auditService]
    // Aborted requests skip their handlers, so inactive feeds must clear stale loading flags here.
    const activeServices = new Set(services)
    for (const service of Object.keys(feeds) as SearchableAuditService[]) {
      if (activeServices.has(service)) continue
      const setFeed = feeds[service][1]
      setFeed(current => current.loading ? { ...current, loading: false } : current)
    }
    const serviceNames: Record<SearchableAuditService, string> = {
      identity: 'Identity', catalog: 'Catalog', payments: 'Payments', fulfillment: 'Fulfillment',
    }
    for (const service of services) {
      const setFeed = feeds[service][1]
      if (!access[service]) {
        setFeed({ ...emptyFeed, error: t(`You do not have permission to read ${serviceNames[service]} audit events.`) })
        continue
      }
      const isServiceOwnedFeed = service === 'payments' || service === 'fulfillment'
      if (isServiceOwnedFeed && !appliedCaseReference.trim()) {
        setFeed({ ...emptyFeed, error: t('Enter a support case reference to search this service feed.') })
        continue
      }
      if (isServiceOwnedFeed && (!appliedFilters.from || !appliedFilters.until || appliedFilters.from > appliedFilters.until)) {
        setFeed({ ...emptyFeed, error: t('Set a valid From and Until date for a bounded service audit search.') })
        continue
      }
      const cursor = cursors[service]
      setFeed(current => ({ ...current, loading: true, error: '' }))
      const path = service === 'identity' ? 'admin/audit-events' : service === 'catalog'
        ? 'admin/catalog/audit-events' : `admin/${service}/audit-events`
      const headers = isServiceOwnedFeed ? {
        'X-Moda-Case-Reference': appliedCaseReference.trim(),
        'X-Moda-Reason-Code': 'admin_audit_search_review',
      } : undefined
      request(`${path}?${appendAuditQuery(appliedFilters, cursor, isServiceOwnedFeed)}`, 'GET', undefined,
        { signal: controller.signal, headers })
        .then(async response => {
          const data = await response.json() as { items?: Record<string, unknown>[]; nextCursor?: string | null }
          if (controller.signal.aborted) return
          setFeed({
            items: (data.items ?? []).map(normalizeAuditItem),
            nextCursor: data.nextCursor ?? null,
            loading: false,
            error: '',
          })
        })
        .catch(error => {
          if (controller.signal.aborted) return
          setFeed(current => ({ ...current, loading: false, error: error instanceof Error ? error.message : 'Request failed.' }))
        })
    }
    return () => controller.abort()
  }, [appliedFilters, appliedCaseReference, auditService, auditRefresh, catalogCursor, fulfillmentCursor,
    identityCursor, paymentsCursor, session.role, canReadIdentityAudit, canReadCatalogAudit,
    canReadPaymentsAudit, canReadFulfillmentAudit, t])

  function updateFilter(key: keyof AuditFilters, value: string) {
    setDraftFilters(current => ({ ...current, [key]: value }))
  }

  function searchAudits(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    if (draftFilters.from && draftFilters.until && draftFilters.from > draftFilters.until) return
    setAppliedFilters({ ...draftFilters })
    setAppliedCaseReference(draftCaseReference.trim())
    setIdentityCursor(null)
    setCatalogCursor(null)
    setPaymentsCursor(null)
    setFulfillmentCursor(null)
    setIdentityHistory([])
    setCatalogHistory([])
    setPaymentsHistory([])
    setFulfillmentHistory([])
    setAuditRefresh(value => value + 1)
  }

  function resetAuditFilters() {
    setDraftFilters(emptyFilters)
    setAppliedFilters(emptyFilters)
    setDraftCaseReference('')
    setAppliedCaseReference('')
    setIdentityCursor(null)
    setCatalogCursor(null)
    setPaymentsCursor(null)
    setFulfillmentCursor(null)
    setIdentityHistory([])
    setCatalogHistory([])
    setPaymentsHistory([])
    setFulfillmentHistory([])
    setAuditRefresh(value => value + 1)
  }

  function nextAuditPage(service: SearchableAuditService) {
    const feed = service === 'identity' ? identityFeed : service === 'catalog' ? catalogFeed :
      service === 'payments' ? paymentsFeed : fulfillmentFeed
    if (!feed.nextCursor) return
    if (service === 'identity') {
      setIdentityHistory(history => [...history, identityCursor])
      setIdentityCursor(feed.nextCursor)
    } else if (service === 'catalog') {
      setCatalogHistory(history => [...history, catalogCursor])
      setCatalogCursor(feed.nextCursor)
    } else if (service === 'payments') {
      setPaymentsHistory(history => [...history, paymentsCursor])
      setPaymentsCursor(feed.nextCursor)
    } else {
      setFulfillmentHistory(history => [...history, fulfillmentCursor])
      setFulfillmentCursor(feed.nextCursor)
    }
  }

  function previousAuditPage(service: SearchableAuditService) {
    if (service === 'identity') {
      const previous = identityHistory.at(-1)
      if (identityHistory.length === 0) return
      setIdentityHistory(history => history.slice(0, -1))
      setIdentityCursor(previous ?? null)
    } else if (service === 'catalog') {
      const previous = catalogHistory.at(-1)
      if (catalogHistory.length === 0) return
      setCatalogHistory(history => history.slice(0, -1))
      setCatalogCursor(previous ?? null)
    } else if (service === 'payments') {
      const previous = paymentsHistory.at(-1)
      if (paymentsHistory.length === 0) return
      setPaymentsHistory(history => history.slice(0, -1))
      setPaymentsCursor(previous ?? null)
    } else {
      const previous = fulfillmentHistory.at(-1)
      if (fulfillmentHistory.length === 0) return
      setFulfillmentHistory(history => history.slice(0, -1))
      setFulfillmentCursor(previous ?? null)
    }
  }

  if (session.role !== 'Admin') return <section className="workspace admin-access" aria-labelledby="admin-access-heading">
    <h2 id="admin-access-heading">{t('Admin access')}</h2>
    <p role="alert">{t('Only an authenticated Admin can manage grants or read audit events.')}</p>
  </section>

  return <div className="admin-access">
    <section className="workspace" aria-labelledby="admin-grants-heading">
      <h2 id="admin-grants-heading">{t('Admin grants')}</h2>
      {!canManageGrants && <p role="alert">{t('You do not have permission to manage Admin grants.')}</p>}
      {canManageGrants && <>
      <p>{t('Grant or revoke a scoped capability for another Admin account. Self-grants are blocked.')}</p>
      <form onSubmit={event => { event.preventDefault(); void loadGrants() }}>
        <label>{t('Target Admin user ID')}
          <input value={targetUserId} onChange={event => setTargetUserId(event.target.value)} autoComplete="off" required />
        </label>
        <button type="submit" disabled={grantsLoading}>{t('Load grants')}</button>
        {grantsLoading && <p role="status">{t('Loading grants…')}</p>}
        {grantsError && <p role="alert">{grantsError}</p>}
      </form>
      <form onSubmit={event => { event.preventDefault(); void updateGrant(true) }}>
        <label>{t('Capability')}
          <select value={capability} onChange={event => setCapability(event.target.value)}>
            {capabilityOptions.map(option => <option key={option.name} value={option.name}>{option.name}</option>)}
          </select>
        </label>
        <label>{t('Scope type')}
          <select value={scopeType} onChange={event => {
            const value = event.target.value as ScopeType
            setScopeType(value)
            setScopeId(value === 'global' ? '*' : '')
          }}>
            {selectedCapability.scopes.map(scope => <option key={scope} value={scope}>{scope}</option>)}
          </select>
        </label>
        <label>{t('Scope ID')}
          <input value={scopeType === 'global' ? '*' : scopeId} onChange={event => setScopeId(event.target.value)} disabled={scopeType === 'global'} required />
        </label>
        <label>{t('Reason')}
          <textarea value={reason} onChange={event => setReason(event.target.value)} maxLength={500} required />
        </label>
        <div className="editor-actions">
          <button type="submit" disabled={grantBusy}>{t('Grant access')}</button>
        </div>
        {grantMessage && <p role="status">{grantMessage}</p>}
      </form>
      <h3>{t('Current grants')}</h3>
        {grants.length === 0 && !grantsLoading && <p role="status">{t('No active grants loaded.')}</p>}
      {grants.length > 0 && <ul className="application-list">
        {grants.map(grant => <li key={grant.id}>
          <div><strong>{grant.capability}</strong><p>{grant.scopeType} · {grant.scopeId} · granted {displayDate(grant.grantedAt)}</p><p>{displayValue(grant.reason)}</p></div>
          {revokingId === grant.id ? <form onSubmit={event => { event.preventDefault(); void updateGrant(false, { ...grant, reason: revokeReason }) }}>
            <label>{t('Revocation reason')}<input value={revokeReason} onChange={event => setRevokeReason(event.target.value)} maxLength={500} required /></label>
            <button type="submit" disabled={grantBusy}>{t('Confirm revoke')}</button>
            <button type="button" disabled={grantBusy} onClick={() => { setRevokingId(null); setRevokeReason('') }}>{t('Cancel')}</button>
          </form> : <button type="button" disabled={grantBusy} onClick={() => { setRevokingId(grant.id); setRevokeReason('') }}>{t('Revoke')}</button>}
        </li>)}
      </ul>}
      </>}
    </section>

    <section className="workspace" aria-labelledby="admin-audit-heading">
      <h2 id="admin-audit-heading">{t('Audit history')}</h2>
      {!canReadAnyAudit && <p role="alert">{t('You do not have permission to read audit events.')}</p>}
      {canReadAnyAudit && <>
      <form onSubmit={searchAudits}>
        <label>{t('Owning service')}
          <select value={auditService} onChange={event => {
            setAuditService(event.target.value as AuditService)
            setIdentityCursor(null)
            setCatalogCursor(null)
            setPaymentsCursor(null)
            setFulfillmentCursor(null)
            setIdentityHistory([])
            setCatalogHistory([])
            setPaymentsHistory([])
            setFulfillmentHistory([])
          }}>
            <option value="all">{t('All services')}</option>
            {canReadIdentityAudit && <option value="identity">Identity</option>}
            {canReadCatalogAudit && <option value="catalog">Catalog</option>}
            {canReadPaymentsAudit && <option value="payments">Payments</option>}
            {canReadFulfillmentAudit && <option value="fulfillment">Fulfillment</option>}
          </select>
        </label>
        <label>{t('Support case reference')}
          <input value={draftCaseReference} onChange={event => setDraftCaseReference(event.target.value)}
            maxLength={64} pattern="(?!.*[0-9](?:[._\x2d]?[0-9]){11})[A-Za-z0-9][A-Za-z0-9._\x2d]{1,62}[A-Za-z0-9]"
            autoComplete="off" />
        </label>
        <label>{t('Actor user ID')}<input value={draftFilters.actorUserId} onChange={event => updateFilter('actorUserId', event.target.value)} /></label>
        <label>{t('Action')}<input value={draftFilters.action} onChange={event => updateFilter('action', event.target.value)} /></label>
        <label>{t('Target type')}<input value={draftFilters.targetType} onChange={event => updateFilter('targetType', event.target.value)} /></label>
        <label>{t('Target ID')}<input value={draftFilters.targetId} onChange={event => updateFilter('targetId', event.target.value)} /></label>
        <label>{t('Outcome')}
          <select value={draftFilters.outcome} onChange={event => updateFilter('outcome', event.target.value)}>
            <option value="">{t('Any outcome')}</option>
            <option value="succeeded">{t('Succeeded')}</option>
            <option value="denied">{t('Denied')}</option>
          </select>
        </label>
        <label>{t('From date')}<input type="date" value={draftFilters.from} onChange={event => updateFilter('from', event.target.value)} /></label>
        <label>{t('Until date')}<input type="date" value={draftFilters.until} onChange={event => updateFilter('until', event.target.value)} /></label>
        <label>{t('Correlation ID')}<input value={draftFilters.correlationId} onChange={event => updateFilter('correlationId', event.target.value)} /></label>
        <p className="admin-audit-hint">{t('Actor filters accept GUID values in D or N format. Empty filters are rejected.')}</p>
        <p className="admin-audit-hint">{t('Payments and Fulfillment searches require an opaque support case reference with no 12-digit sequence (even when separated by -, _, or .) and a date range of at most 90 days.')}</p>
        <div className="editor-actions">
          <button type="submit" disabled={identityFeed.loading || catalogFeed.loading || paymentsFeed.loading || fulfillmentFeed.loading}>{t('Search audit events')}</button>
          <button type="button" onClick={resetAuditFilters}>{t('Reset filters')}</button>
        </div>
        {draftFilters.from && draftFilters.until && draftFilters.from > draftFilters.until && <p role="alert">{t('The From date must be on or before the Until date.')}</p>}
      </form>
      </>}
    </section>

    {canReadIdentityAudit && (auditService === 'all' || auditService === 'identity') && <>
      <AuditTable service="Identity" feed={identityFeed} />
      <div className="editor-actions">
        <button type="button" disabled={identityHistory.length === 0 || identityFeed.loading} onClick={() => previousAuditPage('identity')}>{t('Previous service page')}</button>
        <button type="button" disabled={!identityFeed.nextCursor || identityFeed.loading} onClick={() => nextAuditPage('identity')}>{t('Next service page')}</button>
      </div>
    </>}
    {canReadCatalogAudit && (auditService === 'all' || auditService === 'catalog') && <>
      <AuditTable service="Catalog" feed={catalogFeed} />
      <div className="editor-actions">
        <button type="button" disabled={catalogHistory.length === 0 || catalogFeed.loading} onClick={() => previousAuditPage('catalog')}>{t('Previous service page')}</button>
        <button type="button" disabled={!catalogFeed.nextCursor || catalogFeed.loading} onClick={() => nextAuditPage('catalog')}>{t('Next service page')}</button>
      </div>
    </>}
    {canReadPaymentsAudit && (auditService === 'all' || auditService === 'payments') && <>
      <AuditTable service="Payments" feed={paymentsFeed} />
      <div className="editor-actions">
        <button type="button" disabled={paymentsHistory.length === 0 || paymentsFeed.loading} onClick={() => previousAuditPage('payments')}>{t('Previous service page')}</button>
        <button type="button" disabled={!paymentsFeed.nextCursor || paymentsFeed.loading} onClick={() => nextAuditPage('payments')}>{t('Next service page')}</button>
      </div>
    </>}
    {canReadFulfillmentAudit && (auditService === 'all' || auditService === 'fulfillment') && <>
      <AuditTable service="Fulfillment" feed={fulfillmentFeed} />
      <div className="editor-actions">
        <button type="button" disabled={fulfillmentHistory.length === 0 || fulfillmentFeed.loading} onClick={() => previousAuditPage('fulfillment')}>{t('Previous service page')}</button>
        <button type="button" disabled={!fulfillmentFeed.nextCursor || fulfillmentFeed.loading} onClick={() => nextAuditPage('fulfillment')}>{t('Next service page')}</button>
      </div>
    </>}
  </div>
}

export default AdminAccess
