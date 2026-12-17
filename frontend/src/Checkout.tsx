import { useEffect, useState, type FormEvent } from 'react'
import { ApiError, money, request, type Offer } from './catalog'
import { useText, type Language } from './language'
import { OrderItemReview } from './Reviews'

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
type Cart = { id: string; version: number; lines: CartLine[] }
type QuotedLine = {
  offerId: string
  productName: string
  variantLabel: string
  quantity: number
  unitPriceMinor: number
  lineSubtotalMinor: number
}
type CustomerAddress = {
  id: string; recipient: string; phone: string; countryCode: string; city: string; district: string
  neighborhood: string; postalCode: string | null; addressLine1: string; addressLine2: string | null
  deliveryInstructions: string | null; version: number
}
type AddressDraft = Omit<CustomerAddress, 'id' | 'version'>
type DeliveryAddressSnapshot = AddressDraft & { addressId: string; addressVersion: number }
type SellerGroup = {
  sellerId: string
  sellerName: string
  merchandiseSubtotalMinor: number
  deliveryFeeMinor: number
  totalMinor: number
  lines: QuotedLine[]
}
type Quote = {
  quoteId: string
  cartVersion: number
  expiresAt: string
  merchandiseSubtotalMinor: number
  deliverySubtotalMinor: number
  payableTotalMinor: number
  syntheticPricing: boolean
  deliveryAddress: DeliveryAddressSnapshot
  sellerGroups: SellerGroup[]
}
type CheckoutAttempt = { quote: Quote; key: string; submitted: boolean }
type Order = {
  orderId: string
  status: 'reservation_pending' | 'awaiting_payment' | 'reservation_failed' | 'expired' | 'confirmed'
  reservationExpiresAt: string | null
  merchandiseSubtotalMinor: number
  deliverySubtotalMinor: number
  payableTotalMinor: number
  syntheticPricing: boolean
  deliveryAddress: DeliveryAddressSnapshot | null
  sellerOrders: OrderSellerGroup[]
  failureCode?: string | null
}
type OrderLine = QuotedLine & { orderItemId: string; variantId: string; currency: string }
type OrderSellerGroup = {
  sellerOrderId: string; sellerId: string; sellerName: string; status: string
  merchandiseSubtotalMinor: number; deliveryFeeMinor: number; totalMinor: number
  deliveryAddress: AddressDraft | null; lines: OrderLine[]
}
type Shipment = {
  shipmentId: string; orderId: string; sellerOrderId: string; sellerId: string; sellerName: string
  carrier: string; trackingNumber: string; status: 'in_transit' | 'delivered'; createdAt: string; deliveredAt: string | null
  items: Array<{ orderItemId: string; quantity: number }>
}
type OrderShipments = { orderId: string; shipments: Shipment[] }
type ReturnRequest = {
  returnRequestId: string; orderId: string; status: string; reason: string; createdAt: string
  items: Array<{ orderItemId: string; sellerOrderId: string; sellerId: string; sellerName: string; quantity: number }>
}
type OrderReturns = { orderId: string; requests: ReturnRequest[] }
type PaymentAttempt = {
  attemptId: string
  orderId: string
  status: 'pending' | 'captured' | 'failed' | 'reconciliation_required'
  amountMinor: number
  currency: string
  provider: string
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
  address_version_conflict: 'This address changed. Refresh the address before continuing.',
  address_not_found: 'Choose a saved address that belongs to your account.',
  shipping_fee_not_configured: 'Delivery pricing is not configured for this environment.',
  payment_attempt_in_progress: 'A payment attempt is already active for this order.',
  payment_attempt_not_pending: 'This payment attempt can no longer be used.',
  payment_attempt_expired: 'The payment attempt expired. Start another attempt while the stock hold is active.',
}

function checkoutMessage(error: unknown) {
  return error instanceof ApiError && error.code && messages[error.code]
    ? messages[error.code]
    : error instanceof Error ? error.message : 'Request failed.'
}

