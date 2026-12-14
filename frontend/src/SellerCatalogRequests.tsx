import { useEffect, useMemo, useRef, useState, type Dispatch, type FormEvent, type SetStateAction } from 'react'
import { ApiError, request, type Product, type ProductMeasurement } from './catalog'
import './catalog-requests.css'

type Language = 'tr' | 'en'
type MeasurementDraft = { key: string; labelTr: string; labelEn: string; value: string; unit: 'cm' }
type VariantDraft = { label: string; measurements: MeasurementDraft[] }
type ImageDraft = { url: string; altText: string; rightsBasis: 'seller-owned' | 'licensed' | 'brand-provided'; rightsConfirmed: boolean }
type RequestForm = {
  brand: string; model: string; color: string; category: string; suggestedName: string
  suggestedDescription: string; measurementMethod: string; variants: VariantDraft[]; images: ImageDraft[]
}
type CatalogRequest = {
  id: string; sellerId: string; status: 'pending' | 'changes_required' | 'matched' | 'draft_created'
  brand: string; model: string; color: string; category: string; suggestedName: string
  suggestedDescription: string; measurementMethod: string; variants: Array<{ label: string; measurements: ProductMeasurement[] }>
  images: Array<{ url: string; altText: string; rightsBasis: string; rightsConfirmed: boolean }>
  revision: number; decisionReason: string | null; productId: string | null; createdAt: string
}

const blankVariant = (): VariantDraft => ({ label: '', measurements: [] })
const blankImage = (): ImageDraft => ({ url: '', altText: '', rightsBasis: 'licensed', rightsConfirmed: false })
function newIdempotencyKey() {
  if (typeof crypto !== 'undefined' && typeof crypto.randomUUID === 'function') return crypto.randomUUID()
  const bytes = new Uint8Array(16)
  if (typeof crypto !== 'undefined' && typeof crypto.getRandomValues === 'function') {
    crypto.getRandomValues(bytes)
  } else {
    bytes.forEach((_, index) => { bytes[index] = Math.floor(Math.random() * 256) })
  }
  bytes[6] = (bytes[6] & 0x0f) | 0x40
  bytes[8] = (bytes[8] & 0x3f) | 0x80
  const hex = Array.from(bytes, value => value.toString(16).padStart(2, '0')).join('')
  return `${hex.slice(0, 8)}-${hex.slice(8, 12)}-${hex.slice(12, 16)}-${hex.slice(16, 20)}-${hex.slice(20)}`
}
const blankForm = (): RequestForm => ({
  brand: '', model: '', color: '', category: '', suggestedName: '', suggestedDescription: '', measurementMethod: '',
  variants: [blankVariant()], images: [blankImage()],
})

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
type Copy = { [K in keyof typeof copy.tr]: string }

function formFromRequest(request: CatalogRequest): RequestForm {
  return {
    brand: request.brand, model: request.model, color: request.color, category: request.category,
    suggestedName: request.suggestedName, suggestedDescription: request.suggestedDescription, measurementMethod: request.measurementMethod,
    variants: request.variants.map(variant => ({ label: variant.label, measurements: variant.measurements.map(measurement => ({
      key: measurement.key, labelTr: measurement.labelTr, labelEn: measurement.labelEn,
      value: String(measurement.value), unit: 'cm',
    })) })),
    images: request.images.map(image => ({ ...image, rightsBasis: image.rightsBasis as ImageDraft['rightsBasis'] })),
  }
}

