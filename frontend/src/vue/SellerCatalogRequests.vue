<script setup lang="ts">
import { computed, onMounted, ref } from 'vue'
import { ApiError, request, type Product, type ProductMeasurement } from '../catalog'
import '../catalog-requests.css'
type MeasurementDraft = { key: string; labelTr: string; labelEn: string; value: string; unit: 'cm' }
type VariantDraft = { label: string; measurements: MeasurementDraft[] }
type ImageDraft = { url: string; altText: string; rightsBasis: 'seller-owned' | 'licensed' | 'brand-provided'; rightsConfirmed: boolean }
type RequestForm = { brand: string; model: string; color: string; category: string; suggestedName: string; suggestedDescription: string; measurementMethod: string; variants: VariantDraft[]; images: ImageDraft[] }
type CatalogRequest = { id: string; status: 'pending' | 'changes_required' | 'matched' | 'draft_created'; brand: string; model: string; color: string; category: string; suggestedName: string; suggestedDescription: string; measurementMethod: string; variants: Array<{ label: string; measurements: ProductMeasurement[] }>; images: ImageDraft[]; decisionReason: string | null; productId: string | null }
const blankVariant = (): VariantDraft => ({ label: '', measurements: [] })
const blankImage = (): ImageDraft => ({ url: '', altText: '', rightsBasis: 'licensed', rightsConfirmed: false })
const blankForm = (): RequestForm => ({ brand: '', model: '', color: '', category: '', suggestedName: '', suggestedDescription: '', measurementMethod: '', variants: [blankVariant()], images: [blankImage()] })
const copy = {
  tr: {
    title: 'Ürün kataloğu isteği', lead: 'Instagram veya TikTok butiğinizdeki ürünü arayın. Ortak katalogda yoksa ürün sayfası için istek gönderin.',
    search: 'Ürün adı, kategori veya renk', searchButton: 'Katalogda ara', searching: 'Katalog aranıyor…',
    noSearch: 'Aramak için en az 2 karakter yazın.', noMatches: 'Bu aramada katalog ürünü bulunamadı.', noExact: 'Tam eşleşme bulamadınız mı?', similar: 'Benzer ürünler katalogda var. Model ve rengi kontrol edin; farklı bir ürünse isteği yine gönderebilirsiniz.',
    candidate: 'Katalogdaki olası eşleşmeler', request: 'Yeni ürün isteği oluştur', brand: 'Marka', model: 'Model / ürün kodu', color: 'Renk', category: 'Kategori',
    suggestedName: 'Önerilen ürün adı', description: 'Önerilen açıklama', measurementMethod: 'Ölçüm açıklaması', sizes: 'Beden ve ölçüler', addSize: 'Beden ekle',
    size: 'Beden', addMeasurement: 'Ölçü ekle', measurementsOptional: 'Her ürün için güvenilir ölçü yoksa ölçüleri boş bırakabilirsiniz; nedeni ölçüm açıklamasında belirtin.', measureKey: 'Ölçü adı (örn. chest)', labelTr: 'Türkçe adı', labelEn: 'İngilizce adı', valueCm: 'cm değeri',
    photos: 'Kullanım hakkı doğrulanmış ürün görselleri', addPhoto: 'Görsel bağlantısı ekle', imageUrl: 'HTTPS görsel bağlantısı', alt: 'Görsel açıklaması',
    rights: 'Görsel kullanım hakkı', owned: 'Butiğe ait', licensed: 'Lisanslı', brandRight: 'Marka tarafından sağlandı',
    rightsConfirm: 'Bu görseli ürün kataloğunda kullanma hakkım var.', submit: 'İsteği gönder', submitting: 'Gönderiliyor…',
    requests: 'İsteklerim', empty: 'Henüz ürün isteğiniz yok.', pending: 'İncelemede', changes_required: 'Düzeltme istendi', matched: 'Mevcut ürüne bağlandı', draft_created: 'Admin taslağı oluşturdu',
    reason: 'Admin notu', product: 'Bağlanan ürün', revise: 'İstenen düzeltmeleri yap', saveRevision: 'Düzeltmeyi gönder', cancel: 'Kapat',
    sent: 'Ürün isteğiniz kataloğa iletildi.', revised: 'Düzeltmeniz incelemeye gönderildi.', failed: 'İşlem tamamlanamadı. Bilgileri kontrol edip tekrar deneyin.',
    unavailable: 'Katalog araması şu anda kullanılamıyor.', loadError: 'İstekler yüklenemedi.', remove: 'Kaldır', required: 'Bu alan zorunludur.',
    noImages: 'En az bir görsel bağlantısı ve kullanım hakkı onayı gerekir.',
  },
  en: {
    title: 'Product catalog request', lead: 'Search for the item from your Instagram or TikTok boutique. If it is missing from the shared catalog, request a product page.',
    search: 'Product name, category, or color', searchButton: 'Search catalog', searching: 'Searching catalog…',
    noSearch: 'Enter at least 2 characters to search.', noMatches: 'No catalog products matched this search.', noExact: 'Didn’t find an exact match?', similar: 'Similar products exist. Check the model and color; you can still request a distinct item.',
    candidate: 'Possible catalog matches', request: 'Create a product request', brand: 'Brand', model: 'Model / product code', color: 'Color', category: 'Category',
    suggestedName: 'Suggested product name', description: 'Suggested description', measurementMethod: 'Measurement notes', sizes: 'Sizes and measurements', addSize: 'Add size',
    size: 'Size', addMeasurement: 'Add measurement', measurementsOptional: 'Leave measurements empty if the product has no reliable size measurements; explain why in the measurement notes.', measureKey: 'Measurement key (e.g. chest)', labelTr: 'Turkish label', labelEn: 'English label', valueCm: 'Value in cm',
    photos: 'Product images with verified usage rights', addPhoto: 'Add image link', imageUrl: 'HTTPS image URL', alt: 'Image description',
    rights: 'Image usage rights', owned: 'Owned by boutique', licensed: 'Licensed', brandRight: 'Provided by brand',
    rightsConfirm: 'I have permission to use this image in the product catalog.', submit: 'Send request', submitting: 'Sending…',
    requests: 'My requests', empty: 'You have no product requests yet.', pending: 'Under review', changes_required: 'Changes requested', matched: 'Linked to existing product', draft_created: 'Admin draft created',
    reason: 'Admin note', product: 'Linked product', revise: 'Make requested changes', saveRevision: 'Send revision', cancel: 'Close',
    sent: 'Your product request was sent to the catalog team.', revised: 'Your revision was sent for review.', failed: 'Could not complete the action. Check the details and try again.',
    unavailable: 'Catalog search is currently unavailable.', loadError: 'Requests could not be loaded.', remove: 'Remove', required: 'This field is required.',
    noImages: 'At least one image link and rights confirmation are required.',
  },
} as const
const props = withDefaults(defineProps<{ language?: 'tr' | 'en' }>(), { language: 'tr' })
const text = computed(() => copy[props.language])
const query = ref('')
const matches = ref<Product[]>([])
const searchState = ref<'idle' | 'loading' | 'ready' | 'error'>('idle')
const form = ref<RequestForm>(blankForm())
const showForm = ref(false)
const editing = ref<CatalogRequest | null>(null)
const requests = ref<CatalogRequest[]>([])
const busy = ref(false)
const message = ref('')
const error = ref('')
let submissionKey: string | null = null
let revisionKey: string | null = null
function newIdempotencyKey() {
  if (typeof crypto !== 'undefined' && typeof crypto.randomUUID === 'function') return crypto.randomUUID()
  const bytes = new Uint8Array(16)
  if (typeof crypto !== 'undefined' && typeof crypto.getRandomValues === 'function') crypto.getRandomValues(bytes)
  else bytes.forEach((_, index) => { bytes[index] = Math.floor(Math.random() * 256) })
  bytes[6] = (bytes[6] & 15) | 64; bytes[8] = (bytes[8] & 63) | 128
  const hex = Array.from(bytes, value => value.toString(16).padStart(2, '0')).join('')
  return `${hex.slice(0, 8)}-${hex.slice(8, 12)}-${hex.slice(12, 16)}-${hex.slice(16, 20)}-${hex.slice(20)}`
}
async function loadRequests() {
  try { requests.value = (await (await request('seller/catalog-requests', 'GET')).json()).items }
  catch { error.value = text.value.loadError }
}
onMounted(loadRequests)
async function searchCatalog() {
  if (query.value.trim().length < 2) { searchState.value = 'idle'; return }
  searchState.value = 'loading'; error.value = ''
  try {
    const response = await fetch('/api/v1/products?q=' + encodeURIComponent(query.value.trim()) + '&lang=' + props.language)
    if (!response.ok) throw new Error()
    matches.value = (await response.json()).items; searchState.value = 'ready'
  } catch { searchState.value = 'error' }
}
function startRequest() { editing.value = null; showForm.value = true; form.value = blankForm(); message.value = ''; error.value = '' }
function revise(item: CatalogRequest) {
  editing.value = item; showForm.value = true
  form.value = { brand: item.brand, model: item.model, color: item.color, category: item.category, suggestedName: item.suggestedName, suggestedDescription: item.suggestedDescription, measurementMethod: item.measurementMethod, variants: item.variants.map(variant => ({ label: variant.label, measurements: variant.measurements.map(measurement => ({ ...measurement, value: String(measurement.value), unit: 'cm' })) })), images: item.images.map(image => ({ ...image })) }
  message.value = ''; error.value = ''
}
function closeForm() { editing.value = null; showForm.value = false; form.value = blankForm(); submissionKey = null; revisionKey = null }
async function submit() {
  busy.value = true; error.value = ''; message.value = ''
  try {
    const current = editing.value
    const key = current ? (revisionKey ??= newIdempotencyKey()) : (submissionKey ??= newIdempotencyKey())
    const body = { ...form.value, variants: form.value.variants.map(variant => ({ label: variant.label.trim(), measurements: variant.measurements.map(item => ({ ...item, value: Number(item.value), unit: 'cm' })) })), images: form.value.images.map(image => ({ ...image, url: image.url.trim(), altText: image.altText.trim() })) }
    const response = await request(current ? `seller/catalog-requests/${current.id}` : 'seller/catalog-requests', current ? 'PUT' : 'POST', body, { headers: { 'Idempotency-Key': key } })
    const saved: CatalogRequest | undefined = response.status === 204 ? undefined : await response.json()
    await loadRequests(); message.value = current ? text.value.revised : text.value.sent; closeForm()
    if (saved) requests.value = [saved, ...requests.value.filter(item => item.id !== saved.id)]
  } catch (value) { error.value = value instanceof ApiError ? value.message : text.value.failed }
  finally { busy.value = false }
}
</script>
<template>
  <section class="catalog-request-workspace" aria-labelledby="seller-catalog-request-title">
    <div class="catalog-request-heading"><div><span class="catalog-request-eyebrow">MODA · CATALOG</span><h2 id="seller-catalog-request-title">{{ text.title }}</h2><p>{{ text.lead }}</p></div></div>
    <form class="catalog-request-search" role="search" @submit.prevent="searchCatalog"><label class="catalog-request-search-label"><span class="visually-hidden">{{ text.search }}</span><input v-model="query" type="search" :placeholder="text.search" :aria-label="text.search"></label><button type="submit" :disabled="searchState === 'loading' || query.trim().length < 2">{{ searchState === 'loading' ? text.searching : text.searchButton }}</button></form>
    <p v-if="searchState === 'idle' && query.length > 0 && query.trim().length < 2" class="catalog-request-hint">{{ text.noSearch }}</p>
    <p v-if="searchState === 'error'" class="catalog-request-error" role="alert">{{ text.unavailable }}</p>
    <div v-if="searchState === 'ready'" class="catalog-request-results"><template v-if="matches.length"><h3>{{ text.candidate }}</h3><p class="catalog-request-hint">{{ text.similar }}</p><ul class="catalog-request-match-list"><li v-for="product in matches.slice(0, 8)" :key="product.id"><img v-if="product.images[0]" :src="product.images[0].url" :alt="product.images[0].altText || product.name" loading="lazy"><span v-else class="catalog-request-image-empty" /><div><strong>{{ product.name }}</strong><span>{{ product.category }} · {{ product.color || '—' }}</span><small>{{ product.variants.map(variant => variant.label).join(' / ') }}</small></div></li></ul></template><div class="catalog-request-cta"><div><h3>{{ text.noExact }}</h3><p>{{ matches.length ? text.similar : text.noMatches }}</p></div><button type="button" @click="startRequest">{{ text.request }}</button></div></div>
    <p v-if="error" class="catalog-request-error" role="alert">{{ error }}</p><p v-if="message" class="catalog-request-success" role="status">{{ message }}</p>
    <form v-if="showForm" class="catalog-request-form" @submit.prevent="submit"><div class="catalog-request-form-heading"><div><span class="catalog-request-eyebrow">{{ editing ? 'REVISION' : 'NEW SHARED PRODUCT' }}</span><h3>{{ text.request }}</h3></div><button v-if="editing" type="button" class="catalog-request-quiet" @click="closeForm">{{ text.cancel }}</button></div>
      <div class="catalog-request-field-grid">
        <label>{{ text.brand }}<input v-model="form.brand" required maxlength="200"></label><label>{{ text.model }}<input v-model="form.model" required maxlength="240"></label><label>{{ text.color }}<input v-model="form.color" required maxlength="120"></label><label>{{ text.category }}<input v-model="form.category" required maxlength="120"></label><label class="catalog-request-wide">{{ text.suggestedName }}<input v-model="form.suggestedName" required maxlength="240"></label><label class="catalog-request-wide">{{ text.description }}<textarea v-model="form.suggestedDescription" required maxlength="5000" rows="4" /></label><label class="catalog-request-wide">{{ text.measurementMethod }}<textarea v-model="form.measurementMethod" required maxlength="1500" rows="2" /></label>
      </div>
      <fieldset class="catalog-request-section"><legend>{{ text.sizes }}</legend><p class="catalog-request-hint">{{ text.measurementsOptional }}</p>
        <div v-for="(variant, index) in form.variants" :key="index" class="catalog-request-variant"><div class="catalog-request-row-heading"><label>{{ text.size }}<input v-model="variant.label" required maxlength="80"></label><button type="button" class="catalog-request-quiet" :disabled="form.variants.length === 1" @click="form.variants.splice(index, 1)">{{ text.remove }}</button></div>
          <div v-for="(measurement, measurementIndex) in variant.measurements" :key="measurementIndex" class="catalog-request-measurement"><label>{{ text.measureKey }}<input v-model="measurement.key" required maxlength="40" @input="measurement.key = measurement.key.toLowerCase().replace(/\s+/g, '-')"></label><label>{{ text.labelTr }}<input v-model="measurement.labelTr" required maxlength="80"></label><label>{{ text.labelEn }}<input v-model="measurement.labelEn" required maxlength="80"></label><label>{{ text.valueCm }}<input v-model="measurement.value" required type="number" min="0.01" max="1000" step="0.01"></label><button type="button" class="catalog-request-quiet" @click="variant.measurements.splice(measurementIndex, 1)">{{ text.remove }}</button></div>
          <button type="button" class="catalog-request-quiet" @click="variant.measurements.push({ key: '', labelTr: '', labelEn: '', value: '', unit: 'cm' })">{{ text.addMeasurement }}</button></div><button type="button" class="catalog-request-secondary" @click="form.variants.push(blankVariant())">{{ text.addSize }}</button>
      </fieldset>
      <fieldset class="catalog-request-section"><legend>{{ text.photos }}</legend><div v-for="(image, index) in form.images" :key="index" class="catalog-request-image-row"><label>{{ text.imageUrl }}<input v-model="image.url" required type="url" pattern="https://.*" maxlength="2048" placeholder="https://…"></label><label>{{ text.alt }}<input v-model="image.altText" required maxlength="300"></label><label>{{ text.rights }}<select v-model="image.rightsBasis"><option value="seller-owned">{{ text.owned }}</option><option value="licensed">{{ text.licensed }}</option><option value="brand-provided">{{ text.brandRight }}</option></select></label><label class="catalog-request-consent"><input v-model="image.rightsConfirmed" type="checkbox" required>{{ text.rightsConfirm }}</label><button type="button" class="catalog-request-quiet" :disabled="form.images.length === 1" @click="form.images.splice(index, 1)">{{ text.remove }}</button></div><button type="button" class="catalog-request-secondary" @click="form.images.push(blankImage())">{{ text.addPhoto }}</button></fieldset>
      <div class="catalog-request-actions"><button type="submit" :disabled="busy">{{ busy ? text.submitting : editing ? text.saveRevision : text.submit }}</button></div>
    </form>
    <div class="catalog-request-history"><div class="catalog-request-history-heading"><div><span class="catalog-request-eyebrow">WORKFLOW</span><h3>{{ text.requests }}</h3></div></div><p v-if="!requests.length" class="catalog-request-hint">{{ text.empty }}</p><div v-else class="catalog-request-list"><article v-for="item in requests" :key="item.id" class="catalog-request-card"><div class="catalog-request-card-title"><div><h4>{{ item.suggestedName }}</h4><p>{{ item.brand }} · {{ item.model }} · {{ item.color }}</p></div><span :class="'catalog-request-status status-' + item.status">{{ text[item.status] }}</span></div><p v-if="item.decisionReason" class="catalog-request-reason"><strong>{{ text.reason }}:</strong> {{ item.decisionReason }}</p><p v-if="item.productId" class="catalog-request-hint"><strong>{{ text.product }}:</strong> <code>{{ item.productId }}</code></p><button v-if="item.status === 'changes_required'" type="button" @click="revise(item)">{{ text.revise }}</button></article></div></div>
  </section>
</template>
