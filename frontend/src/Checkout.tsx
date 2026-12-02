import { useEffect, useState, type FormEvent } from 'react'
import { ApiError, money, request, type Offer } from './catalog'
import { useText, type Language } from './language'

type CartLine = {
  id: string
  offerId: string
  quantity: number
  productName: string | null
  variantLabel: string | null
  sellerId: string | null
  sellerName: string | null
  unitPriceMinor: number | null
  available: number
}
type Cart = { version: number; lines: CartLine[] }
type QuotedLine = {
  offerId: string
  productName: string
  variantLabel: string
  quantity: number
  unitPriceMinor: number
  lineSubtotalMinor: number
}
type SellerGroup = {
  sellerId: string
  sellerName: string
  merchandiseSubtotalMinor: number
  lines: QuotedLine[]
}
type Quote = {
  quoteId: string
  cartVersion: number
  expiresAt: string
  merchandiseSubtotalMinor: number
  sellerGroups: SellerGroup[]
}
type CheckoutAttempt = { quote: Quote; key: string; submitted: boolean }
type Order = {
  orderId: string
  status: 'reservation_pending' | 'awaiting_payment' | 'reservation_failed' | 'expired'
  reservationExpiresAt: string | null
  merchandiseSubtotalMinor: number
  sellerOrders: SellerGroup[]
  failureCode?: string | null
}

const messages: Record<string, string> = {
  cart_empty: 'Add an offer before requesting a quote.',
  cart_changed: 'Your cart changed. Review it and request a new quote.',
  cart_locked: 'Your current reservation is being processed.',
  offer_unavailable: 'An offer is unavailable in the requested quantity.',
  offer_inactive: 'An offer is no longer available.',
  insufficient_stock: 'One or more offers ran out of stock.',
  quote_changed: 'The price changed after you reviewed the quote.',
  quote_expired: 'Your quote expired. Request a new quote.',
  quote_already_used: 'This quote has already been used.',
  idempotency_key_reused: 'Review the cart and request a new quote.',
}

function checkoutMessage(error: unknown) {
  return error instanceof ApiError && error.code && messages[error.code]
    ? messages[error.code]
    : error instanceof Error ? error.message : 'Request failed.'
}

export function AddToCart({ offer, language }: { offer: Offer; language: Language }) {
  const t = useText()
  const [busy, setBusy] = useState(false)
  const [message, setMessage] = useState('')

  async function add() {
    setBusy(true)
    setMessage('')
    try {
      const cart: Cart = await (await request('cart?lang=' + language, 'GET')).json()
      const quantity = (cart.lines.find(line => line.offerId === offer.id)?.quantity ?? 0) + 1
      if (quantity > offer.stock) {
        setMessage(messages.offer_unavailable)
        return
      }
      await request('cart/items/' + offer.id + '?lang=' + language, 'PUT', { quantity })
      setMessage('Added to cart.')
    } catch (error) {
      setMessage(checkoutMessage(error))
    } finally {
      setBusy(false)
    }
  }

  return <div className="offer-cart-action">
    <button type="button" onClick={() => void add()} disabled={busy || offer.stock === 0}>{t('Add to cart')}</button>
    <span role="status">{t(message)}</span>
  </div>
}

function restoreAttempt(storageKey: string): CheckoutAttempt | null {
  try {
    const saved: CheckoutAttempt | null = JSON.parse(sessionStorage.getItem(storageKey) ?? 'null')
    return saved?.quote?.quoteId && saved.key ? saved : null
  } catch {
    return null
  }
}

function Totals({ groups, subtotal }: { groups: SellerGroup[]; subtotal: number }) {
  const t = useText()
  return <>
    {groups.map(group => <section className="cart-group" key={group.sellerId}>
      <h3>{group.sellerName}</h3>
      <ul>{group.lines.map(line => <li key={line.offerId}>
        <span>{line.productName} · {line.variantLabel}</span>
        <strong>{money.format(line.lineSubtotalMinor / 100)}</strong>
        <small>{line.quantity} × {money.format(line.unitPriceMinor / 100)}</small>
      </li>)}</ul>
      <p>{t('Boutique subtotal')} <strong>{money.format(group.merchandiseSubtotalMinor / 100)}</strong></p>
    </section>)}
    <p>{t('Merchandise subtotal')} <strong>{money.format(subtotal / 100)}</strong></p>
  </>
}

