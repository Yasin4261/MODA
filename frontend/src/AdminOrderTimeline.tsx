import { useContext, useId, useState, type FormEvent } from 'react'
import { hasGlobalAdminGrant, request, type Session } from './catalog'
import { LanguageContext, useText } from './language'
import './admin-order-timeline.css'

type OrderStatusEvent = {
  previousStatus: string | null
  status: string
  occurredAt: string
  isBaseline?: boolean
}

type PaymentAttempt = {
  attemptId: string
  status: string
  amountMinor: number
  currency: string
  createdAt: string
  updatedAt: string
  capturedAt: string | null
}

type PaymentEvent = {
  attemptId: string
  outcome: string
  status: string
  receivedAt: string
  processedAt: string | null
}

type FulfillmentTimelineLine = {
  orderItemId: string
  sellerOrderId: string
  sellerId: string
  quantity: number
}

type FulfillmentShipment = {
  shipmentId: string
  status: string
  createdAt: string
  deliveredAt: string | null
  items: FulfillmentTimelineLine[]
}

type FulfillmentReturn = {
  returnRequestId: string
  status: string
  createdAt: string
  items: FulfillmentTimelineLine[]
}

type OrderTimeline = {
  orderId: string
  status: string
  currency: string
  payableTotalMinor: number
  createdAt: string
  statusEvents: OrderStatusEvent[]
  payments: { attempts: PaymentAttempt[]; events: PaymentEvent[] }
  fulfillment: { shipments: FulfillmentShipment[]; returns: FulfillmentReturn[] }
}

type TimelineEntry = {
  key: string
  occurredAt: string
  group: 'order' | 'payment' | 'fulfillment'
  title: string
  state: string
  transition?: string
  lines?: FulfillmentTimelineLine[]
}

const statusLabels: Record<string, string> = {
  reservation_pending: 'Reservation pending',
  awaiting_payment: 'Awaiting payment',
  reservation_failed: 'Reservation failed',
  expired: 'Reservation expired',
  confirmed: 'Confirmed',
  pending: 'Pending',
  captured: 'Captured',
  failed: 'Failed',
  reconciliation_required: 'Reconciliation required',
  processed: 'Processed',
  rejected: 'Rejected',
  duplicate: 'Duplicate',
  in_transit: 'In transit',
  delivered: 'Delivered',
  requested: 'Requested',
  approved: 'Approved',
  declined: 'Declined',
}

function displayStatus(status: string, t: (text: string) => string) {
  return t(statusLabels[status] ?? status)
}

const orderIdPattern = /^[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}$/i
const caseReferencePattern = /^[A-Za-z0-9][A-Za-z0-9._-]{1,62}[A-Za-z0-9]$/
const orderTimelineReason = 'synthetic_order_timeline_review'

function isTimelineResponse(value: unknown): value is OrderTimeline {
  if (!value || typeof value !== 'object') return false
  const timeline = value as Partial<OrderTimeline>
  return typeof timeline.orderId === 'string' && typeof timeline.status === 'string' &&
    typeof timeline.currency === 'string' && Number.isSafeInteger(timeline.payableTotalMinor) &&
    typeof timeline.createdAt === 'string' && Array.isArray(timeline.statusEvents) &&
    Array.isArray(timeline.payments?.attempts) && Array.isArray(timeline.payments?.events) &&
    Array.isArray(timeline.fulfillment?.shipments) && Array.isArray(timeline.fulfillment?.returns)
}