export function AddToCart({ offer, language, campaignCode }: { offer: Offer; language: Language; campaignCode?: string }) {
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
      await request('cart/items/' + offer.id + '?lang=' + language, 'PUT', { quantity, campaignCode })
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

function Totals({ groups, subtotal, deliverySubtotal, payableTotal, syntheticPricing }:
  { groups: SellerGroup[]; subtotal: number; deliverySubtotal: number; payableTotal: number; syntheticPricing: boolean }) {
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
      <p className="delivery-total-line">{t('Delivery fee')}{syntheticPricing && <small>{t('Development test fee')}</small>}
        <strong>{money.format(group.deliveryFeeMinor / 100)}</strong></p>
      <p>{t('Boutique total')} <strong>{money.format(group.totalMinor / 100)}</strong></p>
    </section>)}
    <p>{t('Merchandise subtotal')} <strong>{money.format(subtotal / 100)}</strong></p>
    <p className="delivery-total-line">{t('Delivery total')}{syntheticPricing && <small>{t('Development test fee')}</small>}
      <strong>{money.format(deliverySubtotal / 100)}</strong></p>
    <p className="checkout-grand-total">{t('Payable total')} <strong>{money.format(payableTotal / 100)}</strong></p>
  </>
}

function DeliveryAddressSummary({ address }: { address: AddressDraft | DeliveryAddressSnapshot }) {
  const t = useText()
  return <section className="delivery-address-summary">
    <h3>{t('Delivering to')}</h3>
    <strong>{address.recipient}</strong>
    <p>{address.addressLine1}{address.addressLine2 ? ', ' + address.addressLine2 : ''}</p>
    <p>{address.neighborhood}, {address.district}, {address.city} · {t('Türkiye')}</p>
    <p>{address.phone}{address.postalCode ? ' · ' + address.postalCode : ''}</p>
    {address.deliveryInstructions && <small>{t('Delivery instructions')}: {address.deliveryInstructions}</small>}
  </section>
}

