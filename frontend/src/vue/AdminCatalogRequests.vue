<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { ApiError, hasAdminCapability, hasAdminGrant, hasGlobalAdminGrant, request, type Product, type ProductMeasurement, type Session } from '../catalog'
import '../catalog-requests.css'
type Language = 'tr' | 'en'
type RequestItem = {
  id: string; sellerId: string; status: 'pending' | 'changes_required' | 'matched' | 'draft_created'
  brand: string; model: string; color: string; category: string; suggestedName: string
  suggestedDescription: string; measurementMethod: string
  variants: Array<{ label: string; measurements: ProductMeasurement[] }>
  images: Array<{ url: string; altText: string; rightsBasis: string; rightsConfirmed: boolean }>
  revision: number; decisionReason: string | null; productId: string | null; createdAt: string
}
type TranslationInput = { name: string; category: string; color: string; description: string; measurementMethod: string }
type DraftInput = {
  slug: string; translations: { tr: TranslationInput; en: TranslationInput }
  variants: Array<{ label: string; active: boolean; measurements: ProductMeasurement[] }>
  images: Array<{ url: string; altText: string; sortOrder: number }>; reason: string
}
const labels = {
  tr: {
    title: 'Ürün istekleri', lead: 'Butiklerden gelen ürünleri kontrol edin. Eşleştirme veya taslak kararı Admin denetiminde kalır.',
    loading: 'İstekler yükleniyor…', empty: 'Bekleyen ürün isteği yok.', failed: 'İstek kuyruğu yüklenemedi.', refresh: 'Yenile',
    statusFilter: 'Durum filtresi', allStatuses: 'Tüm durumlar', nextPage: 'Sonraki sayfa', previousPage: 'Önceki sayfa',
    pending: 'İncelemede', changes_required: 'Düzeltme bekleniyor', matched: 'Eşleştirildi', draft_created: 'Taslak açıldı',
    identity: 'Butik kimliği', rights: 'Görsel hak beyanı', sizes: 'Bedenler', reason: 'Karar gerekçesi',
    match: 'Mevcut ürüne bağla', create: 'Admin taslağı oluştur', ask: 'Düzeltme iste', search: 'Katalog ürünü ara',
    searchButton: 'Ara', searchHint: 'Benzer ürünleri kontrol edin. Yalnızca gerçekten aynı ürünü eşleştirin.',
    reasonLabel: 'Karar gerekçesi', productLabel: 'Eşleştirilecek ürün', submitMatch: 'Ürüne bağla', submitAsk: 'Düzeltme iste',
    slug: 'URL adı', nameTr: 'Türkçe ad', nameEn: 'İngilizce ad', categoryTr: 'Türkçe kategori', categoryEn: 'İngilizce kategori',
    colorTr: 'Türkçe renk', colorEn: 'İngilizce renk', descriptionTr: 'Türkçe açıklama', descriptionEn: 'İngilizce açıklama',
    measureTr: 'Türkçe ölçüm açıklaması', measureEn: 'İngilizce ölçüm açıklaması', draftReason: 'Taslak oluşturma gerekçesi', saveDraft: 'Taslağı oluştur',
    imageRightsReview: 'Taslağa eklenen görseller için kullanım hakkını kontrol edip doğruladım.',
    sellerOwned: 'Butik ürünü', licensed: 'Lisanslı', brandProvided: 'Marka sağladı', noExact: 'Eşleşme bulamadım',
    saved: 'Karar kaydedildi.', stale: 'İstek güncel değil. Kuyruğu yenileyip tekrar kontrol edin.', error: 'İşlem tamamlanamadı.',
    readOnly: 'İstekleri görüntüleyebilirsiniz ancak karar verme yetkiniz yok.', noEditableMatches: 'Arama sonucunda düzenleme yetkiniz olan ürün yok.',
    product: 'Ürün', request: 'İstek', cancel: 'Kapat', proof: 'Beyan edildi',
  },
  en: {
    title: 'Product requests', lead: 'Review products submitted by boutiques. Matching and draft decisions remain under Admin control.',
    loading: 'Loading requests…', empty: 'There are no product requests in the queue.', failed: 'The request queue could not be loaded.', refresh: 'Refresh',
    statusFilter: 'Status filter', allStatuses: 'All statuses', nextPage: 'Next page', previousPage: 'Previous page',
    pending: 'Under review', changes_required: 'Changes requested', matched: 'Matched', draft_created: 'Draft created',
    identity: 'Boutique ID', rights: 'Image rights declaration', sizes: 'Sizes', reason: 'Decision reason',
    match: 'Link existing product', create: 'Create Admin draft', ask: 'Request corrections', search: 'Search catalog products',
    searchButton: 'Search', searchHint: 'Check similar products carefully. Link only the exact same product.',
    reasonLabel: 'Decision reason', productLabel: 'Product to link', submitMatch: 'Link product', submitAsk: 'Request corrections',
    slug: 'URL slug', nameTr: 'Turkish name', nameEn: 'English name', categoryTr: 'Turkish category', categoryEn: 'English category',
    colorTr: 'Turkish color', colorEn: 'English color', descriptionTr: 'Turkish description', descriptionEn: 'English description',
    measureTr: 'Turkish measurement notes', measureEn: 'English measurement notes', draftReason: 'Reason for draft creation', saveDraft: 'Create draft',
    imageRightsReview: 'I checked and verified usage rights for the images included in this draft.',
    sellerOwned: 'Boutique-owned', licensed: 'Licensed', brandProvided: 'Provided by brand', noExact: 'No exact match found',
    saved: 'Decision saved.', stale: 'This request is out of date. Refresh the queue and review it again.', error: 'The action could not be completed.',
    readOnly: 'You can view requests, but do not have permission to decide them.', noEditableMatches: 'No editable product is available in this search.',
    product: 'Product', request: 'Request', cancel: 'Close', proof: 'Confirmed',
  },
} as const

