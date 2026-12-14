import { useState, type FormEvent } from 'react'
import { hasAdminGrant, hasGlobalAdminGrant, request, type Session } from './catalog'
import './admin-customers.css'

type CustomerSummary = { id: string; displayName: string; email: string | null; phone: string | null; status: 'Active' | 'Suspended' }
type CustomerDetails = CustomerSummary & { emailConfirmed: boolean; phoneConfirmed: boolean }

const caseReferencePattern = '(?!.*[0-9](?:[._\\x2d]?[0-9]){11})[A-Za-z0-9][A-Za-z0-9._\\x2d]{1,62}[A-Za-z0-9]'

const copy = {
  tr: {
    title: 'Müşteri desteği', lead: 'Yalnızca vaka kaydı bulunan hesaplarda gerekli bilgiyi açın ve erişim değişikliklerini gerekçelendirin.',
    search: 'Müşteri ara', query: 'Ad, e-posta, telefon veya hesap kimliği', status: 'Durum', any: 'Tüm durumlar', active: 'Aktif', suspended: 'Askıda',
    caseRef: 'Destek vaka referansı', reason: 'Erişim gerekçesi', limit: 'Sonuç sayısı', submit: 'Ara', direct: 'Müşteri kimliğiyle aç',
    loading: 'Müşteri bilgileri yükleniyor…', results: 'Arama sonuçları', empty: 'Eşleşen müşteri bulunamadı.', details: 'Müşteri bilgileri',
    email: 'E-posta', phone: 'Telefon', emailConfirmed: 'E-posta doğrulandı', phoneConfirmed: 'Telefon doğrulandı',
    statusLabel: 'Hesap durumu', suspend: 'Hesabı askıya al', restore: 'Hesabı yeniden etkinleştir', view: 'Vaka kapsamında aç',
    saved: 'Hesap durumu güncellendi.', denied: 'Bu müşteri için gerekli kapsamlı yetkiniz yok.', required: 'Arama için en az 3 karakter; vaka referansı ve en az 5 karakter gerekçe girin.',
    failure: 'İşlem tamamlanamadı. Vaka bilgilerini ve yetki kapsamını kontrol edin.', noSearch: 'Arama yetkiniz yok. Yetkiliyseniz müşteri kimliğini doğrudan deneyin.',
  },
  en: {
    title: 'Customer support', lead: 'Open only the details needed for a case and give a reason for account access changes.',
    search: 'Find a customer', query: 'Name, email, phone, or account ID', status: 'Status', any: 'Any status', active: 'Active', suspended: 'Suspended',
    caseRef: 'Support case reference', reason: 'Access reason', limit: 'Result limit', submit: 'Search', direct: 'Open by customer ID',
    loading: 'Loading customer details…', results: 'Search results', empty: 'No customers matched this search.', details: 'Customer details',
    email: 'Email', phone: 'Phone', emailConfirmed: 'Email confirmed', phoneConfirmed: 'Phone confirmed',
    statusLabel: 'Account status', suspend: 'Suspend account', restore: 'Reactivate account', view: 'Open for this case',
    saved: 'Account status updated.', denied: 'You do not have the required scope for this customer.', required: 'Enter at least 3 search characters, a case reference, and a reason with at least 5 characters.',
    failure: 'Could not complete the action. Check the case details and permission scope.', noSearch: 'You cannot search customers. If authorized, try a customer ID directly.',
  },
} as const