function buildEntries(timeline: OrderTimeline, t: (text: string) => string): TimelineEntry[] {
  const entries: TimelineEntry[] = []

  for (const [index, event] of timeline.statusEvents.entries()) {
    entries.push({
      key: `order-${index}-${event.occurredAt}`,
      occurredAt: event.occurredAt,
      group: 'order',
      title: event.isBaseline ? t('Status snapshot at timeline rollout') :
        event.previousStatus ? t('Order status updated') : t('Order created'),
      state: displayStatus(event.status, t),
      transition: !event.isBaseline && event.previousStatus ? `${displayStatus(event.previousStatus, t)} → ${displayStatus(event.status, t)}` : undefined,
    })
  }

  for (const attempt of timeline.payments.attempts) {
    entries.push({
      key: `payment-attempt-${attempt.attemptId}`,
      occurredAt: attempt.updatedAt || attempt.createdAt,
      group: 'payment',
      title: t('Payment attempt'),
      state: displayStatus(attempt.status, t),
    })
  }

  for (const [index, event] of timeline.payments.events.entries()) {
    entries.push({
      key: `payment-event-${event.attemptId}-${index}-${event.receivedAt}`,
      occurredAt: event.processedAt || event.receivedAt,
      group: 'payment',
      title: t('Payment event'),
      state: displayStatus(event.status, t),
      transition: event.outcome ? `${t('Outcome')}: ${displayStatus(event.outcome, t)}` : undefined,
    })
  }

  for (const shipment of timeline.fulfillment.shipments) {
    entries.push({
      key: `shipment-${shipment.shipmentId}`,
      occurredAt: shipment.createdAt,
      group: 'fulfillment',
      title: t('Shipment'),
      state: displayStatus(shipment.status, t),
      lines: shipment.items,
    })
    if (shipment.deliveredAt) {
      entries.push({
        key: `shipment-delivered-${shipment.shipmentId}`,
        occurredAt: shipment.deliveredAt,
        group: 'fulfillment',
        title: t('Shipment delivery reported'),
        state: displayStatus('delivered', t),
      })
    }
  }

  for (const returnRequest of timeline.fulfillment.returns) {
    entries.push({
      key: `return-${returnRequest.returnRequestId}`,
      occurredAt: returnRequest.createdAt,
      group: 'fulfillment',
      title: t('Return request'),
      state: displayStatus(returnRequest.status, t),
      lines: returnRequest.items,
    })
  }

  return entries.map((entry, index) => ({ ...entry, sortOrder: index }))
    .sort((left, right) => new Date(left.occurredAt).getTime() - new Date(right.occurredAt).getTime() ||
      left.sortOrder - right.sortOrder)
    .map(({ sortOrder: _sortOrder, ...entry }) => entry)
}

function formatDate(value: string, locale: string) {
  const date = new Date(value)
  if (Number.isNaN(date.getTime())) return value
  return new Intl.DateTimeFormat(locale, { dateStyle: 'medium', timeStyle: 'short' }).format(date)
}

function formatMoney(amountMinor: number, currency: string, locale: string) {
  try {
    return new Intl.NumberFormat(locale, { style: 'currency', currency }).format(amountMinor / 100)
  } catch {
    return `${amountMinor} ${currency}`
  }
}

