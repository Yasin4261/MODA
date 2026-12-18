<script setup lang="ts">
import { computed, reactive, ref, watch } from 'vue'
import { hasAdminCapability, hasGlobalAdminGrant, request, type Session } from '../catalog'

type Scope = 'global' | 'seller' | 'product' | 'account'
type Service = 'identity' | 'catalog' | 'payments' | 'fulfillment'
type Grant = { id: string; capability: string; scopeType: Scope; scopeId: string; reason: string | null; grantedAt: string }
type AuditItem = { id: string; occurredAt: string; actorUserId: string; actorType: string; permission: string; action: string; targetType: string; targetId: string | null; scopeType: string; scopeId: string | null; reason: string | null; outcome: string; correlationId: string }
type Feed = { items: AuditItem[]; nextCursor: string | null; loading: boolean; error: string; cursor: string | null; history: (string | null)[] }
function normalizeAuditItem(item: Record<string, unknown>): AuditItem {
  return { id: String(item.id ?? item.eventId ?? ''), occurredAt: String(item.createdAt ?? item.occurredAt ?? ''), actorUserId: String(item.actorUserId ?? item.actorId ?? ''), actorType: String(item.actorType ?? ''), permission: String(item.permission ?? ''), action: String(item.action ?? ''), targetType: String(item.targetType ?? ''), targetId: item.targetId == null ? null : String(item.targetId), scopeType: String(item.scopeType ?? ''), scopeId: item.scopeId == null ? null : String(item.scopeId), reason: item.reason == null ? null : String(item.reason), outcome: String(item.outcome ?? ''), correlationId: String(item.correlationId ?? '') }
}
const props = withDefaults(defineProps<{ session: Session; initialTargetUserId?: string; t: (value: string) => string }>(), { initialTargetUserId: '' })
const options: { name: string; scopes: Scope[] }[] = [
  { name: 'identity.sellers.read', scopes: ['global', 'seller'] }, { name: 'identity.sellers.decide', scopes: ['global', 'seller'] }, { name: 'identity.sellers.status', scopes: ['global', 'seller'] },
  { name: 'identity.customers.read', scopes: ['global', 'account'] }, { name: 'identity.customers.status', scopes: ['global', 'account'] }, { name: 'identity.mfa.recover', scopes: ['account'] },
  { name: 'identity.grants.manage', scopes: ['global'] }, { name: 'identity.audit.read', scopes: ['global', 'seller'] },
  { name: 'catalog.products.read', scopes: ['global', 'product'] }, { name: 'catalog.products.create', scopes: ['global'] }, { name: 'catalog.products.edit', scopes: ['global', 'product'] },
  { name: 'catalog.products.publish', scopes: ['global', 'product'] }, { name: 'catalog.audit.read', scopes: ['global', 'product'] },
  ...['payments.settlements.simulate', 'payments.reconciliation.read', 'payments.audit.read', 'fulfillment.returns.read', 'fulfillment.audit.read', 'orders.timeline.read', 'engagement.reviews.moderate'].map(name => ({ name, scopes: ['global'] as Scope[] })),
]
const canManage = computed(() => hasGlobalAdminGrant(props.session, 'identity.grants.manage'))
const access = computed<Record<Service, boolean>>(() => ({ identity: hasAdminCapability(props.session, 'identity.audit.read'), catalog: hasAdminCapability(props.session, 'catalog.audit.read'), payments: hasGlobalAdminGrant(props.session, 'payments.audit.read'), fulfillment: hasGlobalAdminGrant(props.session, 'fulfillment.audit.read') }))
const services: Service[] = ['identity', 'catalog', 'payments', 'fulfillment']
const target = ref(props.initialTargetUserId), grants = ref<Grant[]>([]), grantsLoading = ref(false), grantsError = ref(''), grantMessage = ref(''), grantBusy = ref(false)
const capability = ref(options[0].name), scopeType = ref<Scope>('global'), scopeId = ref('*'), reason = ref(''), revoking = ref(''), revokeReason = ref('')
const selected = computed(() => options.find(o => o.name === capability.value) ?? options[0])
watch(selected, value => { if (!value.scopes.includes(scopeType.value)) { scopeType.value = value.scopes[0]; scopeId.value = scopeType.value === 'global' ? '*' : '' } })
watch(scopeType, value => { scopeId.value = value === 'global' ? '*' : '' })
async function loadGrants(preserve = false) {
  if (!canManage.value) { grantsError.value = props.t('You do not have permission to manage Admin grants.'); return }
  if (!target.value.trim()) { grantsError.value = props.t('Enter an Admin user ID before loading grants.'); return }
  if (target.value.trim() === props.session.id) { grantsError.value = props.t('You cannot manage your own Admin grants.'); return }
  grantsLoading.value = true; grantsError.value = ''; if (!preserve) grantMessage.value = ''
  try { grants.value = (await (await request(`admin/accounts/${encodeURIComponent(target.value.trim())}/grants`, 'GET')).json()).items ?? [] }
  catch (e) { grants.value = []; grantsError.value = props.t(e instanceof Error ? e.message : 'The grant list could not be loaded.') }
  finally { grantsLoading.value = false }
}
async function updateGrant(granted: boolean, grant?: Grant) {
  const id = target.value.trim(), selectedReason = grant ? revokeReason.value.trim() : reason.value.trim(), selectedScope = grant?.scopeType ?? scopeType.value, selectedId = grant?.scopeId ?? (selectedScope === 'global' ? '*' : scopeId.value.trim())
  if (!canManage.value) { grantMessage.value = props.t('You do not have permission to manage Admin grants.'); return }
  if (!id) { grantMessage.value = props.t('Enter an Admin user ID before changing grants.'); return }
  if (id === props.session.id) { grantMessage.value = props.t('You cannot grant or revoke your own Admin access.'); return }
  if (!selectedReason) { grantMessage.value = props.t(granted ? 'Enter a reason before granting access.' : 'Enter a reason before revoking access.'); return }
  if (!selectedId) { grantMessage.value = props.t('Enter a scope ID for this capability.'); return }
  grantBusy.value = true; grantMessage.value = ''
  try { await request(`admin/accounts/${encodeURIComponent(id)}/grants`, 'PUT', { changes: [{ capability: grant?.capability ?? capability.value, scopeType: selectedScope, scopeId: selectedId, granted, reason: selectedReason }] }); grantMessage.value = props.t(granted ? 'Grant added.' : 'Grant revoked.'); revoking.value = ''; revokeReason.value = ''; if (!grant) reason.value = ''; await loadGrants(true) }
  catch (e) { grantMessage.value = props.t(e instanceof Error ? e.message : 'The grant change was denied.') }
  finally { grantBusy.value = false }
}
const emptyFilters = () => ({ actorUserId: '', action: '', targetType: '', targetId: '', outcome: '', from: '', until: '', correlationId: '' })
const draft = reactive(emptyFilters()), applied = ref(emptyFilters()), caseDraft = ref(''), caseApplied = ref(''), service = ref<'all' | Service>('all'), refresh = ref(0)
const blankFeed = (): Feed => ({ items: [], nextCursor: null, loading: false, error: '', cursor: null, history: [] })
const feeds = reactive<Record<Service, Feed>>({ identity: blankFeed(), catalog: blankFeed(), payments: blankFeed(), fulfillment: blankFeed() })
function resetPages() { for (const s of services) { feeds[s].cursor = null; feeds[s].history = [] } }
function search() { if (draft.from && draft.until && draft.from > draft.until) return; applied.value = { ...draft }; caseApplied.value = caseDraft.value.trim(); resetPages(); refresh.value++ }
function reset() { Object.assign(draft, emptyFilters()); caseDraft.value = ''; search() }
function page(s: Service, next: boolean) { const f = feeds[s]; if (next && f.nextCursor) { f.history.push(f.cursor); f.cursor = f.nextCursor } else if (!next && f.history.length) f.cursor = f.history.pop() ?? null; refresh.value++ }
watch([() => props.session.role, access, service, applied, caseApplied, refresh], (_, __, onCleanup) => {
  if (props.session.role !== 'Admin') return
  const controller = new AbortController(); onCleanup(() => controller.abort())
  for (const s of services) {
    const feed = feeds[s]; feed.loading = false
    if (service.value !== 'all' && service.value !== s) continue
    if (!access.value[s]) { feed.items = []; feed.nextCursor = null; feed.error = props.t(`You do not have permission to read ${s[0].toUpperCase() + s.slice(1)} audit events.`); continue }
    const bounded = s === 'payments' || s === 'fulfillment'
    if (bounded && !caseApplied.value) { feed.items = []; feed.nextCursor = null; feed.error = props.t('Enter a support case reference to search this service feed.'); continue }
    if (bounded && (!applied.value.from || !applied.value.until || applied.value.from > applied.value.until)) { feed.items = []; feed.nextCursor = null; feed.error = props.t('Set a valid From and Until date for a bounded service audit search.'); continue }
    const query = new URLSearchParams()
    for (const [key, value] of Object.entries(applied.value)) {
      if (!value.trim()) continue
      if (key === 'from') query.set(key, value + 'T00:00:00.000Z')
      else if (key === 'until') { const until = new Date(value + 'T00:00:00.000Z'); if (bounded) until.setUTCDate(until.getUTCDate() + 1); else until.setUTCHours(23, 59, 59, 999); query.set(key, until.toISOString()) }
      else query.set(key, value.trim())
    }
    if (feed.cursor) query.set('cursor', feed.cursor); query.set('limit', '25')
    const path = s === 'identity' ? 'admin/audit-events' : s === 'catalog' ? 'admin/catalog/audit-events' : `admin/${s}/audit-events`
    feed.loading = true; feed.error = ''
    request(`${path}?${query}`, 'GET', undefined, { signal: controller.signal, headers: bounded ? { 'X-Moda-Case-Reference': caseApplied.value, 'X-Moda-Reason-Code': 'admin_audit_search_review' } : undefined })
    .then(r => r.json()).then(data => { if (!controller.signal.aborted) { feed.items = (data.items ?? []).map(normalizeAuditItem); feed.nextCursor = data.nextCursor ?? null; feed.loading = false } })
      .catch(e => { if (!controller.signal.aborted) { feed.error = e instanceof Error ? e.message : 'Request failed.'; feed.loading = false } })
  }
}, { immediate: true })
function date(value: string) { const d = new Date(value); return Number.isNaN(d.valueOf()) ? value : d.toLocaleString() }
</script>

