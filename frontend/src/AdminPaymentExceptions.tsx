import { useState } from 'react'
import { request } from './catalog'
import './admin-payment-exceptions.css'

type PaymentException = {
  attemptId: string
  orderId: string
  provider: string
  status: 'reconciliation_required'
  amountMinor: number
  currency: string
  capturedAt: string
  updatedAt: string
  eventId: string | null
  rejectionCode: string | null
}

type PaymentExceptionPage = { items: PaymentException[]; nextCursor: string | null; limit: number }

const copy = {
  tr: {
    title: 'Ödeme inceleme kuyruğu',
    lead: 'Yalnızca yerel simülatörde uzlaştırma bekleyen kayıtları inceleyin.',
    badge: 'YEREL SİMÜLATÖR · SALT OKUNUR',
    warning: 'Bu liste para hareketi başlatmaz. Tahsilat, iade, serbest bırakma veya hakediş işlemi yapamaz.',
    caseReference: 'Destek vaka referansı', reason: 'İnceleme gerekçesi', load: 'Kayıtları getir', more: 'Daha eski kayıtları getir',
    reasonPrivacy: 'Gerekçeye müşteri veya ödeme verisi yazmayın.',
    loading: 'Ödeme kayıtları yükleniyor…', empty: 'İnceleme bekleyen ödeme kaydı yok.',
    failure: 'Kayıtlar yüklenemedi. Yetkiyi ve vaka bilgilerini kontrol edip yeniden deneyin.',
    attempt: 'Ödeme denemesi', order: 'Sipariş', provider: 'Sağlayıcı', providerValue: 'Yerel simülatör',
    status: 'Durum', statusValue: 'Uzlaştırma bekliyor', amount: 'Tutar',
    capturedAt: 'Tahsilat bildirimi', updatedAt: 'Son güncelleme', event: 'Olay kimliği', reasonCode: 'İnceleme nedeni',
    required: 'En az 3 karakterli vaka referansı ve en az 5 karakterli gerekçe girin.',
  },
  en: {
    title: 'Payment review queue',
    lead: 'Review only local simulator records that need reconciliation.',
    badge: 'LOCAL SIMULATOR · READ ONLY',
    warning: 'This list cannot move money. It cannot capture, refund, release, or pay out funds.',
    caseReference: 'Support case reference', reason: 'Review reason', load: 'Load records', more: 'Load older records',
    reasonPrivacy: 'Do not include customer or payment data in the reason.',
    loading: 'Loading payment records…', empty: 'No payment records need review.',
    failure: 'Could not load records. Check the grant and case details, then try again.',
    attempt: 'Payment attempt', order: 'Order', provider: 'Provider', providerValue: 'Local simulator',
    status: 'Status', statusValue: 'Reconciliation required', amount: 'Amount',
    capturedAt: 'Capture reported', updatedAt: 'Last updated', event: 'Event ID', reasonCode: 'Review reason code',
    required: 'Enter a case reference of at least 3 characters and a reason of at least 5 characters.',
  },
} as const

export function AdminPaymentExceptions({ language = 'tr' }: { language?: 'tr' | 'en' }) {
  const t = copy[language]
  const moneyFormat = new Intl.NumberFormat(language === 'tr' ? 'tr-TR' : 'en-GB', {
    style: 'currency', currency: 'TRY',
  })
  const [caseReference, setCaseReference] = useState('')
  const [reason, setReason] = useState('')
  const [items, setItems] = useState<PaymentException[]>([])
  const [nextCursor, setNextCursor] = useState<string | null>(null)
  const [loaded, setLoaded] = useState(false)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState('')

  async function load(cursor?: string) {
    setError('')
    if (caseReference.trim().length < 3 || reason.trim().length < 5) {
      setError(t.required)
      return
    }
    setBusy(true)
    if (!cursor) { setLoaded(false); setItems([]); setNextCursor(null) }
    try {
      const params = new URLSearchParams({ limit: '25' })
      if (cursor) params.set('cursor', cursor)
      const response = await request('admin/payment-exceptions?' + params.toString(), 'GET', undefined, {
        headers: {
          'X-Moda-Case-Reference': caseReference.trim(),
          'X-Moda-Case-Reason': reason.trim(),
        },
      })
      const page = await response.json() as PaymentExceptionPage
      setItems(current => cursor ? [...current, ...page.items] : page.items)
      setNextCursor(page.nextCursor)
      setLoaded(true)
    } catch (value) {
      if (!cursor) setItems([])
      setNextCursor(null)
      setError(t.failure)
    } finally { setBusy(false) }
  }

  return <section className="admin-payment-exceptions" aria-labelledby="payment-exceptions-title">
    <div className="admin-payment-exceptions-heading">
      <div><p className="section-eyebrow">{language === 'tr' ? 'MODA · FİNANS' : 'MODA · FINANCE'}</p>
        <h2 id="payment-exceptions-title">{t.title}</h2><p>{t.lead}</p></div>
      <span className="payment-exceptions-badge">{t.badge}</span>
    </div>
    <p className="payment-exceptions-policy" role="note">{t.warning}</p>
    <form className="payment-exceptions-form" onSubmit={event => { event.preventDefault(); void load() }}>
      <label>{t.caseReference}<input required minLength={3} maxLength={64} value={caseReference}
        onChange={event => setCaseReference(event.target.value)} /></label>
      <label>{t.reason}<textarea required minLength={5} maxLength={400} rows={3} value={reason}
        onChange={event => setReason(event.target.value)} /><small className="payment-exceptions-reason-note">{t.reasonPrivacy}</small></label>
      <button type="submit" disabled={busy}>{t.load}</button>
    </form>
    {error && <p className="payment-exceptions-error" role="alert">{error}</p>}
    {busy && <p className="payment-exceptions-status" role="status">{t.loading}</p>}
    {!busy && loaded && items.length === 0 && <p className="payment-exceptions-empty" role="status">{t.empty}</p>}
    {items.length > 0 && <div className="payment-exceptions-list" aria-live="polite">
      {items.map(item => <article className="payment-exception-card" key={item.attemptId}>
        <div className="payment-exception-card-heading">
          <h3>{t.attempt} <code>{item.attemptId}</code></h3>
          <span>{t.status}: {t.statusValue}</span>
        </div>
        <dl>
          <div><dt>{t.order}</dt><dd><code>{item.orderId}</code></dd></div>
          <div><dt>{t.provider}</dt><dd>{t.providerValue}</dd></div>
          <div><dt>{t.amount}</dt><dd>{moneyFormat.format(item.amountMinor / 100)}</dd></div>
          <div><dt>{t.capturedAt}</dt><dd><time dateTime={item.capturedAt}>{new Date(item.capturedAt).toLocaleString(language === 'tr' ? 'tr-TR' : 'en-GB')}</time></dd></div>
          <div><dt>{t.updatedAt}</dt><dd><time dateTime={item.updatedAt}>{new Date(item.updatedAt).toLocaleString(language === 'tr' ? 'tr-TR' : 'en-GB')}</time></dd></div>
          {item.eventId && <div><dt>{t.event}</dt><dd><code>{item.eventId}</code></dd></div>}
          {item.rejectionCode && <div><dt>{t.reasonCode}</dt><dd><code>{item.rejectionCode}</code></dd></div>}
        </dl>
      </article>)}
    </div>}
    {nextCursor && <button className="payment-exceptions-more" disabled={busy}
      onClick={() => void load(nextCursor)}>{t.more}</button>}
  </section>
}