export function CartPage({ language, customerId }: { language: Language; customerId: string }) {
  const t = useText()
  const storageKey = 'moda.checkout.' + customerId
  const [cart, setCart] = useState<Cart | null>(null)
  const [addresses, setAddresses] = useState<CustomerAddress[]>([])
  const [selectedAddressId, setSelectedAddressId] = useState('')
  const [addressDraft, setAddressDraft] = useState<AddressDraft | null>(null)
  const [editingAddressId, setEditingAddressId] = useState('')
  const [addressMessage, setAddressMessage] = useState('')
  const [addressBusy, setAddressBusy] = useState(false)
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

  useEffect(() => {
    const controller = new AbortController()
    request('customer/addresses', 'GET', undefined, { signal: controller.signal })
      .then(response => response.json())
      .then((result: { items: CustomerAddress[] }) => {
        if (controller.signal.aborted) return
        setAddresses(result.items)
        setSelectedAddressId(current => {
          const saved = sessionStorage.getItem('moda.delivery-address.' + customerId)
          const candidate = current || saved || result.items[0]?.id || ''
          return result.items.some(address => address.id === candidate) ? candidate : (result.items[0]?.id ?? '')
        })
      })
      .catch(error => { if (!controller.signal.aborted) setAddressMessage(checkoutMessage(error)) })
    return () => controller.abort()
  }, [customerId])

  function saveAttempt(value: CheckoutAttempt | null) {
    setAttempt(value)
    if (value) sessionStorage.setItem(storageKey, JSON.stringify(value))
    else sessionStorage.removeItem(storageKey)
  }

  function selectAddress(id: string) {
    setSelectedAddressId(id)
    if (id) sessionStorage.setItem('moda.delivery-address.' + customerId, id)
    saveAttempt(null)
    setAddressMessage('')
  }

  function editAddress(address: CustomerAddress) {
    setSelectedAddressId(address.id)
    sessionStorage.setItem('moda.delivery-address.' + customerId, address.id)
    setEditingAddressId(address.id)
    setAddressDraft({
      recipient: address.recipient, phone: address.phone, countryCode: address.countryCode,
      city: address.city, district: address.district, neighborhood: address.neighborhood,
      postalCode: address.postalCode, addressLine1: address.addressLine1,
      addressLine2: address.addressLine2, deliveryInstructions: address.deliveryInstructions,
    })
    setAddressMessage('')
    saveAttempt(null)
  }

  function startNewAddress() {
    setEditingAddressId('')
    setAddressDraft({ recipient: '', phone: '', countryCode: 'TR', city: '', district: '',
      neighborhood: '', postalCode: null, addressLine1: '', addressLine2: null, deliveryInstructions: null })
    setAddressMessage('')
  }

  async function saveAddress(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    const values = new FormData(event.currentTarget)
    const payload: AddressDraft = {
      recipient: String(values.get('recipient') ?? '').trim(),
      phone: String(values.get('phone') ?? '').trim(), countryCode: 'TR',
      city: String(values.get('city') ?? '').trim(), district: String(values.get('district') ?? '').trim(),
      neighborhood: String(values.get('neighborhood') ?? '').trim(),
      postalCode: String(values.get('postalCode') ?? '').trim() || null,
      addressLine1: String(values.get('addressLine1') ?? '').trim(),
      addressLine2: String(values.get('addressLine2') ?? '').trim() || null,
      deliveryInstructions: String(values.get('deliveryInstructions') ?? '').trim() || null,
    }
    const current = addresses.find(address => address.id === editingAddressId)
    setAddressBusy(true)
    setAddressMessage('')
    try {
      const response = await request(editingAddressId ? 'customer/addresses/' + editingAddressId : 'customer/addresses',
        editingAddressId ? 'PUT' : 'POST', editingAddressId ? { ...payload, expectedVersion: current?.version } : payload)
      const saved: CustomerAddress = await response.json()
      setAddresses(previous => editingAddressId
        ? previous.map(address => address.id === saved.id ? saved : address)
        : [saved, ...previous])
      setSelectedAddressId(saved.id)
      sessionStorage.setItem('moda.delivery-address.' + customerId, saved.id)
      setAddressDraft(null)
      setEditingAddressId('')
      saveAttempt(null)
      setAddressMessage('Address saved.')
    } catch (error) {
      setAddressMessage(checkoutMessage(error))
    } finally {
      setAddressBusy(false)
    }
  }

  async function deleteAddress(address: CustomerAddress) {
    setAddressBusy(true)
    setAddressMessage('')
    try {
      await request('customer/addresses/' + address.id, 'DELETE')
      const remaining = addresses.filter(value => value.id !== address.id)
      setAddresses(remaining)
      if (selectedAddressId === address.id) selectAddress(remaining[0]?.id ?? '')
      if (editingAddressId === address.id) { setAddressDraft(null); setEditingAddressId('') }
      saveAttempt(null)
      setAddressMessage('Address removed.')
    } catch (error) {
      setAddressMessage(checkoutMessage(error))
    } finally {
      setAddressBusy(false)
    }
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
    if (!cart || !selectedAddressId) return
    setBusy(true)
    setMessage('')
    try {
      const quoteRequestStorageKey = `moda.quote-key.${cart.id}.${cart.version}.${selectedAddressId}`
      const quoteRequestKey = sessionStorage.getItem(quoteRequestStorageKey) ?? newPaymentKey()
      sessionStorage.setItem(quoteRequestStorageKey, quoteRequestKey)
      const response = await request('checkout/quote?lang=' + language, 'POST',
        { cartVersion: cart.version, addressId: selectedAddressId }, { headers: { 'Idempotency-Key': quoteRequestKey } })
      const quote: Quote = await response.json()
      sessionStorage.removeItem(quoteRequestStorageKey)
      saveAttempt({ quote, key: newPaymentKey(), submitted: false })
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
      if (error instanceof ApiError && ['quote_expired', 'quote_already_used', 'cart_changed', 'quote_changed', 'idempotency_key_reused'].includes(error.code ?? ''))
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
  const quote = attempt && attempt.quote.deliveryAddress?.addressId === selectedAddressId &&
    (attempt.submitted || attempt.quote.cartVersion === cart?.version) ? attempt.quote : null

  const selectedAddress = addresses.find(address => address.id === selectedAddressId)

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
    {cart && cart.lines.length > 0 && <section className="delivery-address-book" aria-labelledby="delivery-address-title">
      <header><div><p className="section-eyebrow">{t('Delivery')}</p><h2 id="delivery-address-title">{t('Delivery address')}</h2></div>
        {!addressDraft && <button type="button" className="button-secondary" onClick={startNewAddress}>{t('Add address')}</button>}</header>
      <p>{t('Boutiques send each order to this address and enter their own tracking.')}</p>
      {addresses.map(address => <article className={'address-option' + (selectedAddressId === address.id ? ' address-option--selected' : '')} key={address.id}>
        <label><input type="radio" name="delivery-address" value={address.id} checked={selectedAddressId === address.id}
          onChange={() => selectAddress(address.id)} />
          <span><strong>{address.recipient} · {address.city}, {address.district}</strong>
            <small>{address.neighborhood} · {address.addressLine1}{address.addressLine2 ? ', ' + address.addressLine2 : ''}</small>
            <small>{address.phone}</small></span></label>
        <div><button type="button" className="button-secondary" disabled={addressBusy} onClick={() => editAddress(address)}>{t('Edit')}</button>
          <button type="button" className="button-secondary" disabled={addressBusy} onClick={() => void deleteAddress(address)}>{t('Remove')}</button></div>
      </article>)}
      {addresses.length === 0 && !addressDraft && <p role="status">{t('Add a delivery address to continue.')}</p>}
      {addressDraft && <form className="delivery-address-form" onSubmit={event => void saveAddress(event)}>
        <h3>{t(editingAddressId ? 'Edit delivery address' : 'New delivery address')}</h3>
        <div className="address-form-grid">
          <label>{t('Recipient name')}<input name="recipient" maxLength={160} defaultValue={addressDraft.recipient} autoComplete="name" required /></label>
          <label>{t('Phone number')}<input name="phone" maxLength={40} defaultValue={addressDraft.phone} autoComplete="tel" type="tel" required /></label>
          <label>{t('Country')}<input value={t('Türkiye')} readOnly aria-readonly="true" /></label>
          <label>{t('City')}<input name="city" maxLength={80} defaultValue={addressDraft.city} autoComplete="address-level1" required /></label>
          <label>{t('District')}<input name="district" maxLength={80} defaultValue={addressDraft.district} autoComplete="address-level2" required /></label>
          <label>{t('Neighborhood')}<input name="neighborhood" maxLength={120} defaultValue={addressDraft.neighborhood} required /></label>
          <label>{t('Postal code')}<input name="postalCode" maxLength={12} defaultValue={addressDraft.postalCode ?? ''} autoComplete="postal-code" /></label>
          <label className="address-form-wide">{t('Street address')}<input name="addressLine1" maxLength={240} defaultValue={addressDraft.addressLine1} autoComplete="address-line1" required /></label>
          <label className="address-form-wide">{t('Apartment, floor, or unit')}<input name="addressLine2" maxLength={240} defaultValue={addressDraft.addressLine2 ?? ''} autoComplete="address-line2" /></label>
          <label className="address-form-wide">{t('Delivery instructions')}<textarea name="deliveryInstructions" maxLength={400} defaultValue={addressDraft.deliveryInstructions ?? ''} /></label>
        </div>
        <div className="address-form-actions"><button disabled={addressBusy}>{t('Save address')}</button>
          <button type="button" className="button-secondary" disabled={addressBusy} onClick={() => { setAddressDraft(null); setEditingAddressId('') }}>{t('Cancel')}</button></div>
      </form>}
      <p role="status">{t(addressMessage)}</p>
    </section>}
    {cart && cart.lines.length > 0 && !attempt?.submitted && <button onClick={() => void prepareQuote()} disabled={busy || loading || !selectedAddress}>{t('Review quote')}</button>}
    {quote && <section className="checkout-quote">
      <h2>{t('Checkout quote')}</h2>
      <DeliveryAddressSummary address={quote.deliveryAddress} />
      <Totals groups={quote.sellerGroups} subtotal={quote.merchandiseSubtotalMinor}
        deliverySubtotal={quote.deliverySubtotalMinor} payableTotal={quote.payableTotalMinor}
        syntheticPricing={quote.syntheticPricing} />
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
  confirmed: 'Order confirmed',
}

function newPaymentKey() {
  return Array.from(crypto.getRandomValues(new Uint8Array(16)), byte => byte.toString(16).padStart(2, '0')).join('')
}

function paymentKeyFor(orderId: string) {
  const keyName = 'moda.payment-key.' + orderId
  const existing = sessionStorage.getItem(keyName)
  if (existing) return existing
  const key = newPaymentKey()
  sessionStorage.setItem(keyName, key)
  return key
}

function storedPaymentAttempt(orderId: string): PaymentAttempt | null {
  try {
    const value: PaymentAttempt | null = JSON.parse(sessionStorage.getItem('moda.payment-attempt.' + orderId) ?? 'null')
    return value?.orderId === orderId && value.attemptId && value.provider === 'local_simulator' ? value : null
  } catch {
    return null
  }
}

export function OrderPage({ id, language }: { id: string; language: Language }) {
  const t = useText()
  const [order, setOrder] = useState<Order | null>(null)
  const [message, setMessage] = useState('')
  const [attempt, setAttempt] = useState(0)
  const [paymentAttempt, setPaymentAttempt] = useState(() => storedPaymentAttempt(id))
  const [paymentKey, setPaymentKey] = useState(() => paymentKeyFor(id))
  const [paymentBusy, setPaymentBusy] = useState(false)
  const [paymentMessage, setPaymentMessage] = useState('')
  const [shipments, setShipments] = useState<OrderShipments | null>(null)
  const [returnHistory, setReturnHistory] = useState<OrderReturns | null>(null)
  const [fulfillmentRevision, setFulfillmentRevision] = useState(0)
  const [fulfillmentMessage, setFulfillmentMessage] = useState('')
  const [returnReason, setReturnReason] = useState('')
  const [returnLineId, setReturnLineId] = useState('')
  const [returnQuantity, setReturnQuantity] = useState(1)
  const [returnBusy, setReturnBusy] = useState(false)
  const [returnMessage, setReturnMessage] = useState('')
  const [returnRequest, setReturnRequest] = useState<{ returnRequestId: string; status: string } | null>(null)

  function savePaymentAttempt(value: PaymentAttempt | null) {
    setPaymentAttempt(value)
    if (value) sessionStorage.setItem('moda.payment-attempt.' + id, JSON.stringify(value))
    else sessionStorage.removeItem('moda.payment-attempt.' + id)
  }

  async function createPaymentAttempt() {
    setPaymentBusy(true)
    setPaymentMessage('')
    try {
      const response = await request('orders/' + id + '/payment-attempts', 'POST', undefined,
        { headers: { 'Idempotency-Key': paymentKey } })
      const value: PaymentAttempt = await response.json()
      if (value.provider !== 'local_simulator') {
        setPaymentMessage('Payment provider is not available in this local build.')
        return
      }
      savePaymentAttempt(value)
    } catch (error) {
      setPaymentMessage(checkoutMessage(error))
    } finally {
      setPaymentBusy(false)
    }
  }

  async function simulatePayment(outcome: 'capture' | 'failure') {
    if (!paymentAttempt) return
    setPaymentBusy(true)
    setPaymentMessage('')
    try {
      const suffix = outcome === 'capture' ? 'simulate' : 'simulate-failure'
      await request('orders/' + id + '/payment-attempts/' + paymentAttempt.attemptId + '/' + suffix, 'POST')
      if (outcome === 'capture') {
        savePaymentAttempt({ ...paymentAttempt, status: 'captured' })
        setPaymentMessage('Payment recorded. Waiting for order confirmation…')
        setAttempt(value => value + 1)
      } else {
        savePaymentAttempt({ ...paymentAttempt, status: 'failed' })
        setPaymentMessage('Simulated payment failed. You can retry the attempt.')
      }
    } catch (error) {
      setPaymentMessage(checkoutMessage(error))
    } finally {
      setPaymentBusy(false)
    }
  }

  function retryPayment() {
    savePaymentAttempt(null)
    const key = newPaymentKey()
    sessionStorage.setItem('moda.payment-key.' + id, key)
    setPaymentKey(key)
    setPaymentMessage('')
  }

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

  useEffect(() => {
    if (order?.status !== 'confirmed') return
    const controller = new AbortController()
    request('orders/' + id + '/shipments', 'GET', undefined, { signal: controller.signal })
      .then(response => response.json()).then((result: OrderShipments) => {
        if (!controller.signal.aborted) { setShipments(result); setFulfillmentMessage('') }
      })
      .catch(error => { if (!controller.signal.aborted) setFulfillmentMessage(checkoutMessage(error)) })
    return () => controller.abort()
  }, [id, order?.status, fulfillmentRevision])

  useEffect(() => {
    if (order?.status !== 'confirmed') return
    const controller = new AbortController()
    request('orders/' + id + '/returns', 'GET', undefined, { signal: controller.signal })
      .then(response => response.json()).then((result: OrderReturns) => {
        if (!controller.signal.aborted) setReturnHistory(result)
      })
      .catch(error => { if (!controller.signal.aborted) setFulfillmentMessage(checkoutMessage(error)) })
    return () => controller.abort()
  }, [id, order?.status, fulfillmentRevision])

  const deliveredByItem = new Map<string, number>()
  for (const shipment of shipments?.shipments ?? []) {
    if (shipment.status !== 'delivered') continue
    for (const item of shipment.items) deliveredByItem.set(item.orderItemId, (deliveredByItem.get(item.orderItemId) ?? 0) + item.quantity)
  }
  const alreadyRequestedByItem = new Map<string, number>()
  for (const request of returnHistory?.requests ?? [])
    for (const item of request.items)
      alreadyRequestedByItem.set(item.orderItemId, (alreadyRequestedByItem.get(item.orderItemId) ?? 0) + item.quantity)
  const returnableLines = (order?.sellerOrders ?? []).flatMap(group => group.lines
    .filter(line => (deliveredByItem.get(line.orderItemId) ?? 0) > (alreadyRequestedByItem.get(line.orderItemId) ?? 0))
    .map(line => ({ ...line, sellerName: group.sellerName,
      maxReturn: (deliveredByItem.get(line.orderItemId) ?? 0) - (alreadyRequestedByItem.get(line.orderItemId) ?? 0) })))

  async function submitReturn(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    const selectedLineId = returnLineId || returnableLines[0]?.orderItemId
    if (!selectedLineId) return
    setReturnBusy(true)
    setReturnMessage('')
    try {
      const response = await request('orders/' + id + '/returns', 'POST', {
        reason: returnReason,
        items: [{ orderItemId: selectedLineId, quantity: returnQuantity }],
      }, { headers: { 'Idempotency-Key': newPaymentKey() } })
      const result: ReturnRequest = await response.json()
      setReturnRequest(result)
      setReturnHistory(current => ({ orderId: id, requests: [...(current?.requests ?? []), result] }))
      setReturnMessage('Return request received. No refund has been issued.')
      setReturnReason('')
      setReturnLineId('')
      setReturnQuantity(1)
    } catch (error) {
      setReturnMessage(checkoutMessage(error))
    } finally {
      setReturnBusy(false)
    }
  }

  return <section className="workspace cart-workspace">
    {!order && !message && <p role="status">{t('Loading order…')}</p>}
    {order && <>
      <h2>{t(orderLabels[order.status])}</h2>
      {order.reservationExpiresAt && order.status === 'awaiting_payment' && <p>{t('Hold expires')} <time dateTime={order.reservationExpiresAt}>{new Date(order.reservationExpiresAt).toLocaleString(language)}</time></p>}
      {order.failureCode && <p>{t(messages[order.failureCode] ?? 'Review your cart and try again.')}</p>}
      {order.deliveryAddress && <DeliveryAddressSummary address={order.deliveryAddress} />}
      <Totals groups={order.sellerOrders} subtotal={order.merchandiseSubtotalMinor}
        deliverySubtotal={order.deliverySubtotalMinor} payableTotal={order.payableTotalMinor}
        syntheticPricing={order.syntheticPricing} />
      {order.status === 'awaiting_payment' && <section className="local-payment" aria-labelledby="local-payment-title">
        <div>
          <p className="section-eyebrow">{t('Payment')}</p>
          <h3 id="local-payment-title">{t('Local sandbox payment')}</h3>
          <p>{t('This is a local test flow. No real money is charged.')}</p>
        </div>
        {!paymentAttempt && <button type="button" disabled={paymentBusy} onClick={() => void createPaymentAttempt()}>
          {t('Start test payment')}
        </button>}
        {paymentAttempt?.status === 'pending' && <div className="local-payment-actions">
          <p>{t('Payment due')} <strong>{money.format(paymentAttempt.amountMinor / 100)}</strong></p>
          <button type="button" disabled={paymentBusy} onClick={() => void simulatePayment('capture')}>
            {t('Simulate successful payment')}
          </button>
          <button className="button-secondary" type="button" disabled={paymentBusy} onClick={() => void simulatePayment('failure')}>
            {t('Simulate a declined payment')}
          </button>
        </div>}
        {paymentAttempt?.status === 'failed' && <button type="button" disabled={paymentBusy} onClick={retryPayment}>
          {t('Try another test attempt')}
        </button>}
        {paymentAttempt?.status === 'reconciliation_required' && <p role="alert">{t('Payment is being reconciled. Contact support before retrying.')}</p>}
        {paymentAttempt?.status === 'captured' && <p role="status">{t('Payment recorded. Waiting for order confirmation…')}</p>}
        {paymentMessage && <p className="local-payment-message" role="status">{t(paymentMessage)}</p>}
      </section>}
      {order.status === 'confirmed' && <section className="review-panel" aria-labelledby="order-reviews-title">
        <h3 id="order-reviews-title">{t('Review your products')}</h3>
        {order.sellerOrders.flatMap(group => group.lines).map(line =>
          <OrderItemReview key={line.orderItemId} itemId={line.orderItemId} name={line.productName} />)}
      </section>}
      {order.status === 'confirmed' && <section className="fulfillment-panel" aria-labelledby="tracking-title">
        <p className="section-eyebrow">{t('After checkout')}</p>
        <h3 id="tracking-title">{t('Boutique shipping and tracking')}</h3>
        <p>{t('Each boutique ships its own items and updates tracking here.')}</p>
        {shipments && shipments.shipments.length === 0 && <p>{t('Your boutiques have not entered tracking yet.')}</p>}
        {shipments?.shipments.map(shipment => <article className="shipment-card" key={shipment.shipmentId}>
          <div><strong>{shipment.sellerName}</strong><span className={'shipment-status shipment-status--' + shipment.status}>{t(shipment.status === 'delivered' ? 'Reported delivered' : 'In transit')}</span></div>
          <p>{shipment.carrier} · {t('Tracking number')}: <strong>{shipment.trackingNumber}</strong></p>
          <ul>{shipment.items.map(item => {
            const line = order.sellerOrders.flatMap(group => group.lines).find(value => value.orderItemId === item.orderItemId)
            return <li key={item.orderItemId}><span>{line?.productName ?? t('Order item')}</span><small>{item.quantity} × {line?.variantLabel}</small></li>
          })}</ul>
          <small>{new Date(shipment.createdAt).toLocaleString(language)}</small>
        </article>)}
        {(returnHistory?.requests ?? []).map(request => <article className="return-request-card" key={request.returnRequestId}>
          <div><strong>{t('Return request')}</strong><span>{t('Recorded')}</span></div>
          <p>{request.reason}</p>
          <small>{request.items.map(item => `${item.sellerName} · ${item.quantity}`).join(', ')} · {new Date(request.createdAt).toLocaleString(language)}</small>
        </article>)}
        {returnableLines.length > 0 && <form className="return-request-form" onSubmit={event => void submitReturn(event)}>
          <h3>{t('Request a return')}</h3>
          <p>{t('You can record a return request here. This does not approve a return or issue a refund.')}</p>
          <label>{t('Delivered item')}
            <select value={returnLineId || returnableLines[0].orderItemId} onChange={event => {
              setReturnLineId(event.target.value); setReturnQuantity(1)
            }}>
              {returnableLines.map(line => <option key={line.orderItemId} value={line.orderItemId}>
                {line.sellerName} · {line.productName} · {line.variantLabel} (max {line.maxReturn})
              </option>)}
            </select>
          </label>
          <label>{t('Quantity to return')}<input type="number" min="1" max={returnableLines.find(line => line.orderItemId === (returnLineId || returnableLines[0].orderItemId))?.maxReturn ?? 1}
            value={returnQuantity} onChange={event => setReturnQuantity(Number(event.target.value))} required /></label>
          <label>{t('Reason for return')}<textarea value={returnReason} maxLength={500} onChange={event => setReturnReason(event.target.value)} required /></label>
          <button disabled={returnBusy}>{t('Send return request')}</button>
          {returnRequest && <p role="status">{t('Return request recorded.')}</p>}
          <p role="status">{t(returnMessage)}</p>
        </form>}
        {fulfillmentMessage && <p role="alert">{t(fulfillmentMessage)} <button type="button" onClick={() => setFulfillmentRevision(value => value + 1)}>{t('Try again')}</button></p>}
      </section>}
    </>}
    {message && <div role="alert">{t(message)} <button onClick={() => setAttempt(value => value + 1)}>{t('Try again')}</button></div>}
    <a href="/cart">{t('Back to cart')}</a>
  </section>
}

type SellerOrder = OrderSellerGroup & { orderId: string }

export function SellerOrders() {
  const t = useText()
  const [orders, setOrders] = useState<SellerOrder[]>([])
  const [shipments, setShipments] = useState<Record<string, Shipment[]>>({})
  const [message, setMessage] = useState('')
  const [loading, setLoading] = useState(true)
  const [revision, setRevision] = useState(0)
  const [busyId, setBusyId] = useState('')

  useEffect(() => {
    const controller = new AbortController()
    setLoading(true)
    request('seller/orders', 'GET', undefined, { signal: controller.signal })
      .then(response => response.json())
      .then(async (data: { items: SellerOrder[] }) => {
        if (controller.signal.aborted) return
        setOrders(data.items)
        const loaded = await Promise.all(data.items.map(async order => {
          const result = await request(`seller/orders/${order.orderId}/${order.sellerOrderId}/shipments`, 'GET', undefined, { signal: controller.signal })
          const body: OrderShipments = await result.json()
          return [order.sellerOrderId, body.shipments] as const
        }))
        if (!controller.signal.aborted) setShipments(Object.fromEntries(loaded))
      })
      .catch(error => { if (!controller.signal.aborted) setMessage(checkoutMessage(error)) })
      .finally(() => { if (!controller.signal.aborted) setLoading(false) })
    return () => controller.abort()
  }, [revision])

  function remaining(order: SellerOrder, line: OrderLine) {
    const shipped = (shipments[order.sellerOrderId] ?? []).flatMap(shipment => shipment.items)
      .filter(item => item.orderItemId === line.orderItemId).reduce((total, item) => total + item.quantity, 0)
    return Math.max(0, line.quantity - shipped)
  }

  async function createShipment(event: FormEvent<HTMLFormElement>, order: SellerOrder) {
    event.preventDefault()
    const form = event.currentTarget
    const data = new FormData(form)
    const items = order.lines.map(line => ({ orderItemId: line.orderItemId, quantity: Number(data.get('qty-' + line.orderItemId)) }))
      .filter(item => item.quantity > 0)
    if (items.length === 0) { setMessage('Enter at least one quantity to ship.'); return }
    setBusyId(order.sellerOrderId)
    setMessage('')
    try {
      await request(`seller/orders/${order.orderId}/${order.sellerOrderId}/shipments`, 'POST', {
        carrier: data.get('carrier'), trackingNumber: data.get('trackingNumber'), items,
      }, { headers: { 'Idempotency-Key': newPaymentKey() } })
      setRevision(value => value + 1)
    } catch (error) { setMessage(checkoutMessage(error)) }
    finally { setBusyId('') }
  }

  async function markDelivered(order: SellerOrder, shipment: Shipment) {
    setBusyId(shipment.shipmentId)
    setMessage('')
    try {
      await request(`seller/orders/${order.orderId}/${order.sellerOrderId}/shipments/${shipment.shipmentId}/delivered`, 'POST')
      setRevision(value => value + 1)
    } catch (error) { setMessage(checkoutMessage(error)) }
    finally { setBusyId('') }
  }

  return <section className="workspace seller-fulfillment" aria-labelledby="seller-orders-title">
    <p className="section-eyebrow">{t('Order operations')}</p>
    <h2 id="seller-orders-title">{t('Orders and shipping')}</h2>
    <p>{t('Ship each confirmed seller order and enter the tracking details. Delivery status is reported by the boutique.')}</p>
    {loading && <p role="status">{t('Loading orders…')}</p>}
    {!loading && orders.length === 0 && <p>{t('No confirmed orders yet.')}</p>}
    {orders.map(order => <article className="seller-order-card" key={order.sellerOrderId}>
      <header><div><small>{t('Order')} · {order.orderId.slice(0, 8)}</small><h3>{order.sellerName}</h3></div>
        <strong>{money.format(order.totalMinor / 100)}</strong></header>
      {order.deliveryAddress && <DeliveryAddressSummary address={order.deliveryAddress} />}
      <ul>{order.lines.map(line => <li key={line.orderItemId}><span>{line.productName} · {line.variantLabel}</span><small>{t('Quantity')}: {line.quantity}</small></li>)}</ul>
      {(shipments[order.sellerOrderId] ?? []).map(shipment => <div className="shipment-card" key={shipment.shipmentId}>
        <p><strong>{shipment.carrier}</strong> · {t('Tracking number')}: {shipment.trackingNumber}</p>
        <small>{shipment.items.map(item => `${item.quantity} × ${order.lines.find(line => line.orderItemId === item.orderItemId)?.variantLabel ?? ''}`).join(', ')}</small>
        {shipment.status === 'in_transit' ? <button type="button" disabled={busyId === shipment.shipmentId} onClick={() => void markDelivered(order, shipment)}>{t('Mark as delivered')}</button>
          : <span className="shipment-status shipment-status--delivered">{t('Reported delivered')}</span>}
      </div>)}
      {order.lines.some(line => remaining(order, line) > 0) && <form className="shipment-form" onSubmit={event => void createShipment(event, order)}>
        <h4>{t('Enter shipment tracking')}</h4>
        <label>{t('Carrier')}<input name="carrier" maxLength={80} required /></label>
        <label>{t('Tracking number')}<input name="trackingNumber" maxLength={128} required /></label>
        {order.lines.filter(line => remaining(order, line) > 0).map(line => <label key={line.orderItemId}>
          {line.productName} · {line.variantLabel} · {t('Remaining to ship')}: {remaining(order, line)}
          <input name={'qty-' + line.orderItemId} type="number" min="0" max={remaining(order, line)} defaultValue={remaining(order, line)} required />
        </label>)}
        <button disabled={busyId === order.sellerOrderId}>{t('Save tracking')}</button>
      </form>}
    </article>)}
    <p role="status">{t(message)}</p>
  </section>
}