<template>
  <section v-if="session.role !== 'Admin'" class="workspace admin-access" aria-labelledby="admin-access-heading"><h2 id="admin-access-heading">{{ t('Admin access') }}</h2><p role="alert">{{ t('Only an authenticated Admin can manage grants or read audit events.') }}</p></section>
  <div v-else class="admin-access">
    <section class="workspace" aria-labelledby="admin-grants-heading">
      <h2 id="admin-grants-heading">{{ t('Admin grants') }}</h2>
      <p v-if="!canManage" role="alert">{{ t('You do not have permission to manage Admin grants.') }}</p>
      <template v-else>
        <p>{{ t('Grant or revoke a scoped capability for another Admin account. Self-grants are blocked.') }}</p>
        <form @submit.prevent="loadGrants()"><label>{{ t('Target Admin user ID') }}<input v-model="target" autocomplete="off" required></label><button :disabled="grantsLoading">{{ t('Load grants') }}</button><p v-if="grantsLoading" role="status">{{ t('Loading grants…') }}</p><p v-if="grantsError" role="alert">{{ grantsError }}</p></form>
        <form @submit.prevent="updateGrant(true)">
          <label>{{ t('Capability') }}<select v-model="capability"><option v-for="option in options" :key="option.name" :value="option.name">{{ option.name }}</option></select></label>
          <label>{{ t('Scope type') }}<select v-model="scopeType"><option v-for="scope in selected.scopes" :key="scope" :value="scope">{{ scope }}</option></select></label>
          <label>{{ t('Scope ID') }}<input v-model="scopeId" :disabled="scopeType === 'global'" required></label>
          <label>{{ t('Reason') }}<textarea v-model="reason" maxlength="500" required /></label>
          <div class="editor-actions"><button :disabled="grantBusy">{{ t('Grant access') }}</button></div><p v-if="grantMessage" role="status">{{ grantMessage }}</p>
        </form>
        <h3>{{ t('Current grants') }}</h3><p v-if="!grants.length && !grantsLoading" role="status">{{ t('No active grants loaded.') }}</p>
        <ul v-if="grants.length" class="application-list"><li v-for="grant in grants" :key="grant.id"><div><strong>{{ grant.capability }}</strong><p>{{ grant.scopeType }} · {{ grant.scopeId }} · granted {{ date(grant.grantedAt) }}</p><p>{{ grant.reason || '—' }}</p></div>
          <form v-if="revoking === grant.id" @submit.prevent="updateGrant(false, grant)"><label>{{ t('Revocation reason') }}<input v-model="revokeReason" maxlength="500" required></label><button :disabled="grantBusy">{{ t('Confirm revoke') }}</button><button type="button" :disabled="grantBusy" @click="revoking = ''; revokeReason = ''">{{ t('Cancel') }}</button></form>
          <button v-else type="button" :disabled="grantBusy" @click="revoking = grant.id; revokeReason = ''">{{ t('Revoke') }}</button>
        </li></ul>
      </template>
    </section>
    <section class="workspace" aria-labelledby="admin-audit-heading"><h2 id="admin-audit-heading">{{ t('Audit history') }}</h2>
      <p v-if="!Object.values(access).some(Boolean)" role="alert">{{ t('You do not have permission to read audit events.') }}</p>
      <form v-else @submit.prevent="search">
        <label>{{ t('Owning service') }}<select v-model="service" @change="resetPages"><option value="all">{{ t('All services') }}</option><option v-for="s in services.filter(item => access[item])" :key="s" :value="s">{{ s[0].toUpperCase() + s.slice(1) }}</option></select></label>
        <label>{{ t('Support case reference') }}<input v-model="caseDraft" maxlength="64" pattern="(?!.*[0-9](?:[._\x2d]?[0-9]){11})[A-Za-z0-9][A-Za-z0-9._\x2d]{1,62}[A-Za-z0-9]" autocomplete="off"></label>
        <label>{{ t('Actor user ID') }}<input v-model="draft.actorUserId"></label><label>{{ t('Action') }}<input v-model="draft.action"></label><label>{{ t('Target type') }}<input v-model="draft.targetType"></label><label>{{ t('Target ID') }}<input v-model="draft.targetId"></label>
        <label>{{ t('Outcome') }}<select v-model="draft.outcome"><option value="">{{ t('Any outcome') }}</option><option value="succeeded">{{ t('Succeeded') }}</option><option value="denied">{{ t('Denied') }}</option></select></label>
        <label>{{ t('From date') }}<input v-model="draft.from" type="date"></label><label>{{ t('Until date') }}<input v-model="draft.until" type="date"></label><label>{{ t('Correlation ID') }}<input v-model="draft.correlationId"></label>
        <p class="admin-audit-hint">{{ t('Actor filters accept GUID values in D or N format. Empty filters are rejected.') }}</p><p class="admin-audit-hint">{{ t('Payments and Fulfillment searches require an opaque support case reference with no 12-digit sequence (even when separated by -, _, or .) and a date range of at most 90 days.') }}</p>
        <div class="editor-actions"><button :disabled="services.some(s => feeds[s].loading)">{{ t('Search audit events') }}</button><button type="button" @click="reset">{{ t('Reset filters') }}</button></div><p v-if="draft.from && draft.until && draft.from > draft.until" role="alert">{{ t('The From date must be on or before the Until date.') }}</p>
      </form>
    </section>
    <template v-for="s in services" :key="s"><template v-if="access[s] && (service === 'all' || service === s)">
      <section class="workspace admin-audit-feed" :aria-labelledby="`admin-${s}-audit-heading`"><h3 :id="`admin-${s}-audit-heading`">{{ t(`${s[0].toUpperCase() + s.slice(1)} audit events`) }}</h3>
        <p v-if="feeds[s].loading" role="status">{{ t('Loading audit events…') }}</p><p v-if="feeds[s].error" role="alert">{{ t('Could not load audit events.') }} {{ t(feeds[s].error) }}</p><p v-if="!feeds[s].loading && !feeds[s].error && !feeds[s].items.length" role="status">{{ t('No audit events matched these filters.') }}</p>
        <div v-if="feeds[s].items.length" class="admin-audit-table-wrap" style="overflow-x: auto"><table class="admin-audit-table"><caption class="visually-hidden">{{ t(`${s[0].toUpperCase() + s.slice(1)} audit events`) }}</caption><thead><tr><th v-for="heading in ['Date', 'Actor', 'Permission', 'Action', 'Target', 'Outcome', 'Reason', 'Correlation ID']" :key="heading" scope="col">{{ t(heading) }}</th></tr></thead>
          <tbody><tr v-for="item in feeds[s].items" :key="`${s}-${item.id}-${item.occurredAt}`"><td>{{ date(item.occurredAt) }}</td><td>{{ item.actorUserId || item.actorType || '—' }}</td><td>{{ item.permission }}</td><td>{{ item.action }}</td><td>{{ item.targetType || '—' }}{{ item.targetId ? ` · ${item.targetId}` : '' }}</td><td>{{ item.outcome }}</td><td>{{ item.reason || '—' }}</td><td>{{ item.correlationId }}</td></tr></tbody></table></div>
      </section><div class="editor-actions"><button type="button" :disabled="!feeds[s].history.length || feeds[s].loading" @click="page(s, false)">{{ t('Previous service page') }}</button><button type="button" :disabled="!feeds[s].nextCursor || feeds[s].loading" @click="page(s, true)">{{ t('Next service page') }}</button></div>
    </template></template>
  </div>
</template>
