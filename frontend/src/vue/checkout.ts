import { ApiError } from '../catalog'
export type CartLine = {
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
export type Cart = { id: string; version: number; lines: CartLine[] }
export type QuotedLine = {
  offerId: string
  productName: string
  variantLabel: string
  quantity: number
  unitPriceMinor: number
  lineSubtotalMinor: number
}
export type CustomerAddress = {
  id: string; recipient: string; phone: string; countryCode: string; city: string; district: string
  neighborhood: string; postalCode: string | null; addressLine1: string; addressLine2: string | null
  deliveryInstructions: string | null; version: number
}
export type AddressDraft = Omit<CustomerAddress, 'id' | 'version'>
export type DeliveryAddressSnapshot = AddressDraft & { addressId: string; addressVersion: number }
export type SellerGroup = {
  sellerId: string
  sellerName: string
  merchandiseSubtotalMinor: number
  deliveryFeeMinor: number
  totalMinor: number
  lines: QuotedLine[]
}
export type Quote = {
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
export type CheckoutAttempt = { quote: Quote; key: string; submitted: boolean }
export type Order = {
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
export type OrderLine = QuotedLine & { orderItemId: string; variantId: string; currency: string }
export type OrderSellerGroup = {
  sellerOrderId: string; sellerId: string; sellerName: string; status: string
  merchandiseSubtotalMinor: number; deliveryFeeMinor: number; totalMinor: number
  deliveryAddress: AddressDraft | null; lines: OrderLine[]
}
export type Shipment = {
  shipmentId: string; orderId: string; sellerOrderId: string; sellerId: string; sellerName: string
  carrier: string; trackingNumber: string; status: 'in_transit' | 'delivered'; createdAt: string; deliveredAt: string | null
  items: Array<{ orderItemId: string; quantity: number }>
}
export type OrderShipments = { orderId: string; shipments: Shipment[] }
export type ReturnRequest = {
  returnRequestId: string; orderId: string; status: string; reason: string; createdAt: string
  items: Array<{ orderItemId: string; sellerOrderId: string; sellerId: string; sellerName: string; quantity: number }>
}
export type OrderReturns = { orderId: string; requests: ReturnRequest[] }
export type PaymentAttempt = {
  attemptId: string
  orderId: string
  status: 'pending' | 'captured' | 'failed' | 'reconciliation_required'
  amountMinor: number
  currency: string
  provider: string
}

export const messages: Record<string, string> = {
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

export function checkoutMessage(error: unknown) {
  return error instanceof ApiError && error.code && messages[error.code]
    ? messages[error.code]
    : error instanceof Error ? error.message : 'Request failed.'
}


export function newPaymentKey() { return Array.from(crypto.getRandomValues(new Uint8Array(16)), byte => byte.toString(16).padStart(2, '0')).join('') }
