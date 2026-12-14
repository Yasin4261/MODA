import { useEffect, useRef, useState, type FormEvent } from 'react'
import { request } from './catalog'
import { useText } from './language'
import './admin-returns-queue.css'

type ReturnRequestItem = {
  orderItemId: string
  sellerOrderId: string
  sellerId: string
  sellerName: string
  quantity: number
}

type ReturnRequest = {
  returnRequestId: string
  orderId: string
  createdAt: string
  status: string
  reason: string
  items: ReturnRequestItem[]
}

type ReturnRequestPage = {
  items: ReturnRequest[]
  nextCursor: string | null
  limit: number
}

const caseReferencePattern = '(?!.*[0-9](?:[._\\x2d]?[0-9]){11})[A-Za-z0-9][A-Za-z0-9._\\x2d]{1,62}[A-Za-z0-9]'

function formatDate(value: string, language: 'tr' | 'en') {
  const date = new Date(value)
  return Number.isNaN(date.valueOf())
    ? value
    : new Intl.DateTimeFormat(language === 'tr' ? 'tr-TR' : 'en-GB', {
      dateStyle: 'medium', timeStyle: 'short',
    }).format(date)
}

export function AdminReturnsQueue({ language = 'tr' }: { language?: 'tr' | 'en' }) {
  const t = useText()
  const [caseReference, setCaseReference] = useState('')
  const [items, setItems] = useState<ReturnRequest[]>([])
  const [nextCursor, setNextCursor] = useState<string | null>(null)
  const [loaded, setLoaded] = useState(false)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState('')
  const controllerRef = useRef<AbortController | null>(null)

  useEffect(() => () => controllerRef.current?.abort(), [])

  function clearResults() {
    setItems([])
    setNextCursor(null)
    setLoaded(false)
    setError('')
  }

  async function load(cursor?: string) {
    const reference = caseReference.trim()
    if (reference.length < 3 || reference.length > 64 || !/^[A-Za-z0-9][A-Za-z0-9._-]{1,62}[A-Za-z0-9]$/.test(reference)) {
      setError(t('Enter a valid 3–64 character case reference.'))
      return
    }

    const controller = new AbortController()
    controllerRef.current?.abort()
    controllerRef.current = controller
    setError('')
    if (!cursor) clearResults()
    setBusy(true)
    try {
      const query = new URLSearchParams({ limit: '25' })
      if (cursor) query.set('cursor', cursor)
      const response = await request(`admin/return-requests?${query.toString()}`, 'GET', undefined, {
        headers: {
          'X-Moda-Case-Reference': reference,
          'X-Moda-Reason-Code': 'synthetic_return_review',
        },
        signal: controller.signal,
      })
      const page = await response.json() as ReturnRequestPage
      if (!Array.isArray(page.items) || (page.nextCursor !== null && typeof page.nextCursor !== 'string')) {
        throw new Error('Invalid return request page')
      }
      setItems(current => cursor ? [...current, ...page.items] : page.items)
      setNextCursor(page.nextCursor)
      setLoaded(true)
    } catch {
      if (controller.signal.aborted) return
      if (!cursor) {
        setItems([])
        setNextCursor(null)
      }
      setError(t('Could not load return requests. Check the grant and case details, then try again.'))
    } finally {
      if (!controller.signal.aborted) setBusy(false)
    }
  }

  function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    void load()
  }

  return <section className="admin-return-requests" role="region" aria-labelledby="admin-return-requests-title">
    <div className="admin-return-requests-heading">
      <div>
        <p className="admin-return-requests-eyebrow">{t('MODA · FULFILLMENT')}</p>
        <h2 id="admin-return-requests-title">{t('Return request review queue')}</h2>
        <p>{t('Review synthetic customer return requests. This access will be logged under your case reference.')}</p>
      </div>
      <span className="admin-return-requests-badge">{t('READ ONLY · REQUESTED')}</span>
    </div>

    <p className="admin-return-requests-policy" role="note">
      {t('This queue is for review only. It cannot approve or reject return requests, or issue refunds.')}
    </p>

    <form className="admin-return-requests-form" onSubmit={submit}>
      <label htmlFor="admin-return-case-reference">{t('Support case reference')}
        <input
          id="admin-return-case-reference"
          autoComplete="off"
          required
          minLength={3}
          maxLength={64}
          pattern={caseReferencePattern}
          aria-describedby="admin-return-case-note"
          value={caseReference}
          disabled={busy}
          onChange={event => { setCaseReference(event.target.value); clearResults() }}
        />
        <small id="admin-return-case-note">{t('Use an opaque case reference; do not include customer or payment data. Sequences of 12 or more digits are rejected, even with separators.')}</small>
      </label>
      <label htmlFor="admin-return-reason-code">{t('Review reason code')}
        <select id="admin-return-reason-code" value="synthetic_return_review" disabled>
          <option value="synthetic_return_review">{t('Synthetic return review')}</option>
        </select>
      </label>
      <button type="submit" disabled={busy}>{t('Load return requests')}</button>
    </form>

    {error && <p className="admin-return-requests-error" role="alert">{error}</p>}
    {busy && <p className="admin-return-requests-status" role="status">{t('Loading return requests…')}</p>}
    {!busy && loaded && items.length === 0 && <p className="admin-return-requests-empty" role="status">{t('No synthetic return requests are available.')}</p>}
    {!loaded && !busy && !error && <p className="admin-return-requests-hint">{t('Enter a case reference to load the review queue.')}</p>}

    {items.length > 0 && <div className="admin-return-requests-list" aria-live="polite">
      {items.map(returnRequest => {
        const requested = returnRequest.status.toLowerCase() === 'requested'
        return <article className="admin-return-card" key={returnRequest.returnRequestId}>
          <div className="admin-return-card-heading">
            <h3>{t('Return request')} <code>{returnRequest.returnRequestId}</code></h3>
            <span className="admin-return-status">
              {requested ? t('Requested · review only') : returnRequest.status}
            </span>
          </div>
          <dl className="admin-return-summary">
            <div><dt>{t('Order')}</dt><dd><code>{returnRequest.orderId}</code></dd></div>
            <div><dt>{t('Requested at')}</dt><dd><time dateTime={returnRequest.createdAt}>{formatDate(returnRequest.createdAt, language)}</time></dd></div>
          </dl>
          <div className="admin-return-reason">
            <h4>{t('Customer reason')}</h4>
            <p>{returnRequest.reason}</p>
          </div>
          <section className="admin-return-items" aria-label={t('Returned order items')}>
            <h4>{t('Affected seller items')}</h4>
            {returnRequest.items.length === 0
              ? <p>{t('No seller order items were included.')}</p>
              : <ul>{returnRequest.items.map((item, index) => <li key={`${item.sellerOrderId}:${item.orderItemId}:${index}`}>
                <dl>
                  <div><dt>{t('Order item')}</dt><dd><code>{item.orderItemId}</code></dd></div>
                  <div><dt>{t('Seller order')}</dt><dd><code>{item.sellerOrderId}</code></dd></div>
                  <div><dt>{t('Boutique')}</dt><dd>{item.sellerName} <span className="admin-return-seller-id">({item.sellerId})</span></dd></div>
                  <div><dt>{t('Quantity')}</dt><dd>{item.quantity}</dd></div>
                </dl>
              </li>)}</ul>}
          </section>
        </article>
      })}
    </div>}

    {nextCursor && <button className="admin-return-requests-more" type="button" disabled={busy}
      onClick={() => void load(nextCursor)}>
      {busy ? t('Loading older requests…') : t('Load older requests')}
    </button>}
  </section>
}