export function SellerCatalogRequests({ language = 'tr' }: { language?: Language }) {
  const text: Copy = copy[language]
  const [query, setQuery] = useState('')
  const [matches, setMatches] = useState<Product[]>([])
  const [searchState, setSearchState] = useState<'idle' | 'loading' | 'ready' | 'error'>('idle')
  const [form, setForm] = useState<RequestForm>(blankForm)
  const [showForm, setShowForm] = useState(false)
  const [editing, setEditing] = useState<CatalogRequest | null>(null)
  const [requests, setRequests] = useState<CatalogRequest[]>([])
  const [busy, setBusy] = useState(false)
  const [message, setMessage] = useState('')
  const [error, setError] = useState('')
  const submissionKey = useRef<string | null>(null)
  const revisionKey = useRef<string | null>(null)
  const requestBody = useMemo(() => ({ ...form,
    variants: form.variants.map(variant => ({ label: variant.label.trim(), measurements: variant.measurements.map(item => ({
      ...item, value: Number(item.value), unit: 'cm',
    })) })),
    images: form.images.map(image => ({ ...image, url: image.url.trim(), altText: image.altText.trim() })),
  }), [form])

  async function loadRequests() {
    try {
      const response = await request('seller/catalog-requests', 'GET')
      setRequests((await response.json()).items)
    } catch { setError(text.loadError) }
  }
  useEffect(() => { void loadRequests() }, [])

  async function searchCatalog(event: FormEvent) {
    event.preventDefault()
    if (query.trim().length < 2) { setSearchState('idle'); return }
    setSearchState('loading'); setError('')
    try {
      const response = await fetch('/api/v1/products?q=' + encodeURIComponent(query.trim()) + '&lang=' + language)
      if (!response.ok) throw new Error()
      setMatches((await response.json()).items)
      setSearchState('ready')
    } catch { setSearchState('error') }
  }

  function startRequest() { setEditing(null); setShowForm(true); setForm(blankForm()); setMessage(''); setError('') }
  function revise(item: CatalogRequest) { setEditing(item); setShowForm(true); setForm(formFromRequest(item)); setMessage(''); setError('') }
  function closeForm() { setEditing(null); setShowForm(false); setForm(blankForm()); submissionKey.current = null; revisionKey.current = null }

  async function submit(event: FormEvent) {
    event.preventDefault(); setBusy(true); setError(''); setMessage('')
    try {
      const key = editing ? (revisionKey.current ??= newIdempotencyKey()) : (submissionKey.current ??= newIdempotencyKey())
      const response = await request(editing ? `seller/catalog-requests/${editing.id}` : 'seller/catalog-requests',
        editing ? 'PUT' : 'POST', requestBody, { headers: { 'Idempotency-Key': key } })
      const saved: CatalogRequest | undefined = response.status === 204 ? undefined : await response.json()
      await loadRequests()
      setMessage(editing ? text.revised : text.sent)
      closeForm()
      if (saved) setRequests(current => [saved, ...current.filter(item => item.id !== saved.id)])
    } catch (value) { setError(value instanceof ApiError ? value.message : text.failed) }
    finally { setBusy(false) }
  }

  function updateVariant(index: number, update: Partial<VariantDraft>) {
    setForm(current => ({ ...current, variants: current.variants.map((variant, i) => i === index ? { ...variant, ...update } : variant) }))
  }
  function updateImage(index: number, update: Partial<ImageDraft>) {
    setForm(current => ({ ...current, images: current.images.map((image, i) => i === index ? { ...image, ...update } : image) }))
  }

  return <section className="catalog-request-workspace" aria-labelledby="seller-catalog-request-title">
    <div className="catalog-request-heading">
      <div><span className="catalog-request-eyebrow">MODA · CATALOG</span><h2 id="seller-catalog-request-title">{text.title}</h2><p>{text.lead}</p></div>
    </div>
    <form className="catalog-request-search" role="search" onSubmit={searchCatalog}>
      <label className="catalog-request-search-label"><span className="visually-hidden">{text.search}</span>
        <input type="search" value={query} onChange={event => setQuery(event.target.value)} placeholder={text.search} aria-label={text.search} />
      </label>
      <button type="submit" disabled={searchState === 'loading' || query.trim().length < 2}>{searchState === 'loading' ? text.searching : text.searchButton}</button>
    </form>
    {searchState === 'idle' && query.length > 0 && query.trim().length < 2 && <p className="catalog-request-hint">{text.noSearch}</p>}
    {searchState === 'error' && <p className="catalog-request-error" role="alert">{text.unavailable}</p>}
    {searchState === 'ready' && <div className="catalog-request-results">
      {matches.length > 0 && <><h3>{text.candidate}</h3><p className="catalog-request-hint">{text.similar}</p><ul className="catalog-request-match-list">
        {matches.slice(0, 8).map(product => <li key={product.id}>
          {product.images[0] ? <img src={product.images[0].url} alt={product.images[0].altText || product.name} loading="lazy" /> : <span className="catalog-request-image-empty" />}
          <div><strong>{product.name}</strong><span>{product.category} · {product.color || '—'}</span><small>{product.variants.map(variant => variant.label).join(' / ')}</small></div>
        </li>)}
      </ul></>}
      <div className="catalog-request-cta"><div><h3>{text.noExact}</h3><p>{matches.length ? text.similar : text.noMatches}</p></div>
        <button type="button" onClick={startRequest}>{text.request}</button></div>
    </div>}
    {error && <p className="catalog-request-error" role="alert">{error}</p>}
    {message && <p className="catalog-request-success" role="status">{message}</p>}
    {showForm && <RequestFormView form={form} text={text} busy={busy} editing={Boolean(editing)} onSubmit={submit} onClose={closeForm}
      setForm={setForm} updateVariant={updateVariant} updateImage={updateImage} />}
    <div className="catalog-request-history">
      <div className="catalog-request-history-heading"><div><span className="catalog-request-eyebrow">WORKFLOW</span><h3>{text.requests}</h3></div></div>
      {requests.length === 0 ? <p className="catalog-request-hint">{text.empty}</p> : <div className="catalog-request-list">
        {requests.map(item => <article className="catalog-request-card" key={item.id}>
          <div className="catalog-request-card-title"><div><h4>{item.suggestedName}</h4><p>{item.brand} · {item.model} · {item.color}</p></div>
            <span className={'catalog-request-status status-' + item.status}>{text[item.status]}</span></div>
          {item.decisionReason && <p className="catalog-request-reason"><strong>{text.reason}:</strong> {item.decisionReason}</p>}
          {item.productId && <p className="catalog-request-hint"><strong>{text.product}:</strong> <code>{item.productId}</code></p>}
          {item.status === 'changes_required' && <button type="button" onClick={() => revise(item)}>{text.revise}</button>}
        </article>)}
      </div>}
    </div>
  </section>
}

