<script setup lang="ts">
import { computed, ref, watch, onMounted, onUnmounted } from 'vue'
import ProductGallery from './ProductGallery.vue'
import type { Product, Session } from '../catalog'
import { money } from '../catalog'
import { readCampaignCode, safeProductReturnPath } from '../socialLinks'

const props = defineProps<{ product: Product; session: Session; language: 'tr' | 'en'; t: (text: string) => string; viewedCampaigns?: Set<string> }>()
const params = new URLSearchParams(window.location.search)
const selectedSize = ref(params.get('variant') ?? '')
const requestedSeller = ref(params.get('seller'))
const campaignCode = readCampaignCode(window.location.hash)
const campaignVariant = params.get('campaignVariant') ?? params.get('variant') ?? ''
const measurementGuideOpen = ref(false)
function syncVariantFromUrl() { const current = new URLSearchParams(window.location.search); selectedSize.value = current.get('variant') ?? ''; requestedSeller.value = current.get('seller') }
onMounted(() => window.addEventListener('popstate', syncVariantFromUrl))
onUnmounted(() => window.removeEventListener('popstate', syncVariantFromUrl))
const sellerId = computed(() => requestedSeller.value ?? [...props.product.variants.flatMap(variant => variant.offers)].sort((a, b) =>
  Number(b.stock > 0) - Number(a.stock > 0) || a.seller.localeCompare(b.seller, props.language) || a.sellerId.localeCompare(b.sellerId))[0]?.sellerId)
const selectedVariant = computed(() => props.product.variants.find(variant => variant.id === selectedSize.value) ??
  props.product.variants.find(variant => variant.offers.some(offer => offer.sellerId === sellerId.value && offer.stock > 0)) ??
  props.product.variants.find(variant => variant.offers.some(offer => offer.sellerId === sellerId.value)) ?? props.product.variants[0])
const offer = computed(() => selectedVariant.value?.offers.find(item => item.sellerId === sellerId.value))
const returnPath = computed(() => selectedVariant.value && sellerId.value ? safeProductReturnPath(
  `/products/${props.product.slug}?variant=${selectedVariant.value.id}&seller=${encodeURIComponent(sellerId.value)}${campaignCode && campaignVariant && campaignVariant !== selectedVariant.value.id ? '&campaignVariant=' + campaignVariant : ''}${campaignCode ? '#campaign=' + campaignCode : ''}`) : safeProductReturnPath(window.location.pathname + window.location.search + window.location.hash))

function recordInteraction(kind: 'size-selection' | 'measurement-guide-open', variantId: string) {
  if (!campaignCode || !campaignVariant) return
  void fetch('/api/v1/share-links/interactions/' + kind, {
    method: 'POST', headers: { 'Content-Type': 'application/json', 'X-Moda-Request': '1' },
    body: JSON.stringify({ code: campaignCode, slug: props.product.slug, linkVariantId: campaignVariant, selectedVariantId: variantId }),
  }).catch(() => {})
}
function selectVariant(id: string) {
  if (id !== selectedVariant.value?.id) recordInteraction('size-selection', id)
  selectedSize.value = id
  measurementGuideOpen.value = false
  const seller = sellerId.value ? '&seller=' + encodeURIComponent(sellerId.value) : ''
  const campaignTarget = campaignCode && campaignVariant && campaignVariant !== id ? '&campaignVariant=' + campaignVariant : ''
  const path = safeProductReturnPath(`/products/${props.product.slug}?variant=${id}${seller}${campaignTarget}${campaignCode ? '#campaign=' + campaignCode : ''}`)
  if (path) window.history.replaceState({}, '', path)
}
function toggleGuide() {
  measurementGuideOpen.value = !measurementGuideOpen.value
  if (measurementGuideOpen.value && selectedVariant.value) recordInteraction('measurement-guide-open', selectedVariant.value.id)
}
let viewed = false
watch(() => props.product, product => {
  const viewKey = `${product.slug}:${campaignCode}`
  if (viewed || props.viewedCampaigns?.has(viewKey) || !campaignCode || !campaignVariant || !product.variants.some(variant => variant.id === campaignVariant)) return
  viewed = true
  props.viewedCampaigns?.add(viewKey)
  void fetch('/api/v1/share-links/views', { method: 'POST', headers: { 'Content-Type': 'application/json', 'X-Moda-Request': '1' },
    body: JSON.stringify({ code: campaignCode, slug: product.slug, variantId: campaignVariant }) }).catch(() => {})
}, { immediate: true })
</script>

