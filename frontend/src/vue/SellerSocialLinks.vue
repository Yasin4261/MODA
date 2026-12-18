<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { money, request, type Product } from '../catalog'
type ShareLink = {
  id: string
  offerId: string
  variantId: string
  productSlug: string
  channel: 'instagram' | 'tiktok'
  code: string | null
  shareUrl: string | null
  productPageLoads: number
  categoryId: string | null
  categoryName: string | null
  successfulCartAdds: number
  quotesCreated: number
  paymentAttemptsStarted: number
  paymentAttemptsFailed: number
  paymentAttemptsCaptured: number
  confirmedOrders: number
  purchasedBoutiques: { sellerId: string; sellerName: string; confirmedOrders: number }[]
  purchasedBoutiquesHasMore: boolean
  purchasedBoutiquesOmitted: number
  fitVariants: { variantId: string; variantLabel: string; sizeSelections: number; measurementGuideOpens: number }[]
  fitVariantsHasMore: boolean
  fitVariantsOmitted: number
  createdAt: string
  revokedAt: string | null
}

type EligibleOffer = { id: string; slug: string; productName: string; variant: string; priceMinor: number; stock: number }

const props = defineProps<{ language: 'tr' | 'en'; t: (text: string) => string }>()
const shareUrl = computed(() => created.value?.shareUrl ? new URL(created.value.shareUrl, window.location.origin).href : '')
const offers = ref<EligibleOffer[]>([])
const links = ref<ShareLink[]>([])
const cursors = ref<(string | null)[]>([null])
const nextCursor = ref<string | null>(null)
const created = ref<ShareLink | null>(null)
const offerId = ref('')
const channel = ref<'instagram' | 'tiktok'>('instagram')
const loading = ref(true)
const busy = ref(false)
const message = ref('')
const revision = ref(0)
const offeredById = computed(() => new Map(offers.value.map(offer => [offer.id, offer])))
watch(() => [props.language, revision.value, cursors.value[cursors.value.length - 1]] as const, ([language, , cursor], _, onCleanup) => {
  let current = true
  onCleanup(() => { current = false })
  loading.value = true; message.value = ''
  Promise.all([request('seller/products?lang=' + language, 'GET').then(response => response.json()), request('seller/share-links' + (cursor ? '?cursor=' + encodeURIComponent(cursor) : ''), 'GET').then(response => response.json())]).then(([products, result]: [{ items: Product[] }, { items: ShareLink[]; nextCursor?: string | null }]) => {
    if (!current) return
    offers.value = products.items.flatMap(product => product.variants.flatMap(variant => variant.offers.map(offer => ({ id: offer.id, slug: product.slug, productName: product.name, variant: variant.label, priceMinor: offer.priceMinor, stock: offer.stock }))))
    links.value = result.items; nextCursor.value = result.nextCursor ?? null
    if (!offers.value.some(offer => offer.id === offerId.value)) offerId.value = offers.value[0]?.id ?? ''
  }).catch(() => { if (current) message.value = 'Could not load social links.' }).finally(() => { if (current) loading.value = false })
}, { immediate: true })
async function create() {
  if (!offerId.value) return
  busy.value = true; message.value = ''
  try { created.value = await (await request('seller/share-links', 'POST', { offerId: offerId.value, channel: channel.value })).json(); message.value = 'Share link created. Copy it now; the code is shown only once.'; cursors.value = [null]; revision.value++ }
  catch { message.value = 'Could not create a link for this offer. Refresh your offers and try again.' }
  finally { busy.value = false }
}
async function revoke(link: ShareLink) {
  busy.value = true; message.value = ''
  try { await request('seller/share-links/' + link.id + '/revoke', 'POST', {}); if (created.value?.id === link.id) created.value = null; message.value = 'Share link revoked.'; revision.value++ }
  catch { message.value = 'Could not revoke this link. Refresh the report and try again.' }
  finally { busy.value = false }
}
async function copyCreatedLink() {
  if (!created.value?.shareUrl) return
  try { await navigator.clipboard.writeText(new URL(created.value.shareUrl, window.location.origin).href); message.value = 'Share link copied.' }
  catch { message.value = 'Copy is unavailable here. Select and copy the visible link.' }
}
</script>
<template>
<section class="social-links workspace" aria-labelledby="social-links-title">
  <header class="social-links-heading"><div><p class="social-links-eyebrow">MODA · {{ t('Seller tools') }}</p><h2 id="social-links-title">{{ t('Social links') }}</h2><p>{{ t('Create a reusable product link for Instagram or TikTok.') }}</p></div><div class="social-links-mark" aria-hidden="true"><span>↗</span><small>INSTAGRAM<br>TIKTOK</small></div></header>
  <form class="social-link-create" @submit.prevent="create"><label>{{ t('Active offer') }}<select v-model="offerId" required :disabled="loading || busy || !offers.length"><option v-if="!offers.length" value="">{{ t('No active offers available.') }}</option><option v-for="offer in offers" :key="offer.id" :value="offer.id">{{ offer.productName }} · {{ offer.variant }} · {{ money.format(offer.priceMinor / 100) }} · {{ offer.stock }} {{ t('available') }}</option></select></label><label>{{ t('Channel') }}<select v-model="channel" :disabled="busy"><option value="instagram">Instagram</option><option value="tiktok">TikTok</option></select></label><button type="submit" :disabled="busy || loading || !offerId">{{ t('Create share link') }}</button></form>
  <p class="social-links-message" role="status">{{ t(loading ? 'Loading social links…' : message) }}</p>
  <section v-if="created?.shareUrl" class="social-link-created" aria-labelledby="created-link-title"><div><span class="social-links-eyebrow">{{ t('READY TO SHARE') }}</span><h3 id="created-link-title">{{ t('Your new share link') }}</h3></div><label class="visually-hidden" for="created-share-url">{{ t('Copyable share URL') }}</label><input id="created-share-url" class="share-url" :value="shareUrl" readonly @focus="($event.target as HTMLInputElement).select()"><button type="button" @click="copyCreatedLink">{{ t('Copy link') }}</button></section>
  <section class="social-link-report" aria-labelledby="social-links-report-title"><div class="social-link-report-heading"><div><span class="social-links-eyebrow">{{ t('PERFORMANCE') }}</span><h3 id="social-links-report-title">{{ t('Link performance') }}</h3></div><button type="button" class="social-refresh" :disabled="busy || loading" @click="revision++">{{ t('Refresh') }}</button></div>
    <p class="social-links-note">{{ t('Page loads and fit interactions are raw, replayable requests, not unique people or available-stock visits. No conversion rate uses page loads as a denominator. Cart, quote, and payment counts are successful Checkout transitions. Confirmed orders require captured payment and order confirmation. A purchase may come from any boutique; the source boutique owns this report. Purchased-boutique counts are Checkout seller-order aggregates, not shipping status. No buyer or order details are shown.') }}</p>
    <p v-if="loading">{{ t('Loading social links…') }}</p><p v-else-if="!links.length" class="social-links-empty">{{ t('No share links yet.') }}</p>
    <ul v-else class="social-link-list"><li v-for="link in links" :key="link.id" class="social-link-card"><div class="social-link-card-top"><span :class="'channel-pill channel-pill--' + link.channel">{{ link.channel === 'instagram' ? 'Instagram' : 'TikTok' }}</span><span :class="link.revokedAt ? 'link-state link-state--revoked' : 'link-state'">{{ t(link.revokedAt ? 'Revoked' : 'Active') }}</span></div>
      <h4>{{ offeredById.has(link.offerId) ? offeredById.get(link.offerId)!.productName + ' · ' + offeredById.get(link.offerId)!.variant : link.productSlug }}</h4><p class="social-link-slug">/products/{{ link.productSlug }} · {{ t('Source boutique') }}: {{ t('Your boutique') }}</p><p v-if="link.categoryName" class="social-link-category" :data-category-id="link.categoryId ?? ''">{{ t('Catalog category') }}: {{ link.categoryName }}</p>
      <div class="social-link-metrics"><div v-for="metric in [[t('Raw page loads'),link.productPageLoads,t('Replayable; not unique or in-stock visits')],[t('Attributed cart additions'),link.successfulCartAdds,t('Successful first-touch capture')],[t('Quotes created'),link.quotesCreated,t('Checkout transitions; retries counted once')],[t('Payment attempts started'),link.paymentAttemptsStarted,t('Checkout transitions; retries counted once')],[t('Failed payment attempts'),link.paymentAttemptsFailed,t('Synthetic payment outcomes')],[t('Captured payment attempts'),link.paymentAttemptsCaptured,t('Order confirmation required separately')],[t('Confirmed paid orders'),link.confirmedOrders,t('Captured and confirmed')]]" :key="metric[0]"><span>{{ metric[0] }}</span><strong>{{ metric[1] }}</strong><small>{{ metric[2] }}</small></div></div>
      <section v-if="link.fitVariants.length || link.fitVariantsHasMore" class="social-fit-report" :aria-label="t('Fit interactions by size')"><h5>{{ t('Fit interactions by size') }}</h5><ul><li v-for="fit in link.fitVariants" :key="fit.variantId"><strong>{{ fit.variantLabel }}</strong><span>{{ t('Size selections') }}: {{ fit.sizeSelections }}</span><span>{{ t('Measurement guide opens') }}: {{ fit.measurementGuideOpens }}</span></li></ul><small>{{ t('Fit counts are raw, replayable requests; they are not unique shoppers.') }}</small><small v-if="link.fitVariantsHasMore">{{ t('Showing up to 50 fit rows; omitted variant rows') }}: {{ link.fitVariantsOmitted }}</small></section>
      <p class="social-link-purchases"><strong>{{ t('Purchased boutiques') }}</strong> {{ !link.purchasedBoutiques.length ? t('No confirmed orders yet.') : link.purchasedBoutiques.map(boutique => `${boutique.sellerName} · ${boutique.confirmedOrders}`).join(' · ') }}<small>{{ t('Counts are Checkout seller-order aggregates, not shipment or delivery status.') }}</small><small v-if="link.purchasedBoutiquesHasMore">{{ t('Showing up to 100 purchased boutiques; omitted rows') }}: {{ link.purchasedBoutiquesOmitted }}</small></p><button v-if="!link.revokedAt" type="button" class="revoke-link" :disabled="busy" @click="revoke(link)">{{ t('Revoke link') }}</button>
    </li></ul>
    <nav v-if="!loading && (cursors.length > 1 || nextCursor)" class="social-link-report-heading social-link-report-pagination" :aria-label="t('Share link report pages')"><button type="button" class="social-refresh" :disabled="busy || cursors.length <= 1" @click="cursors = cursors.slice(0, -1)">{{ t('Newer links') }}</button><span>{{ t('Link page') }} {{ cursors.length }}</span><button type="button" class="social-refresh" :disabled="busy || !nextCursor" @click="nextCursor && cursors.push(nextCursor)">{{ t('Older links') }}</button></nav>
  </section>
</section>
</template>