function RequestFormView({ form, text, busy, editing, onSubmit, onClose, setForm, updateVariant, updateImage }: {
  form: RequestForm; text: Copy; busy: boolean; editing: boolean; onSubmit: (event: FormEvent) => void
  onClose: () => void; setForm: Dispatch<SetStateAction<RequestForm>>
  updateVariant: (index: number, update: Partial<VariantDraft>) => void; updateImage: (index: number, update: Partial<ImageDraft>) => void
}) {
  const labels = text
  return <form className="catalog-request-form" onSubmit={onSubmit}>
    <div className="catalog-request-form-heading"><div><span className="catalog-request-eyebrow">{editing ? 'REVISION' : 'NEW SHARED PRODUCT'}</span><h3>{labels.request}</h3></div>
      {editing && <button type="button" className="catalog-request-quiet" onClick={onClose}>{labels.cancel}</button>}</div>
    <div className="catalog-request-field-grid">
      <label>{labels.brand}<input required maxLength={200} value={form.brand} onChange={event => setForm(current => ({ ...current, brand: event.target.value }))} /></label>
      <label>{labels.model}<input required maxLength={240} value={form.model} onChange={event => setForm(current => ({ ...current, model: event.target.value }))} /></label>
      <label>{labels.color}<input required maxLength={120} value={form.color} onChange={event => setForm(current => ({ ...current, color: event.target.value }))} /></label>
      <label>{labels.category}<input required maxLength={120} value={form.category} onChange={event => setForm(current => ({ ...current, category: event.target.value }))} /></label>
      <label className="catalog-request-wide">{labels.suggestedName}<input required maxLength={240} value={form.suggestedName} onChange={event => setForm(current => ({ ...current, suggestedName: event.target.value }))} /></label>
      <label className="catalog-request-wide">{labels.description}<textarea required maxLength={5000} rows={4} value={form.suggestedDescription} onChange={event => setForm(current => ({ ...current, suggestedDescription: event.target.value }))} /></label>
      <label className="catalog-request-wide">{labels.measurementMethod}<textarea required maxLength={1500} rows={2} value={form.measurementMethod} onChange={event => setForm(current => ({ ...current, measurementMethod: event.target.value }))} /></label>
    </div>
    <fieldset className="catalog-request-section"><legend>{labels.sizes}</legend>
      <p className="catalog-request-hint">{labels.measurementsOptional}</p>
      {form.variants.map((variant, index) => <div className="catalog-request-variant" key={index}>
        <div className="catalog-request-row-heading"><label>{labels.size}<input required maxLength={80} value={variant.label} onChange={event => updateVariant(index, { label: event.target.value })} /></label>
          <button type="button" className="catalog-request-quiet" disabled={form.variants.length === 1} onClick={() => setForm(current => ({ ...current, variants: current.variants.filter((_, i) => i !== index) }))}>{labels.remove}</button></div>
        {variant.measurements.map((measurement, measurementIndex) => <div className="catalog-request-measurement" key={measurementIndex}>
          <label>{labels.measureKey}<input required maxLength={40} value={measurement.key} onChange={event => {
            const measurements = variant.measurements.map((item, i) => i === measurementIndex ? { ...item, key: event.target.value.toLowerCase().replace(/\s+/g, '-') } : item)
            updateVariant(index, { measurements })
          }} /></label>
          <label>{labels.labelTr}<input required maxLength={80} value={measurement.labelTr} onChange={event => updateVariant(index, { measurements: variant.measurements.map((item, i) => i === measurementIndex ? { ...item, labelTr: event.target.value } : item) })} /></label>
          <label>{labels.labelEn}<input required maxLength={80} value={measurement.labelEn} onChange={event => updateVariant(index, { measurements: variant.measurements.map((item, i) => i === measurementIndex ? { ...item, labelEn: event.target.value } : item) })} /></label>
          <label>{labels.valueCm}<input required type="number" min="0.01" max="1000" step="0.01" value={measurement.value} onChange={event => updateVariant(index, { measurements: variant.measurements.map((item, i) => i === measurementIndex ? { ...item, value: event.target.value } : item) })} /></label>
          <button type="button" className="catalog-request-quiet" onClick={() => updateVariant(index, { measurements: variant.measurements.filter((_, i) => i !== measurementIndex) })}>{labels.remove}</button>
        </div>)}
        <button type="button" className="catalog-request-quiet" onClick={() => updateVariant(index, { measurements: [...variant.measurements, { key: '', labelTr: '', labelEn: '', value: '', unit: 'cm' }] })}>{labels.addMeasurement}</button>
      </div>)}
      <button type="button" className="catalog-request-secondary" onClick={() => setForm(current => ({ ...current, variants: [...current.variants, blankVariant()] }))}>{labels.addSize}</button>
    </fieldset>
    <fieldset className="catalog-request-section"><legend>{labels.photos}</legend>
      {form.images.map((image, index) => <div className="catalog-request-image-row" key={index}>
        <label>{labels.imageUrl}<input required type="url" pattern="https://.*" maxLength={2048} value={image.url} onChange={event => updateImage(index, { url: event.target.value })} placeholder="https://…" /></label>
        <label>{labels.alt}<input required maxLength={300} value={image.altText} onChange={event => updateImage(index, { altText: event.target.value })} /></label>
        <label>{labels.rights}<select value={image.rightsBasis} onChange={event => updateImage(index, { rightsBasis: event.target.value as ImageDraft['rightsBasis'] })}>
          <option value="seller-owned">{labels.owned}</option><option value="licensed">{labels.licensed}</option><option value="brand-provided">{labels.brandRight}</option>
        </select></label>
        <label className="catalog-request-consent"><input type="checkbox" required checked={image.rightsConfirmed} onChange={event => updateImage(index, { rightsConfirmed: event.target.checked })} />{labels.rightsConfirm}</label>
        <button type="button" className="catalog-request-quiet" disabled={form.images.length === 1} onClick={() => setForm(current => ({ ...current, images: current.images.filter((_, i) => i !== index) }))}>{labels.remove}</button>
      </div>)}
      <button type="button" className="catalog-request-secondary" onClick={() => setForm(current => ({ ...current, images: [...current.images, blankImage()] }))}>{labels.addPhoto}</button>
    </fieldset>
    <div className="catalog-request-actions"><button type="submit" disabled={busy}>{busy ? labels.submitting : editing ? labels.saveRevision : labels.submit}</button></div>
  </form>
}