function slugify(value: string) {
  return value.normalize('NFKD').replace(/[\u0300-\u036f]/g, '').toLowerCase()
    .replace(/ı/g, 'i').replace(/[^a-z0-9]+/g, '-').replace(/^-|-$/g, '').slice(0, 120)
}

function initialDraft(item: RequestItem): DraftInput {
  const title = item.suggestedName
  return {
    slug: slugify([item.brand, item.model, item.color].join(' ')) || 'boutique-product',
    translations: {
      tr: { name: title, category: item.category, color: item.color, description: item.suggestedDescription, measurementMethod: item.measurementMethod },
      en: { name: title, category: item.category, color: item.color, description: item.suggestedDescription, measurementMethod: item.measurementMethod },
    },
    variants: item.variants.map(variant => ({ label: variant.label, active: true, measurements: variant.measurements })),
    images: item.images.map((image, sortOrder) => ({ url: image.url, altText: image.altText, sortOrder })), reason: '',
  }
}

const props = withDefaults(defineProps<{ language?: Language; session: Session }>(), { language: 'tr' })
const t = computed(() => labels[props.language])
const canCreateProducts = computed(() => hasGlobalAdminGrant(props.session, 'catalog.products.create'))
const canEditProducts = computed(() => hasAdminCapability(props.session, 'catalog.products.edit'))
const items = ref<RequestItem[]>([])
const loading = ref(true)
const active = ref<RequestItem | null>(null)
const mode = ref<'match' | 'create-draft' | 'request-changes' | null>(null)
const reason = ref('')
const draft = ref<DraftInput | null>(null)
const query = ref('')
const matches = ref<Product[]>([])
const uneditableMatches = ref(false)
const selectedProductId = ref('')
const imageRightsReviewed = ref(false)
const busy = ref(false)
const message = ref('')
const error = ref('')
const statusFilter = ref('')
const page = ref(0)
const hasMore = ref(false)
async function load(pageNumber = page.value, filter = statusFilter.value, preserveError = false) {
  loading.value = true; if (!preserveError) error.value = ''
  const params = new URLSearchParams({ page: String(pageNumber), limit: '50' })
  if (filter) params.set('status', filter)
  try { const result = await (await request('admin/catalog-requests?' + params.toString(), 'GET')).json(); items.value = result.items; hasMore.value = result.hasMore }
  catch { error.value = t.value.failed }
  finally { loading.value = false }
}
watch([page, statusFilter], () => { void load() }, { immediate: true })
function begin(item: RequestItem, nextMode: NonNullable<typeof mode.value>) {
  active.value = item; mode.value = nextMode; reason.value = ''; draft.value = nextMode === 'create-draft' ? initialDraft(item) : null
  matches.value = []; query.value = ''; selectedProductId.value = ''; imageRightsReviewed.value = false; error.value = ''; message.value = ''
}
async function searchCatalog() {
  if (query.value.trim().length < 2) return
  error.value = ''
  try {
    const response = await fetch('/api/v1/products?q=' + encodeURIComponent(query.value.trim()) + '&lang=' + props.language)
    if (!response.ok) throw new Error()
    const products: Product[] = (await response.json()).items
    matches.value = products.filter(product => hasAdminGrant(props.session, 'catalog.products.edit', 'product', product.id))
    uneditableMatches.value = products.length > 0 && matches.value.length === 0
  } catch { error.value = t.value.failed }
}
async function decide() {
  if (!active.value || !mode.value) return
  busy.value = true; error.value = ''; message.value = ''
  const payload = mode.value === 'request-changes' ? { action: mode.value, expectedRevision: active.value.revision, reason: reason.value } : mode.value === 'match' ? { action: mode.value, expectedRevision: active.value.revision, productId: selectedProductId.value, reason: reason.value } : { action: mode.value, expectedRevision: active.value.revision, reason: draft.value?.reason, imageRightsReviewed: imageRightsReviewed.value, draft: draft.value && { ...draft.value, variants: draft.value.variants.map(variant => ({ ...variant, measurements: variant.measurements.map(measurement => ({ ...measurement, unit: 'cm' })) })) } }
  try { await request(`admin/catalog-requests/${active.value.id}/decisions`, 'POST', payload); message.value = t.value.saved; mode.value = null; active.value = null; await load() }
  catch (value) { error.value = value instanceof ApiError && value.code === 'request_changed' ? t.value.stale : value instanceof ApiError ? value.message : t.value.error; if (value instanceof ApiError) await load(page.value, statusFilter.value, true) }
  finally { busy.value = false }
}
</script>
<template>
<section class="catalog-request-workspace" aria-labelledby="admin-catalog-request-title">
  <div class="catalog-request-heading"><div><span class="catalog-request-eyebrow">MODA · ADMIN REVIEW</span><h2 id="admin-catalog-request-title">{{ t.title }}</h2><p>{{ t.lead }}</p></div><button type="button" class="catalog-request-quiet" @click="load()">{{ t.refresh }}</button></div>
  <div class="catalog-request-toolbar"><label>{{ t.statusFilter }}<select v-model="statusFilter" @change="page = 0"><option value="">{{ t.allStatuses }}</option><option value="pending">{{ t.pending }}</option><option value="changes_required">{{ t.changes_required }}</option><option value="matched">{{ t.matched }}</option><option value="draft_created">{{ t.draft_created }}</option></select></label></div>
  <p v-if="message" class="catalog-request-success" role="status">{{ message }}</p><p v-if="error" class="catalog-request-error" role="alert">{{ error }}</p><p v-if="loading" role="status">{{ t.loading }}</p><p v-else-if="!items.length" class="catalog-request-hint">{{ t.empty }}</p>
  <div v-else class="catalog-request-list"><article v-for="item in items" :key="item.id" class="catalog-request-card"><div class="catalog-request-card-title"><div><h4>{{ item.suggestedName }}</h4><p>{{ item.brand }} · {{ item.model }} · {{ item.color }} · {{ item.category }}</p></div><span :class="'catalog-request-status status-' + item.status">{{ t[item.status] }}</span></div>
    <p class="catalog-request-hint">{{ t.identity }}: <code>{{ item.sellerId }}</code> · v{{ item.revision }} · {{ new Date(item.createdAt).toLocaleDateString(language === 'tr' ? 'tr-TR' : 'en-US') }}</p><p>{{ item.suggestedDescription }}</p><p class="catalog-request-hint"><strong>{{ t.sizes }}:</strong> {{ item.variants.map(variant => `${variant.label}${variant.measurements.length ? ` (${variant.measurements.map(value => `${value.labelTr} ${value.value}${value.unit}`).join(', ')})` : ''}`).join(' · ') }}</p>
    <div class="catalog-request-match-list"><a v-for="image in item.images" :key="image.url" :href="image.url" target="_blank" rel="noreferrer"><img :src="image.url" :alt="image.altText" loading="lazy"><span>{{ image.altText }}</span><small>{{ image.rightsBasis === 'seller-owned' ? t.sellerOwned : image.rightsBasis === 'licensed' ? t.licensed : t.brandProvided }} · {{ t.proof }}</small></a></div>
    <p v-if="item.decisionReason" class="catalog-request-reason"><strong>{{ t.reason }}:</strong> {{ item.decisionReason }}</p><p v-if="item.productId" class="catalog-request-hint">{{ t.product }}: <code>{{ item.productId }}</code></p>
    <p v-if="['pending','changes_required'].includes(item.status) && !canCreateProducts && !canEditProducts" class="catalog-request-hint" role="status">{{ t.readOnly }}</p>
    <div v-if="['pending','changes_required'].includes(item.status) && (canCreateProducts || canEditProducts)" class="catalog-request-actions"><button v-if="canEditProducts" type="button" @click="begin(item, 'match')">{{ t.match }}</button><template v-if="canCreateProducts"><button type="button" class="catalog-request-secondary" @click="begin(item, 'create-draft')">{{ t.create }}</button><button type="button" class="catalog-request-quiet" @click="begin(item, 'request-changes')">{{ t.ask }}</button></template></div>
    <form v-if="active?.id === item.id && mode" class="catalog-request-form" @submit.prevent="decide"><div class="catalog-request-form-heading"><div><span class="catalog-request-eyebrow">{{ t.request }}</span><h3>{{ mode === 'match' ? t.match : mode === 'create-draft' ? t.create : t.ask }}</h3></div><button type="button" class="catalog-request-quiet" @click="mode = null">{{ t.cancel }}</button></div>
      <template v-if="mode === 'match'"><div class="catalog-request-search" role="search"><input v-model="query" :aria-label="t.search" type="search" minlength="2" :placeholder="t.search"><button type="button" @click="searchCatalog">{{ t.searchButton }}</button></div><p class="catalog-request-hint">{{ t.searchHint }}</p><label v-for="product in matches" :key="product.id" class="catalog-request-match-choice"><input v-model="selectedProductId" type="radio" :name="'product-' + item.id" :value="product.id"><span><strong>{{ product.name }}</strong><small>{{ product.category }} · {{ product.color || '—' }} · {{ product.slug }}</small></span></label><p v-if="!matches.length && query.length > 1" class="catalog-request-hint">{{ uneditableMatches ? t.noEditableMatches : t.noExact }}</p></template>
      <template v-if="mode === 'create-draft' && draft"><label>{{ t.slug }}<input v-model="draft.slug" required maxlength="120" pattern="[a-z0-9]+(-[a-z0-9]+)*" @input="draft.slug = slugify(draft.slug)"></label><fieldset v-for="code in (['tr','en'] as const)" :key="code" class="catalog-request-section"><legend>{{ code.toUpperCase() }}</legend><label>{{ code === 'tr' ? t.nameTr : t.nameEn }}<input v-model="draft.translations[code].name" required maxlength="150"></label><label>{{ code === 'tr' ? t.categoryTr : t.categoryEn }}<input v-model="draft.translations[code].category" required maxlength="80"></label><label>{{ code === 'tr' ? t.colorTr : t.colorEn }}<input v-model="draft.translations[code].color" maxlength="80"></label><label>{{ code === 'tr' ? t.descriptionTr : t.descriptionEn }}<textarea v-model="draft.translations[code].description" required maxlength="3000" rows="3" /></label><label>{{ code === 'tr' ? t.measureTr : t.measureEn }}<textarea v-model="draft.translations[code].measurementMethod" maxlength="1500" rows="2" /></label></fieldset><label v-if="draft.images.length" class="catalog-request-consent catalog-request-admin-consent"><input v-model="imageRightsReviewed" type="checkbox" required>{{ t.imageRightsReview }}</label><label>{{ t.draftReason }}<textarea v-model="draft.reason" required maxlength="500" /></label></template>
      <label v-if="mode === 'request-changes' || mode === 'match'">{{ t.reasonLabel }}<textarea v-model="reason" required maxlength="500" /></label><div class="catalog-request-actions"><button type="submit" :disabled="busy || (mode === 'match' && !selectedProductId) || (mode === 'create-draft' && (!draft?.reason.trim() || (!!draft?.images.length && !imageRightsReviewed)))">{{ busy ? '…' : mode === 'match' ? t.submitMatch : mode === 'create-draft' ? t.saveDraft : t.submitAsk }}</button></div>
    </form>
  </article></div>
  <nav class="catalog-request-pagination" :aria-label="language === 'tr' ? 'İstek sayfaları' : 'Request pages'"><button type="button" class="catalog-request-quiet" :disabled="page === 0 || loading" @click="page = Math.max(0, page - 1)">{{ t.previousPage }}</button><span>{{ page + 1 }}</span><button type="button" class="catalog-request-quiet" :disabled="!hasMore || loading" @click="page++">{{ t.nextPage }}</button></nav>
</section>
</template>