export function CartPage({ language, customerId }: { language: Language; customerId: string }) {
  const t = useText()
  const storageKey = 'moda.checkout.' + customerId
  const [cart, setCart] = useState<Cart | null>(null)
  const [attempt, setAttempt] = useState(() => restoreAttempt(storageKey))
  const [busy, setBusy] = useState(false)
  const [loading, setLoading] = useState(true)
  const [message, setMessage] = useState('')
  const [reload, setReload] = useState(0)

  useEffect(() => {
    const controller = new AbortController()
    setLoading(true)
    setMessage('')
    request('cart?lang=' + language, 'GET', undefined, { signal: controller.signal })
      .then(response => response.json()).then(result => { if (!controller.signal.aborted) setCart(result) })
      .catch(error => { if (!controller.signal.aborted) setMessage(checkoutMessage(error)) })
      .finally(() => { if (!controller.signal.aborted) setLoading(false) })
    return () => controller.abort()
  }, [language, reload])

  function saveAttempt(value: CheckoutAttempt | null) {
    setAttempt(value)
    if (value) sessionStorage.setItem(storageKey, JSON.stringify(value))
    else sessionStorage.removeItem(storageKey)
  }

  async function updateLine(offerId: string, quantity: number | null) {
    setBusy(true)
    setMessage('')
    try {
      const response = await request('cart/items/' + offerId + '?lang=' + language,
        quantity === null ? 'DELETE' : 'PUT', quantity === null ? undefined : { quantity })
      setCart(await response.json())
      saveAttempt(null)
    } catch (error) {
      setMessage(checkoutMessage(error))
    } finally {
      setBusy(false)
    }
  }

  async function prepareQuote() {
    if (!cart) return
    setBusy(true)
    setMessage('')
    try {
      const response = await request('checkout/quote?lang=' + language, 'POST', { cartVersion: cart.version })
      const key = Array.from(crypto.getRandomValues(new Uint8Array(16)), byte => byte.toString(16).padStart(2, '0')).join('')
      saveAttempt({ quote: await response.json(), key, submitted: false })
    } catch (error) {
      setMessage(checkoutMessage(error))
    } finally {
      setBusy(false)
    }
  }

  async function reserve() {
    if (!attempt) return
    setBusy(true)
    setMessage('')
    saveAttempt({ ...attempt, submitted: true })
    try {
      const response = await request('orders', 'POST', { quoteId: attempt.quote.quoteId }, { headers: { 'Idempotency-Key': attempt.key } })
      const order: Order = await response.json()
      saveAttempt(null)
      window.location.assign('/orders/' + order.orderId)
    } catch (error) {
      if (error instanceof ApiError && ['quote_expired', 'quote_already_used', 'cart_changed', 'idempotency_key_reused'].includes(error.code ?? ''))
        saveAttempt(null)
      setMessage(checkoutMessage(error))
    } finally {
      setBusy(false)
    }
  }

  function updateQuantity(event: FormEvent<HTMLFormElement>, offerId: string) {
    event.preventDefault()
    void updateLine(offerId, Number(new FormData(event.currentTarget).get('quantity')))
  }

  const groups = new Map<string | null, CartLine[]>()
  for (const line of cart?.lines ?? []) {
    const lines = groups.get(line.sellerId) ?? []
    lines.push(line)
    groups.set(line.sellerId, lines)
  }
  const quote = attempt && (attempt.submitted || attempt.quote.cartVersion === cart?.version) ? attempt.quote : null

  return <section className="workspace cart-workspace">
    {loading && <p role="status">{t('Loading cart…')}</p>}
    {!loading && cart?.lines.length === 0 && <p>{t('Your cart is empty.')}</p>}
    {Array.from(groups, ([sellerId, lines]) => <section className="cart-group" key={sellerId ?? 'unavailable'}>
      <h2>{lines[0].sellerName ?? t('Unavailable offers')}</h2>
      <ul>{lines.map(line => <li key={line.id}>
        <span>{line.productName ?? t('Unavailable offer')}{line.variantLabel && ' · ' + line.variantLabel}</span>
        {line.unitPriceMinor !== null && <strong>{money.format(line.unitPriceMinor / 100)}</strong>}
        {line.quantity > line.available && <small>{t(messages.offer_unavailable)}</small>}
        <form className="cart-quantity" key={line.quantity} onSubmit={event => updateQuantity(event, line.offerId)}>
          <label>{t('Quantity')}<input name="quantity" type="number" min="1" max={Math.max(line.available, 1)} defaultValue={line.quantity} required /></label>
          <button disabled={busy || attempt?.submitted || line.available === 0}>{t('Update quantity')}</button>
          <button type="button" onClick={() => void updateLine(line.offerId, null)} disabled={busy || attempt?.submitted}>{t('Remove')}</button>
        </form>
      </li>)}</ul>
    </section>)}
    {cart && cart.lines.length > 0 && !attempt?.submitted && <button onClick={() => void prepareQuote()} disabled={busy || loading}>{t('Review quote')}</button>}
    {quote && <section className="checkout-quote">
      <h2>{t('Checkout quote')}</h2>
      <Totals groups={quote.sellerGroups} subtotal={quote.merchandiseSubtotalMinor} />
      <button onClick={() => void reserve()} disabled={busy}>{t(attempt?.submitted ? 'Resume reservation' : 'Reserve stock')}</button>
    </section>}
    <p role="status">{t(message)}</p>
    {!loading && !cart && message && <button onClick={() => setReload(value => value + 1)}>{t('Try again')}</button>}
  </section>
}