export function AdminOrderTimeline({ session }: { session: Session }) {
  const t = useText()
  const language = useContext(LanguageContext)
  const locale = language === 'tr' ? 'tr-TR' : 'en-GB'
  const id = useId()
  const [orderId, setOrderId] = useState('')
  const [caseReference, setCaseReference] = useState('')
  const [timeline, setTimeline] = useState<OrderTimeline | null>(null)
  const [busy, setBusy] = useState(false)
  const [loaded, setLoaded] = useState(false)
  const [error, setError] = useState('')

  async function search(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    const requestedOrderId = orderId.trim()
    const requestedCaseReference = caseReference.trim()
    if (!orderIdPattern.test(requestedOrderId)) {
      setError(t('Enter a valid order UUID.'))
      setTimeline(null)
      return
    }
    if (!caseReferencePattern.test(requestedCaseReference)) {
      setError(t('Enter a valid opaque case reference.'))
      setTimeline(null)
      return
    }

    setBusy(true)
    setLoaded(false)
    setError('')
    setTimeline(null)
    try {
      const response = await request(
        `admin/orders/${encodeURIComponent(requestedOrderId)}/timeline`,
        'GET',
        undefined,
        { headers: {
          'X-Moda-Case-Reference': requestedCaseReference,
          'X-Moda-Reason-Code': orderTimelineReason,
        } },
      )
      const result: unknown = await response.json()
      if (!isTimelineResponse(result) || result.orderId.toLowerCase() !== requestedOrderId.toLowerCase())
        throw new Error('invalid_timeline_response')
      setTimeline(result)
      setLoaded(true)
    } catch {
      setError(t('Could not load this order timeline. Check the ID and your access, then try again.'))
    } finally {
      setBusy(false)
    }
  }

  const entries = timeline ? buildEntries(timeline, t) : []

  if (session.role !== 'Admin' || !hasGlobalAdminGrant(session, 'orders.timeline.read')) {
    return <section className="admin-order-timeline" aria-labelledby={`${id}-title`}>
      <h2 id={`${id}-title`}>{t('Order timeline')}</h2>
      <p className="admin-order-timeline-error" role="alert">
        {t('You do not have permission to read order timelines.')}
      </p>
    </section>
  }

  return <section className="admin-order-timeline" aria-labelledby={`${id}-title`} aria-busy={busy}>
    <div className="admin-order-timeline-heading">
      <div>
        <p className="admin-order-timeline-eyebrow">{t('MODA · ORDER OPERATIONS')}</p>
        <h2 id={`${id}-title`}>{t('Order timeline')}</h2>
        <p>{t('Review order status, payment, and fulfillment events. This read is recorded.')}</p>
      </div>
      <span className="admin-order-timeline-badge">{t('READ ONLY · CASE LOGGED')}</span>
    </div>

    <p className="admin-order-timeline-note" role="note">
      {t('Use the exact order ID and an opaque case reference. Customer contact details, addresses, and payment credentials are not shown.')}
    </p>

    <form className="admin-order-timeline-form" onSubmit={event => void search(event)}>
      <label htmlFor={`${id}-order`}>{t('Exact order ID')}
        <input id={`${id}-order`} name="orderId" type="text" required minLength={36} maxLength={36}
          pattern="[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}"
          autoComplete="off" spellCheck={false} value={orderId}
          aria-describedby={`${id}-order-help`} onChange={event => setOrderId(event.target.value)} />
        <small id={`${id}-order-help`}>{t('Enter the complete 36-character order UUID.')}</small>
      </label>
      <label htmlFor={`${id}-case`}>{t('Support case reference')}
        <input id={`${id}-case`} name="caseReference" type="text" required minLength={3} maxLength={64}
          pattern="(?!.*[0-9](?:[._\x2d]?[0-9]){11})[A-Za-z0-9][A-Za-z0-9._\x2d]{1,62}[A-Za-z0-9]"
          autoComplete="off" spellCheck={false}
          value={caseReference} aria-describedby={`${id}-case-help`} onChange={event => setCaseReference(event.target.value)} />
        <small id={`${id}-case-help`}>{t('Use an opaque reference with letters, numbers, dots, dashes, or underscores. Do not include personal or payment data; sequences of 12 or more digits are rejected even with separators.')}</small>
      </label>
      <button type="submit" disabled={busy}>{busy ? t('Loading timeline…') : t('Search order timeline')}</button>
    </form>

    {error && <p className="admin-order-timeline-error" role="alert">{error}</p>}
    {busy && <p className="admin-order-timeline-loading" role="status">{t('Loading order history…')}</p>}
    {!busy && !error && !loaded && <p className="admin-order-timeline-empty" role="status">
      {t('Enter an order ID and case reference to view its timeline.')}
    </p>}

    {timeline && <>
      <dl className="admin-order-timeline-summary">
        <div><dt>{t('Order ID')}</dt><dd><code>{timeline.orderId}</code></dd></div>
        <div><dt>{t('Current order status')}</dt><dd>{displayStatus(timeline.status, t)}</dd></div>
        <div><dt>{t('Payable total')}</dt><dd>{formatMoney(timeline.payableTotalMinor, timeline.currency, locale)}</dd></div>
        <div><dt>{t('Order created')}</dt><dd><time dateTime={timeline.createdAt}>{formatDate(timeline.createdAt, locale)}</time></dd></div>
      </dl>
      <div className="admin-order-timeline-events" aria-labelledby={`${id}-events-title`}>
        <h3 id={`${id}-events-title`}>{t('Lifecycle events')}</h3>
        {entries.length === 0
          ? <p className="admin-order-timeline-empty" role="status">{t('No lifecycle events are available for this order.')}</p>
          : <ol>
            {entries.map(entry => <li className={`admin-order-timeline-event admin-order-timeline-event--${entry.group}`} key={entry.key}>
              <article>
                <div className="admin-order-timeline-event-heading">
                  <div><p>{t(entry.group === 'order' ? 'Order' : entry.group === 'payment' ? 'Payment' : 'Fulfillment')}</p>
                    <h4>{entry.title}</h4></div>
                  <span className="admin-order-timeline-event-state">{entry.state}</span>
                </div>
                {entry.transition && <p className="admin-order-timeline-transition">{entry.transition}</p>}
                {entry.lines && entry.lines.length > 0 && <ul className="admin-order-timeline-lines"
                  aria-label={t('Affected order lines')}>
                  {entry.lines.map(line => <li className="admin-order-timeline-line" key={line.orderItemId}>
                    <dl>
                      <div className="admin-order-timeline-line-item">
                        <dt>{t('Order item ID')}</dt><dd><code>{line.orderItemId}</code></dd>
                      </div>
                      <div><dt>{t('Seller ID')}</dt><dd><code>{line.sellerId}</code></dd></div>
                      <div><dt>{t('Quantity')}</dt><dd>{line.quantity}</dd></div>
                    </dl>
                  </li>)}
                </ul>}
                <time dateTime={entry.occurredAt}>{formatDate(entry.occurredAt, locale)}</time>
              </article>
            </li>)}
          </ol>}
      </div>
    </>}
  </section>
}
