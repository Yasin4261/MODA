<script setup lang="ts">
import { ref } from 'vue'
import { ApiError, request, type Offer } from '../catalog'
const props = defineProps<{ offer: Offer; language: 'tr' | 'en'; campaignCode?: string; t: (text: string) => string }>()
const busy = ref(false), message = ref('')
const messages: Record<string, string> = {
  cart_empty: 'Add an offer before requesting a quote.', cart_changed: 'Your cart changed. Review it and request a new quote.',
  cart_locked: 'Your current reservation is being processed.', offer_unavailable: 'An offer is unavailable in the requested quantity.',
  offer_inactive: 'An offer is no longer available.', insufficient_stock: 'One or more offers ran out of stock.',
  quote_changed: 'The price changed after you reviewed the quote.', quote_expired: 'Your quote expired. Request a new quote.',
  quote_already_used: 'This quote has already been used.', idempotency_key_reused: 'Review the cart and request a new quote.',
  address_version_conflict: 'This address changed. Refresh the address before continuing.',
  address_not_found: 'Choose a saved address that belongs to your account.', shipping_fee_not_configured: 'Delivery pricing is not configured for this environment.',
  payment_attempt_in_progress: 'A payment attempt is already active for this order.',
  payment_attempt_not_pending: 'This payment attempt can no longer be used.',
  payment_attempt_expired: 'The payment attempt expired. Start another attempt while the stock hold is active.',
}
async function add() {
  busy.value = true; message.value = ''
  try {
    const cart: { lines: Array<{ offerId: string; quantity: number }> } = await (await request('cart?lang=' + props.language, 'GET')).json()
    const quantity = (cart.lines.find(line => line.offerId === props.offer.id)?.quantity ?? 0) + 1
    if (quantity > props.offer.stock) { message.value = messages.offer_unavailable; return }
    await request('cart/items/' + props.offer.id + '?lang=' + props.language, 'PUT', { quantity, campaignCode: props.campaignCode })
    message.value = 'Added to cart.'
  } catch (error) {
    message.value = error instanceof ApiError && error.code && messages[error.code] ? messages[error.code] : error instanceof Error ? error.message : 'Request failed.'
  } finally { busy.value = false }
}
</script>
<template>
  <div class="offer-cart-action">
    <button type="button" :disabled="busy || offer.stock === 0" @click="add">{{ t('Add to cart') }}</button>
    <span role="status">{{ t(message) }}</span>
  </div>
</template>
