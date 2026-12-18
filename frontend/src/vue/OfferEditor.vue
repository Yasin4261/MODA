<script setup lang="ts">
import { computed, ref } from 'vue'
import { request, type Variant } from '../catalog'
const props = defineProps<{ variant: Variant; sellerId: string; refresh: () => void; t: (text: string) => string }>()
const existing = computed(() => props.variant.offers.find(offer => offer.sellerId === props.sellerId))
const busy = ref(false), message = ref('')
async function submit(event: Event) {
  const fields = new FormData(event.currentTarget as HTMLFormElement)
  const terms = { priceMinor: Math.round(Number(fields.get('price')) * 100), stock: Number(fields.get('stock')) }
  busy.value = true; message.value = ''
  try { if (existing.value) await request('seller/offers/' + existing.value.id, 'PUT', { terms, version: existing.value.version }); else await request('seller/offers', 'POST', { terms, variantId: props.variant.id }); props.refresh(); message.value = 'Offer saved.' }
  catch (error) { message.value = error instanceof Error ? error.message : 'Request failed.' } finally { busy.value = false }
}
</script>
<template><form class="editor" :aria-label="t('Edit offer for') + ' ' + variant.label" @submit.prevent="submit">
  <label>{{ t('Price (TRY)') }}<input type="number" name="price" min=".01" max="21474836.47" step=".01" required :value="existing && existing.priceMinor / 100"></label>
  <label>{{ t('Stock') }}<input type="number" name="stock" min="0" max="2147483647" required :value="existing?.onHand ?? existing?.stock"></label>
  <button :disabled="busy">{{ t(existing ? 'Update offer' : 'Add offer') }}</button><span role="status">{{ t(message) }}</span>
</form></template>