<template>
  <article class="product">
    <ProductGallery :images="product.images" :name="product.name" :t="t" />
    <div class="product-details">
      <p class="category">{{ product.category }}</p>
      <slot name="favorite" :product="product" />
      <section v-if="product.color || product.material || product.description || product.measurementMethod" class="product-specifications" :aria-label="t('Product details')">
        <h3>{{ t('Product details') }}</h3><dl class="product-specifications-list">
          <div v-if="product.color"><dt>{{ t('Color') }}</dt><dd>{{ product.color }}</dd></div>
          <div v-if="product.material"><dt>{{ t('Material') }}</dt><dd>{{ product.material }}</dd></div>
        </dl><p v-if="product.description" class="product-description">{{ product.description }}</p>
        <p v-if="product.measurementMethod" class="measurement-method"><strong>{{ t('How to measure') }}:</strong> {{ product.measurementMethod }}</p>
      </section>
      <fieldset class="product-size-selector"><legend>{{ t('Size') }}</legend><div class="product-size-options">
        <label v-for="variant in product.variants" :key="variant.id" class="product-size-option"><input type="radio" :name="'product-size-' + product.id" :value="variant.id" :checked="selectedVariant?.id === variant.id" @change="selectVariant(variant.id)"><span>{{ variant.label }}</span></label>
      </div></fieldset>
      <h2 class="product-offers-title">{{ t('Selling boutique') }}</h2>
      <section v-if="selectedVariant" :aria-label="selectedVariant.label"><h3>{{ selectedVariant.label }}</h3>
        <section v-if="selectedVariant.measurements?.length" class="variant-measurement-guide">
          <button type="button" :aria-expanded="measurementGuideOpen" :aria-controls="'size-guide-' + product.id" @click="toggleGuide">{{ t(measurementGuideOpen ? 'Hide size guide' : 'Show size guide') }}</button>
          <div :id="'size-guide-' + product.id" class="variant-measurements-display" :aria-label="t('Size measurements')" :hidden="!measurementGuideOpen"><h4>{{ t('Size measurements') }}</h4><dl><div v-for="measurement in selectedVariant.measurements" :key="measurement.key"><dt>{{ language === 'tr' ? measurement.labelTr : measurement.labelEn }}</dt><dd>{{ new Intl.NumberFormat(language === 'tr' ? 'tr-TR' : 'en-US', { maximumFractionDigits: 2 }).format(measurement.value) }} {{ measurement.unit }}</dd></div></dl></div>
        </section>
        <template v-if="!offer"><p v-if="sellerId">{{ product.variants.flatMap(item => item.offers).find(item => item.sellerId === sellerId)?.seller }}</p><p role="status">{{ t('Not available for purchase') }}</p></template>
        <div v-else class="product-purchase"><div class="product-offer"><h4 class="product-offer-seller">{{ offer.seller }}</h4>
          <p v-if="offer.stock === 0" class="product-sold-out" role="status">{{ t('Out of stock') }}</p><dl class="product-offer-details"><div><dt>{{ t('Price') }}</dt><dd><strong>{{ money.format(offer.priceMinor / 100) }}</strong></dd></div><div><dt>{{ t('Stock') }}</dt><dd><span :class="offer.stock > 0 ? 'offer-stock' : 'offer-stock offer-stock--empty'">{{ offer.stock ? offer.stock + ' ' + t('available') : t('Out of stock') }}</span></dd></div></dl>
          <slot v-if="session.role === 'Customer'" name="cart" :offer="offer" :campaign-code="campaignCode" />
          <div v-if="!session.id" class="offer-cart-action"><a class="button-link" :href="'/sign-in#returnTo=' + encodeURIComponent(returnPath ?? '')">{{ t('Sign in as a customer') }}</a><a class="offer-register-link" :href="'/register#returnTo=' + encodeURIComponent(returnPath ?? '')">{{ t('Create a customer account') }}</a></div>
        </div></div>
      </section>
    </div>
  </article>
</template>
