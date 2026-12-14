import { useEffect, useState, type FormEvent } from 'react'
import { ApiError, hasAdminCapability, hasAdminGrant, hasGlobalAdminGrant, request, type Product, type ProductMeasurement, type Session } from './catalog'
import './catalog-requests.css'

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

export function AdminCatalogRequests({ language = 'tr', session }: { language?: Language; session: Session }) {
  const t = labels[language]
  const canCreateProducts = hasGlobalAdminGrant(session, 'catalog.products.create')
  const canEditProducts = hasAdminCapability(session, 'catalog.products.edit')
  const [items, setItems] = useState<RequestItem[]>([])
  const [loading, setLoading] = useState(true)
  const [active, setActive] = useState<RequestItem | null>(null)
  const [mode, setMode] = useState<'match' | 'create-draft' | 'request-changes' | null>(null)
  const [reason, setReason] = useState('')
  const [draft, setDraft] = useState<DraftInput | null>(null)
  const [query, setQuery] = useState('')
  const [matches, setMatches] = useState<Product[]>([])
  const [uneditableMatches, setUneditableMatches] = useState(false)
  const [selectedProductId, setSelectedProductId] = useState('')
  const [imageRightsReviewed, setImageRightsReviewed] = useState(false)
  const [busy, setBusy] = useState(false)
  const [message, setMessage] = useState('')
  const [error, setError] = useState('')
  const [statusFilter, setStatusFilter] = useState('')
  const [page, setPage] = useState(0)
  const [hasMore, setHasMore] = useState(false)

  async function load(pageNumber = page, filter = statusFilter, preserveError = false) {
    setLoading(true); if (!preserveError) setError('')
    const params = new URLSearchParams({ page: String(pageNumber), limit: '50' })
    if (filter) params.set('status', filter)
    try {
      const response = await request('admin/catalog-requests?' + params.toString(), 'GET')
      const result = await response.json()
      setItems(result.items); setHasMore(result.hasMore)
    }
    catch { setError(t.failed) }
    finally { setLoading(false) }
  }
  useEffect(() => { void load(page, statusFilter) }, [page, statusFilter])

  function begin(item: RequestItem, nextMode: NonNullable<typeof mode>) {
    setActive(item); setMode(nextMode); setReason(''); setDraft(nextMode === 'create-draft' ? initialDraft(item) : null)
    setMatches([]); setQuery(''); setSelectedProductId(''); setImageRightsReviewed(false); setError(''); setMessage('')
  }

  async function searchCatalog() {
    if (query.trim().length < 2) return
    setError('')
    try {
      const response = await fetch('/api/v1/products?q=' + encodeURIComponent(query.trim()) + '&lang=' + language)
      if (!response.ok) throw new Error()
      const products: Product[] = (await response.json()).items
      const editable = products.filter(product => hasAdminGrant(session, 'catalog.products.edit', 'product', product.id))
      setMatches(editable)
      setUneditableMatches(products.length > 0 && editable.length === 0)
    } catch { setError(t.failed) }
  }

  async function decide(event: FormEvent) {
    event.preventDefault()
    if (!active || !mode) return
    setBusy(true); setError(''); setMessage('')
    const payload = mode === 'request-changes'
      ? { action: mode, expectedRevision: active.revision, reason }
      : mode === 'match'
        ? { action: mode, expectedRevision: active.revision, productId: selectedProductId, reason }
        : { action: mode, expectedRevision: active.revision, reason: draft?.reason, imageRightsReviewed, draft: draft && {
          ...draft, reason: draft.reason,
          variants: draft.variants.map(variant => ({ ...variant, measurements: variant.measurements.map(measurement => ({ ...measurement, unit: 'cm' })) })),
        } }
    try {
      await request(`admin/catalog-requests/${active.id}/decisions`, 'POST', payload)
      setMessage(t.saved); setMode(null); setActive(null); await load()
    } catch (value) {
      setError(value instanceof ApiError && value.code === 'request_changed' ? t.stale : value instanceof ApiError ? value.message : t.error)
      if (value instanceof ApiError) await load(page, statusFilter, true)
    } finally { setBusy(false) }
  }

  function setTranslation(languageCode: 'tr' | 'en', key: keyof TranslationInput, value: string) {
    setDraft(current => current && ({ ...current, translations: { ...current.translations,
      [languageCode]: { ...current.translations[languageCode], [key]: value } } }))
  }

  return <section className="catalog-request-workspace" aria-labelledby="admin-catalog-request-title">
    <div className="catalog-request-heading"><div><span className="catalog-request-eyebrow">MODA · ADMIN REVIEW</span>
      <h2 id="admin-catalog-request-title">{t.title}</h2><p>{t.lead}</p></div><button type="button" className="catalog-request-quiet" onClick={() => void load()}>{t.refresh}</button></div>
    <div className="catalog-request-toolbar"><label>{t.statusFilter}<select value={statusFilter} onChange={event => { setStatusFilter(event.target.value); setPage(0) }}>
      <option value="">{t.allStatuses}</option><option value="pending">{t.pending}</option>
      <option value="changes_required">{t.changes_required}</option><option value="matched">{t.matched}</option><option value="draft_created">{t.draft_created}</option>
    </select></label></div>
    {message && <p className="catalog-request-success" role="status">{message}</p>}
    {error && <p className="catalog-request-error" role="alert">{error}</p>}
    {loading ? <p role="status">{t.loading}</p> : items.length === 0 ? <p className="catalog-request-hint">{t.empty}</p> :
      <div className="catalog-request-list">{items.map(item => <article className="catalog-request-card" key={item.id}>
        <div className="catalog-request-card-title"><div><h4>{item.suggestedName}</h4><p>{item.brand} · {item.model} · {item.color} · {item.category}</p></div>
          <span className={'catalog-request-status status-' + item.status}>{t[item.status]}</span></div>
        <p className="catalog-request-hint">{t.identity}: <code>{item.sellerId}</code> · v{item.revision} · {new Date(item.createdAt).toLocaleDateString(language === 'tr' ? 'tr-TR' : 'en-US')}</p>
        <p>{item.suggestedDescription}</p>
        <p className="catalog-request-hint"><strong>{t.sizes}:</strong> {item.variants.map(variant => `${variant.label}${variant.measurements.length ? ` (${variant.measurements.map(value => `${value.labelTr} ${value.value}${value.unit}`).join(', ')})` : ''}`).join(' · ')}</p>
        <div className="catalog-request-match-list">{item.images.map(image => <a key={image.url} href={image.url} target="_blank" rel="noreferrer">
          <img src={image.url} alt={image.altText} loading="lazy" /><span>{image.altText}</span><small>{image.rightsBasis === 'seller-owned' ? t.sellerOwned : image.rightsBasis === 'licensed' ? t.licensed : t.brandProvided} · {t.proof}</small>
        </a>)}</div>
        {item.decisionReason && <p className="catalog-request-reason"><strong>{t.reason}:</strong> {item.decisionReason}</p>}
        {item.productId && <p className="catalog-request-hint">{t.product}: <code>{item.productId}</code></p>}
        {['pending', 'changes_required'].includes(item.status) && !canCreateProducts && !canEditProducts &&
          <p className="catalog-request-hint" role="status">{t.readOnly}</p>}
        {['pending', 'changes_required'].includes(item.status) && (canCreateProducts || canEditProducts) && <div className="catalog-request-actions">
          {canEditProducts && <button type="button" onClick={() => begin(item, 'match')}>{t.match}</button>}
          {canCreateProducts && <>
            <button type="button" className="catalog-request-secondary" onClick={() => begin(item, 'create-draft')}>{t.create}</button>
            <button type="button" className="catalog-request-quiet" onClick={() => begin(item, 'request-changes')}>{t.ask}</button>
          </>}
        </div>}
        {active?.id === item.id && mode && <form className="catalog-request-form" onSubmit={decide}>
          <div className="catalog-request-form-heading"><div><span className="catalog-request-eyebrow">{t.request}</span><h3>{mode === 'match' ? t.match : mode === 'create-draft' ? t.create : t.ask}</h3></div>
            <button type="button" className="catalog-request-quiet" onClick={() => setMode(null)}>{t.cancel}</button></div>
          {mode === 'match' && <>
            <div className="catalog-request-search" role="search">
              <input aria-label={t.search} type="search" minLength={2} value={query} onChange={event => setQuery(event.target.value)} placeholder={t.search} />
              <button type="button" onClick={() => void searchCatalog()}>{t.searchButton}</button>
            </div>
            <p className="catalog-request-hint">{t.searchHint}</p>
            {matches.map(product => <label className="catalog-request-match-choice" key={product.id}>
              <input type="radio" name={'product-' + item.id} checked={selectedProductId === product.id} onChange={() => setSelectedProductId(product.id)} />
              <span><strong>{product.name}</strong><small>{product.category} · {product.color || '—'} · {product.slug}</small></span>
            </label>)}
            {matches.length === 0 && query.length > 1 && <p className="catalog-request-hint">{uneditableMatches ? t.noEditableMatches : t.noExact}</p>}
          </>}
          {mode === 'create-draft' && draft && <>
            <label>{t.slug}<input required maxLength={120} pattern="[a-z0-9]+(-[a-z0-9]+)*" value={draft.slug} onChange={event => setDraft(current => current && ({ ...current, slug: slugify(event.target.value) }))} /></label>
            {(['tr', 'en'] as const).map(code => <fieldset className="catalog-request-section" key={code}><legend>{code.toUpperCase()}</legend>
              <label>{code === 'tr' ? t.nameTr : t.nameEn}<input required maxLength={150} value={draft.translations[code].name} onChange={event => setTranslation(code, 'name', event.target.value)} /></label>
              <label>{code === 'tr' ? t.categoryTr : t.categoryEn}<input required maxLength={80} value={draft.translations[code].category} onChange={event => setTranslation(code, 'category', event.target.value)} /></label>
              <label>{code === 'tr' ? t.colorTr : t.colorEn}<input maxLength={80} value={draft.translations[code].color} onChange={event => setTranslation(code, 'color', event.target.value)} /></label>
              <label>{code === 'tr' ? t.descriptionTr : t.descriptionEn}<textarea required maxLength={3000} rows={3} value={draft.translations[code].description} onChange={event => setTranslation(code, 'description', event.target.value)} /></label>
              <label>{code === 'tr' ? t.measureTr : t.measureEn}<textarea maxLength={1500} rows={2} value={draft.translations[code].measurementMethod} onChange={event => setTranslation(code, 'measurementMethod', event.target.value)} /></label>
            </fieldset>)}
            {draft.images.length > 0 && <label className="catalog-request-consent catalog-request-admin-consent">
              <input type="checkbox" required checked={imageRightsReviewed} onChange={event => setImageRightsReviewed(event.target.checked)} />{t.imageRightsReview}
            </label>}
            <label>{t.draftReason}<textarea required maxLength={500} value={draft.reason} onChange={event => setDraft(current => current && ({ ...current, reason: event.target.value }))} /></label>
          </>}
          {mode === 'request-changes' && <label>{t.reasonLabel}<textarea required maxLength={500} value={reason} onChange={event => setReason(event.target.value)} /></label>}
          {mode === 'match' && <label>{t.reasonLabel}<textarea required maxLength={500} value={reason} onChange={event => setReason(event.target.value)} /></label>}
          <div className="catalog-request-actions"><button type="submit" disabled={busy || mode === 'match' && !selectedProductId || mode === 'create-draft' && (!draft?.reason.trim() || Boolean(draft?.images.length) && !imageRightsReviewed)}>
            {busy ? '…' : mode === 'match' ? t.submitMatch : mode === 'create-draft' ? t.saveDraft : t.submitAsk}</button></div>
        </form>}
      </article>)}</div>}
    <nav className="catalog-request-pagination" aria-label={language === 'tr' ? 'İstek sayfaları' : 'Request pages'}>
      <button type="button" className="catalog-request-quiet" disabled={page === 0 || loading}
        onClick={() => setPage(value => Math.max(0, value - 1))}>{t.previousPage}</button>
      <span>{page + 1}</span>
      <button type="button" className="catalog-request-quiet" disabled={!hasMore || loading}
        onClick={() => setPage(value => value + 1)}>{t.nextPage}</button>
    </nav>
  </section>
}