export function AdminCustomers({ session, language = 'tr' }: { session: Session; language?: 'tr' | 'en' }) {
  const t = copy[language]
  const canSearch = hasGlobalAdminGrant(session, 'identity.customers.read')
  const [query, setQuery] = useState('')
  const [status, setStatus] = useState('')
  const [caseReference, setCaseReference] = useState('')
  const [reason, setReason] = useState('')
  const [limit, setLimit] = useState('20')
  const [targetId, setTargetId] = useState('')
  const [items, setItems] = useState<CustomerSummary[]>([])
  const [customer, setCustomer] = useState<CustomerDetails | null>(null)
  const [busy, setBusy] = useState(false)
  const [message, setMessage] = useState('')
  const [error, setError] = useState('')

  function caseHeaders() {
    return { 'X-Moda-Case-Reference': caseReference.trim(), 'X-Moda-Case-Reason': reason.trim() }
  }

  async function search(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    setError(''); setMessage(''); setCustomer(null)
    if (!canSearch) { setError(t.noSearch); return }
    if (query.trim().length < 3 || caseReference.trim().length < 3 || reason.trim().length < 5) {
      setError(t.required); return
    }
    setBusy(true)
    try {
      const params = new URLSearchParams({ q: query.trim(), limit })
      if (status) params.set('status', status)
      const response = await request('admin/customers?' + params, 'GET', undefined, { headers: caseHeaders() })
      setItems((await response.json()).items)
    } catch { setError(t.failure) }
    finally { setBusy(false) }
  }

  async function loadCustomer(id = targetId.trim()) {
    setError(''); setMessage('')
    if (!id || caseReference.trim().length < 3 || reason.trim().length < 5) {
      setError(t.required); return
    }
    setBusy(true)
    try {
      const response = await request('admin/customers/' + encodeURIComponent(id), 'GET', undefined, { headers: caseHeaders() })
      setCustomer(await response.json())
      setTargetId(id)
    } catch { setError(t.denied) }
    finally { setBusy(false) }
  }

  async function changeStatus(next: 'active' | 'suspended') {
    if (!customer) return
    setError(''); setMessage(''); setBusy(true)
    try {
      await request('admin/customers/' + encodeURIComponent(customer.id) + '/status-transitions', 'POST', {
        status: next, caseReference: caseReference.trim(), reason: reason.trim(),
      })
      setCustomer(current => current && { ...current, status: next === 'active' ? 'Active' : 'Suspended' })
      setMessage(t.saved)
    } catch { setError(t.failure) }
    finally { setBusy(false) }
  }

  const canReadAccount = customer !== null && hasAdminGrant(session, 'identity.customers.read', 'account', customer.id)
  const canChangeAccount = customer !== null && hasAdminGrant(session, 'identity.customers.status', 'account', customer.id)

  return <section className="admin-customer-workspace" aria-labelledby="admin-customer-title">
    <div className="admin-customer-heading"><div><span className="admin-customer-eyebrow">MODA · SUPPORT</span>
      <h2 id="admin-customer-title">{t.title}</h2><p>{t.lead}</p></div></div>
    {message && <p className="admin-customer-success" role="status">{message}</p>}
    {error && <p className="admin-customer-error" role="alert">{error}</p>}
    <div className="admin-customer-columns">
      <form className="admin-customer-search" onSubmit={search}>
        <h3>{t.search}</h3>
        <label>{t.query}<input type="search" minLength={3} maxLength={128} value={query} onChange={event => setQuery(event.target.value)} /></label>
        <label>{t.status}<select value={status} onChange={event => setStatus(event.target.value)}>
          <option value="">{t.any}</option><option value="active">{t.active}</option><option value="suspended">{t.suspended}</option>
        </select></label>
        <label>{t.limit}<select value={limit} onChange={event => setLimit(event.target.value)}>
          {[10, 20, 50].map(value => <option key={value} value={value}>{value}</option>)}
        </select></label>
        <label>{t.caseRef}<input required minLength={3} maxLength={64} pattern={caseReferencePattern}
          value={caseReference} onChange={event => setCaseReference(event.target.value)} /></label>
        <label>{t.reason}<textarea required minLength={5} maxLength={400} rows={3} value={reason} onChange={event => setReason(event.target.value)} /></label>
        <button disabled={busy || !canSearch}>{t.submit}</button>
        {!canSearch && <p className="admin-customer-note">{t.noSearch}</p>}
        <label className="admin-customer-direct">{t.direct}<input value={targetId} onChange={event => setTargetId(event.target.value)} /></label>
        <button type="button" className="admin-customer-secondary" disabled={busy || !targetId.trim()} onClick={() => void loadCustomer()}>{t.view}</button>
      </form>

      <div className="admin-customer-results">
        <h3>{t.results}</h3>
        {busy && <p role="status">{t.loading}</p>}
        {!busy && items.length === 0 && canSearch && <p className="admin-customer-note">{t.empty}</p>}
        {items.map(item => <article className="admin-customer-result" key={item.id}>
          <div><strong>{item.displayName}</strong><span>{item.email ?? '—'} · {item.phone ?? '—'}</span><span>{item.status === 'Active' ? t.active : t.suspended}</span></div>
          <button type="button" className="admin-customer-secondary" disabled={busy} onClick={() => { setTargetId(item.id); void loadCustomer(item.id) }}>{t.view}</button>
        </article>)}
        {customer && <section className="admin-customer-details" aria-labelledby="admin-customer-details-title">
          <span className="admin-customer-eyebrow">{t.details}</span><h3 id="admin-customer-details-title">{customer.displayName}</h3>
          <dl><div><dt>{t.email}</dt><dd>{customer.email || '—'} {customer.emailConfirmed ? `· ${t.emailConfirmed}` : ''}</dd></div>
            <div><dt>{t.phone}</dt><dd>{customer.phone || '—'} {customer.phoneConfirmed ? `· ${t.phoneConfirmed}` : ''}</dd></div>
            <div><dt>{t.statusLabel}</dt><dd>{customer.status === 'Active' ? t.active : t.suspended}</dd></div></dl>
          {canReadAccount && canChangeAccount && <div className="admin-customer-actions">
            {customer.status === 'Active'
              ? <button disabled={busy} onClick={() => void changeStatus('suspended')}>{t.suspend}</button>
              : <button disabled={busy} onClick={() => void changeStatus('active')}>{t.restore}</button>}
          </div>}
        </section>}
      </div>
    </div>
  </section>
}
