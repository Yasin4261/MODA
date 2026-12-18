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

export type OrderTimeline = {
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

export function displayStatus(status: string, t: (text: string) => string) {
  return t(statusLabels[status] ?? status)
}

export const orderIdPattern = /^[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}$/i
export const caseReferencePattern = /^[A-Za-z0-9][A-Za-z0-9._-]{1,62}[A-Za-z0-9]$/
export const orderTimelineReason = 'synthetic_order_timeline_review'

export function isTimelineResponse(value: unknown): value is OrderTimeline {
  if (!value || typeof value !== 'object') return false
  const timeline = value as Partial<OrderTimeline>
  return typeof timeline.orderId === 'string' && typeof timeline.status === 'string' &&
    typeof timeline.currency === 'string' && Number.isSafeInteger(timeline.payableTotalMinor) &&
    typeof timeline.createdAt === 'string' && Array.isArray(timeline.statusEvents) &&
    Array.isArray(timeline.payments?.attempts) && Array.isArray(timeline.payments?.events) &&
    Array.isArray(timeline.fulfillment?.shipments) && Array.isArray(timeline.fulfillment?.returns)
}

export function buildEntries(timeline: OrderTimeline, t: (text: string) => string): TimelineEntry[] {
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

export function formatDate(value: string, locale: string) {
  const date = new Date(value)
  if (Number.isNaN(date.getTime())) return value
  return new Intl.DateTimeFormat(locale, { dateStyle: 'medium', timeStyle: 'short' }).format(date)
}

export function formatMoney(amountMinor: number, currency: string, locale: string) {
  try {
    return new Intl.NumberFormat(locale, { style: 'currency', currency }).format(amountMinor / 100)
  } catch {
    return `${amountMinor} ${currency}`
  }
}