const orderLabels: Record<Order['status'], string> = {
  reservation_pending: 'Reserving stock…',
  awaiting_payment: 'Stock reserved',
  reservation_failed: 'Reservation failed',
  expired: 'Reservation expired',
}

export function OrderPage({ id, language }: { id: string; language: Language }) {
  const t = useText()
  const [order, setOrder] = useState<Order | null>(null)
  const [message, setMessage] = useState('')
  const [attempt, setAttempt] = useState(0)

  useEffect(() => {
    const controller = new AbortController()
    let poll = 0
    async function read() {
      try {
        const response = await request('orders/' + id, 'GET', undefined, { signal: controller.signal })
        const next: Order = await response.json()
        if (controller.signal.aborted) return
        setOrder(next)
        setMessage('')
        if (next.status === 'reservation_pending' || next.status === 'awaiting_payment')
          poll = window.setTimeout(() => void read(), 2000)
      } catch (error) {
        if (!controller.signal.aborted) setMessage(checkoutMessage(error))
      }
    }
    void read()
    return () => { controller.abort(); window.clearTimeout(poll) }
  }, [id, attempt])

  return <section className="workspace cart-workspace">
    {!order && !message && <p role="status">{t('Loading order…')}</p>}
    {order && <>
      <h2>{t(orderLabels[order.status])}</h2>
      {order.reservationExpiresAt && order.status === 'awaiting_payment' && <p>{t('Hold expires')} <time dateTime={order.reservationExpiresAt}>{new Date(order.reservationExpiresAt).toLocaleString(language)}</time></p>}
      {order.failureCode && <p>{t(messages[order.failureCode] ?? 'Review your cart and try again.')}</p>}
      <Totals groups={order.sellerOrders} subtotal={order.merchandiseSubtotalMinor} />
    </>}
    {message && <div role="alert">{t(message)} <button onClick={() => setAttempt(value => value + 1)}>{t('Try again')}</button></div>}
    <a href="/cart">{t('Back to cart')}</a>
  </section>
}
