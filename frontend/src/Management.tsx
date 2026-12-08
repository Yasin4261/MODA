import { useText } from './language'
import { useEffect, useRef, useState, type FormEvent } from 'react'
import { hasAdminCapability, hasAdminGrant, hasGlobalAdminGrant, request, visitor, type AdminProduct, type DraftVariant, type Product, type ProductDraftContent, type ProductImage, type Session, type Variant } from './catalog'

function useSubmission() {
  const [busy, setBusy] = useState(false)
  const [message, setMessage] = useState('')
  async function submit(event: FormEvent<HTMLFormElement>, action: (fields: FormData) => Promise<void>, success: string) {
    event.preventDefault()
    setBusy(true)
    setMessage('')
    try {
      await action(new FormData(event.currentTarget))
      setMessage(success)
    } catch (error) {
      setMessage(error instanceof Error ? error.message : 'Request failed.')
    } finally {
      setBusy(false)
    }
  }
  return { busy, message, submit }
}

export function Account({ session, change, expanded = false }: { session: Session; change: (session: Session) => void; expanded?: boolean }) {
  const t = useText()
  const { busy, message, submit } = useSubmission()
  const [mfa, setMfa] = useState<'none' | 'enroll' | 'challenge' | 'change' | 'recovery'>('none')
  const [secret, setSecret] = useState('')
  const [recoveryCodes, setRecoveryCodes] = useState<string[]>([])
  const [pendingSession, setPendingSession] = useState<Session | null>(null)
  if (session.id && mfa === 'none') return <form className="account" onSubmit={e => submit(e, async () => {
    await request('auth/logout', 'POST')
    change(visitor)
  }, '')}>
    <span>{session.name}</span>
    {(session.role === 'Admin' || session.role === 'Seller') && <button type="button" disabled={busy} onClick={() => setMfa('change')}>{t('Change authenticator')}</button>}
    <button disabled={busy}>{t('Sign out')}</button><span role="status">{t(message)}</span>
  </form>
  if (mfa === 'recovery') return <section className="account">
    <p>{t('Save these recovery codes in a safe place. Each code can be used once.')}</p>
    <ul>{recoveryCodes.map(code => <li key={code}><code>{code}</code></li>)}</ul>
    <button type="button" onClick={() => { if (pendingSession) change(pendingSession); setMfa('none') }}>{t('Continue')}</button>
  </section>
  if (mfa === 'enroll' || mfa === 'challenge' || mfa === 'change') return <form className="account" onSubmit={e => submit(e, async fields => {
    const value = String(fields.get('code') ?? '').trim()
    const recovery = fields.get('recovery') === 'on'
    if (mfa === 'change') {
      await request('auth/mfa/change', 'POST', recovery ? { recoveryCode: value } : { code: value })
      const enrollment = await request('auth/mfa/enrollment', 'POST')
      setSecret((await enrollment.json()).secret)
      setMfa('enroll')
      return
    }
    const response = await request(mfa === 'enroll' ? 'auth/mfa/enrollment' : 'auth/mfa/challenge', mfa === 'enroll' ? 'PUT' : 'POST', recovery ? { recoveryCode: value } : { code: value })
    const result = await response.json()
    if (mfa === 'enroll') {
      setPendingSession(result.session)
      setRecoveryCodes(result.recoveryCodes)
      setMfa('recovery')
    } else { change(result); setMfa('none') }
  }, '')}>
    {mfa === 'enroll' && <><p>{t('Add this key to your authenticator app, then enter its code.')}</p><code>{secret}</code></>}
    {mfa === 'change' && <p>{t('Enter an authenticator or recovery code to rotate your factor.')}</p>}
    <label>{t('Authentication or recovery code')}<input name="code" autoComplete="one-time-code" required /></label>
    {(mfa === 'challenge' || mfa === 'change') && <label><input name="recovery" type="checkbox" />{t('Use a recovery code')}</label>}
    <button disabled={busy}>{t('Verify')}</button><span role="status">{t(message)}</span>
  </form>
  if (!expanded) return null
  return <form className="account" onSubmit={e => submit(e, async fields => {
    const account = String(fields.get('account')).trim()
    const password = fields.get('password')
    const response = await fetch('/api/v1/' + (account.includes('@') ? 'auth/login' : 'session'), {
      method: 'POST', headers: { 'Content-Type': 'application/json', 'X-Moda-Request': '1' },
      body: JSON.stringify(account.includes('@') ? { email: account, password } : { account, password }),
    })
    if (response.status === 428) {
      const enrollment = await request('auth/mfa/enrollment', 'POST')
      setSecret((await enrollment.json()).secret)
      setMfa('enroll')
      return
    }
    if (response.status === 202) { setMfa('challenge'); return }
    if (!response.ok) throw new Error('Check your sign-in details and verify your email.')
    change(await response.json())
  }, '')}>
    <label>{t('Account')}<input name="account" autoComplete="username" required /></label>
    <label>{t('Password')}<input name="password" type="password" autoComplete="current-password" required /></label>
    <button disabled={busy}>{t('Sign in')}</button><span role="status">{t(message)}</span>
  </form>
}

type DraftVariantInput = { id?: string; label: string; active: boolean }
type DraftImageInput = { id?: string; url: string; altText: string; sortOrder: number }
type DraftPayload = {
  slug: string
  translations: Record<'tr' | 'en', ProductDraftContent['translations']['tr']>
  variants: DraftVariantInput[]
  images: DraftImageInput[]
  reason: string
}
type PreviewProduct = Product & { isPreview: boolean; status: string }

function payloadFromForm(fields: FormData, existing?: ProductDraftContent): DraftPayload {
  const sizes = String(fields.get('sizes') ?? '').split(',').map(size => size.trim()).filter(Boolean)
  const url = String(fields.get('photoUrl') ?? '').trim()
  const altText = String(fields.get('photoAltText') ?? '').trim()
  return {
    slug: String(fields.get('slug') ?? '').trim(),
    reason: String(fields.get('reason') ?? '').trim(),
    translations: {
      tr: { name: String(fields.get('nameTr') ?? ''), category: String(fields.get('categoryTr') ?? '') },
      en: { name: String(fields.get('nameEn') ?? ''), category: String(fields.get('categoryEn') ?? '') },
    },
    variants: sizes.map((label, index) => {
      const match = existing?.variants.find(variant => variant.label === label) ?? existing?.variants[index]
      return { ...(match ? { id: match.id } : {}), label, active: true }
    }),
    images: url || altText ? [{ ...(existing?.images.find(image => image.url === url) ? { id: existing.images.find(image => image.url === url)!.id } : {}), url, altText, sortOrder: 0 }] : [],
  }
}

function ProductPreview({ product }: { product: Product }) {
  const t = useText()
  const image = product.images[0]
  const [failed, setFailed] = useState(false)
  useEffect(() => setFailed(false), [image?.id, image?.url])
  return <section className="product-preview" aria-label={t('Preview')}>
    <h3>{product.name}</h3><p className="category">{product.category}</p>
    {image && !failed ? <img className="product-photo" src={image.url} alt={image.altText || product.name} onError={() => setFailed(true)} /> :
      <div className="photo-empty" role="img" aria-label={t('Photo unavailable')}>{t('Photo unavailable')}</div>}
    <ul>{product.variants.map(variant => <li key={variant.id}>{variant.label}</li>)}</ul>
  </section>
}

function ProductEditor({ product, language, reload, refresh, close, canRead, canEdit, canPublish }: {
  product: AdminProduct
  language: 'tr' | 'en'
  reload: () => Promise<AdminProduct[]>
  refresh: () => void
  close: () => void
  canRead: boolean
  canEdit: boolean
  canPublish: boolean
}) {
  const t = useText()
  const content = product.draft ?? product.published
  const [slug, setSlug] = useState(content?.slug ?? '')
  const [translations, setTranslations] = useState(content?.translations ?? {
    tr: { name: '', category: '' }, en: { name: '', category: '' },
  })
  const [variants, setVariants] = useState<DraftVariantInput[]>(content?.variants.map(v => ({ ...v })) ?? [{ label: '', active: true }])
  const [images, setImages] = useState<DraftImageInput[]>(content?.images.map(image => ({ ...image })) ?? [])
  const [preview, setPreview] = useState<PreviewProduct | null>(null)
  const [busy, setBusy] = useState(false)
  const [message, setMessage] = useState('')
  const [reason, setReason] = useState('')

  function sync(saved: ProductDraftContent) {
    setSlug(saved.slug)
    setTranslations(saved.translations)
    setVariants(saved.variants.map(variant => ({ ...variant })))
    setImages(saved.images.map(image => ({ ...image })))
  }
  function changeTranslation(languageCode: 'tr' | 'en', field: 'name' | 'category', value: string) {
    setTranslations(current => ({ ...current, [languageCode]: { ...current[languageCode], [field]: value } }))
  }
  function changeVariant(index: number, field: 'label' | 'active', value: string | boolean) {
    setVariants(current => current.map((variant, i) => i === index ? { ...variant, [field]: value } : variant))
  }
  function changeImage(index: number, field: 'url' | 'altText' | 'sortOrder', value: string) {
    setImages(current => current.map((image, i) => i === index ? { ...image, [field]: field === 'sortOrder' ? Number(value) : value } : image))
  }
  async function persist(actionReason: string): Promise<ProductDraftContent> {
    await request('admin/products/' + product.id + '/draft', 'PUT', { slug, translations, variants, images, reason: actionReason })
    const items = await reload()
    const saved = items.find(item => item.id === product.id)?.draft
    if (!saved) throw new Error('Catalog unavailable.')
    sync(saved)
    return saved
  }
  async function submitEditor(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    const action = (event.nativeEvent as SubmitEvent).submitter?.getAttribute('data-action') ?? 'save'
    const actionReason = reason.trim()
    setBusy(true)
    setMessage('')
    try {
      if (!actionReason) throw new Error('Enter a reason before changing catalog content.')
      await persist(actionReason)
      if (action === 'preview') {
        const response = await request('admin/products/' + product.id + '/preview?lang=' + language, 'GET')
        setPreview(await response.json())
        setMessage('Preview ready.')
      } else if (action === 'publish') {
        await request('admin/products/' + product.id + '/publish', 'POST', { reason: actionReason })
        refresh()
        await reload()
        close()
      } else {
        setMessage('Draft saved.')
      }
    } catch (error) {
      setMessage(error instanceof Error ? error.message : 'Request failed.')
    } finally {
      setBusy(false)
    }
  }
  async function archive() {
    const actionReason = reason.trim()
    if (!actionReason) { setMessage('Enter a reason before changing catalog content.'); return }
    setBusy(true)
    setMessage('')
    try {
      await request('admin/products/' + product.id + '/archive', 'POST', { reason: actionReason })
      refresh()
      await reload()
      setMessage('Product archived.')
    } catch (error) {
      setMessage(error instanceof Error ? error.message : 'Request failed.')
    } finally {
      setBusy(false)
    }
  }
  async function publishWithoutEditing() {
    const actionReason = reason.trim()
    if (!actionReason) { setMessage('Enter a reason before changing catalog content.'); return }
    setBusy(true)
    setMessage('')
    try {
      await request('admin/products/' + product.id + '/publish', 'POST', { reason: actionReason })
      refresh()
      await reload()
      close()
    } catch (error) {
      setMessage(error instanceof Error ? error.message : 'Request failed.')
    } finally {
      setBusy(false)
    }
  }
  return <section className="workspace product-editor">
    <h2>{t('Edit product')}: {content?.slug ?? product.id}</h2>
    <p>{t('Status')}: {t(product.status)}</p>
    {!canEdit && <p>{t('This product is read-only with your current Admin grant.')}</p>}
    {canEdit && <form onSubmit={submitEditor}>
      <label>{t('URL slug')}<input value={slug} onChange={event => setSlug(event.target.value)} required pattern="[a-z0-9]+(-[a-z0-9]+)*" maxLength={120} /></label>
      <label>{t('Product name (Turkish)')}<input value={translations.tr.name} onChange={event => changeTranslation('tr', 'name', event.target.value)} required maxLength={150} /></label>
      <label>{t('Category (Turkish)')}<input value={translations.tr.category} onChange={event => changeTranslation('tr', 'category', event.target.value)} required maxLength={80} /></label>
      <label>{t('Product name (English)')}<input value={translations.en.name} onChange={event => changeTranslation('en', 'name', event.target.value)} required maxLength={150} /></label>
      <label>{t('Category (English)')}<input value={translations.en.category} onChange={event => changeTranslation('en', 'category', event.target.value)} required maxLength={80} /></label>
      <fieldset className="variant-editor"><legend>{t('Variants')}</legend>
        {variants.map((variant, index) => <div className="variant-row" key={variant.id ?? 'new-' + index}>
          <label>{t('Variant label')}<input aria-label={t('Variant label') + ' ' + (index + 1)} value={variant.label} onChange={event => changeVariant(index, 'label', event.target.value)} required maxLength={80} /></label>
          <span>{t(variant.active ? 'Active' : 'Inactive')}</span>
          <button type="button" onClick={() => changeVariant(index, 'active', !variant.active)}>{t(variant.active ? 'Remove variant' : 'Restore variant')} · {index + 1}</button>
        </div>)}
        <button type="button" onClick={() => setVariants(current => [...current, { label: '', active: true }])}>{t('Add variant')}</button>
      </fieldset>
      <fieldset className="image-editor"><legend>{t('Product photos')}</legend>
        {images.map((image, index) => <div className="image-row" key={image.id ?? 'new-image-' + index}>
          <label>{t('Product photo URL')}<input aria-label={t('Product photo URL') + ' ' + (index + 1)} value={image.url} onChange={event => changeImage(index, 'url', event.target.value)} required maxLength={2048} /></label>
          <label>{t('Product photo alt text')}<input aria-label={t('Product photo alt text') + ' ' + (index + 1)} value={image.altText} onChange={event => changeImage(index, 'altText', event.target.value)} required maxLength={300} /></label>
          <label>{t('Sort order')}<input type="number" min="0" max="11" value={image.sortOrder} onChange={event => changeImage(index, 'sortOrder', event.target.value)} required /></label>
          <button type="button" onClick={() => setImages(current => current.filter((_, i) => i !== index))}>{t('Remove photo')} · {index + 1}</button>
        </div>)}
        <button type="button" onClick={() => setImages(current => [...current, { url: '', altText: '', sortOrder: Math.max(-1, ...current.map(image => image.sortOrder)) + 1 }])}>{t('Add photo')}</button>
      </fieldset>
      <label>{t('Change reason')}<textarea value={reason} onChange={event => setReason(event.target.value)} required maxLength={500} /></label>
      <div className="editor-actions">
        <button name="action" value="save" data-action="save" disabled={busy}>{t('Save draft')}</button>
        {canRead && <button name="action" value="preview" data-action="preview" disabled={busy}>{t('Preview')}</button>}
        {canPublish && <button name="action" value="publish" data-action="publish" disabled={busy}>{t('Publish')}</button>}
        {canPublish && <button type="button" disabled={busy} onClick={archive}>{t('Archive product')}</button>}
        <button type="button" disabled={busy} onClick={close}>{t('Close editor')}</button>
      </div>
      <p role="status">{t(message)}</p>
    </form>}
    {!canEdit && canPublish && product.draft && <>
      <label>{t('Change reason')}<textarea value={reason} onChange={event => setReason(event.target.value)} required maxLength={500} /></label>
      <button type="button" disabled={busy} onClick={publishWithoutEditing}>{t('Publish draft')}</button>
    </>}
    {preview && <ProductPreview product={preview} />}
  </section>
}

export function Publish({ refresh, language, session }: { refresh: () => void; language: 'tr' | 'en'; session: Session }) {
  const t = useText()
  const canRead = hasAdminCapability(session, 'catalog.products.read')
  const canCreate = hasGlobalAdminGrant(session, 'catalog.products.create')
  const canPublishGlobally = hasGlobalAdminGrant(session, 'catalog.products.publish')
  const { busy, message, submit } = useSubmission()
  const [products, setProducts] = useState<AdminProduct[]>([])
  const [reload, setReload] = useState(0)
  const [selectedId, setSelectedId] = useState<string | null>(null)
  const [loadError, setLoadError] = useState(false)
  const [loadingProducts, setLoadingProducts] = useState(true)
  const [newDraftId, setNewDraftId] = useState<string | null>(null)
  const [newDraftContent, setNewDraftContent] = useState<ProductDraftContent | undefined>()
  const [newPreview, setNewPreview] = useState<PreviewProduct | null>(null)
  const [draftBusy, setDraftBusy] = useState(false)
  const [draftMessage, setDraftMessage] = useState('')
  const createForm = useRef<HTMLFormElement>(null)

  async function reloadProducts(): Promise<AdminProduct[]> {
    if (!canRead) return []
    const response = await request('admin/products', 'GET')
    const data = await response.json() as { items: AdminProduct[] }
    setProducts(data.items)
    setLoadError(false)
    return data.items
  }
  useEffect(() => {
    if (!canRead) {
      setProducts([])
      setLoadingProducts(false)
      setLoadError(false)
      return
    }
    let active = true
    setLoadingProducts(true)
    request('admin/products', 'GET')
      .then(response => response.json())
      .then(data => { if (active) { setProducts(data.items); setLoadError(false) } })
      .catch(() => { if (active) setLoadError(true) })
      .finally(() => { if (active) setLoadingProducts(false) })
    return () => { active = false }
  }, [reload, canRead])

  async function saveNewDraft(showPreview: boolean) {
    const form = createForm.current
    if (!form?.reportValidity()) return
    setDraftBusy(true)
    setDraftMessage('')
    try {
      const body = payloadFromForm(new FormData(form), newDraftContent)
      let id = newDraftId
      if (id) await request('admin/products/' + id + '/draft', 'PUT', body)
      else {
        const created = await request('admin/products/drafts', 'POST', body)
        id = (await created.json()).id
        setNewDraftId(id)
      }
      if (canRead) {
        const items = await reloadProducts()
        const saved = items.find(item => item.id === id)?.draft
        setNewDraftContent(saved ?? undefined)
      }
      if (showPreview && canRead) {
        const response = await request('admin/products/' + id + '/preview?lang=' + language, 'GET')
        setNewPreview(await response.json())
        setDraftMessage('Preview ready.')
      } else setDraftMessage(showPreview ? 'A read grant is needed to preview this draft.' : 'Draft saved.')
    } catch (error) {
      setDraftMessage(error instanceof Error ? error.message : 'Request failed.')
    } finally {
      setDraftBusy(false)
    }
  }

  async function publishNewDraft() {
    if (!newDraftId) return
    const form = createForm.current
    if (!form?.reportValidity()) return
    const actionReason = String(new FormData(form).get('reason') ?? '').trim()
    setDraftBusy(true)
    setDraftMessage('')
    try {
      await request('admin/products/' + newDraftId + '/publish', 'POST', { reason: actionReason })
      setDraftMessage('Product published.')
      setNewDraftId(null)
      if (canRead) setReload(value => value + 1)
      refresh()
    } catch (error) {
      setDraftMessage(error instanceof Error ? error.message : 'Request failed.')
    } finally {
      setDraftBusy(false)
    }
  }

  const selected = products.find(product => product.id === selectedId)
  return <>
    {canCreate && !selectedId && <section className="workspace"><h2>{t(newDraftId ? 'Edit draft' : 'Publish a product')}</h2>
      <form ref={createForm} onSubmit={event => submit(event, async fields => {
        if (newDraftId) {
          await request('admin/products/' + newDraftId + '/draft', 'PUT', payloadFromForm(fields, newDraftContent))
          await request('admin/products/' + newDraftId + '/publish', 'POST', { reason: payloadFromForm(fields, newDraftContent).reason })
        } else {
          const payload = payloadFromForm(fields)
          await request('admin/products', 'POST', {
            slug: payload.slug, sizes: payload.variants.map(variant => variant.label),
            translations: payload.translations, images: payload.images, reason: payload.reason,
          })
        }
        createForm.current?.reset()
        setNewDraftId(null)
        setNewDraftContent(undefined)
        setNewPreview(null)
        refresh()
        setReload(value => value + 1)
      }, 'Product published.')}>
        <label>{t('Product name (Turkish)')}<input name="nameTr" required maxLength={150} /></label>
        <label>{t('Category (Turkish)')}<input name="categoryTr" required maxLength={80} /></label>
        <label>{t('Product name (English)')}<input name="nameEn" required maxLength={150} /></label>
        <label>{t('Category (English)')}<input name="categoryEn" required maxLength={80} /></label>
        <label>{t('URL slug')}<input name="slug" required pattern="[a-z0-9]+(-[a-z0-9]+)*" maxLength={120} /></label>
        <label>{t('Sizes, separated by commas')}<input name="sizes" required /></label>
        <label>{t('Product photo URL')}<input name="photoUrl" maxLength={2048} /></label>
        <label>{t('Product photo alt text')}<input name="photoAltText" maxLength={300} /></label>
        <label>{t('Change reason')}<textarea name="reason" required maxLength={500} /></label>
        <div className="editor-actions">
          {(!newDraftId || hasAdminGrant(session, 'catalog.products.edit', 'product', newDraftId)) &&
            <button type="button" disabled={draftBusy} onClick={() => saveNewDraft(false)}>{t('Save draft')}</button>}
          {canRead && (!newDraftId || hasAdminGrant(session, 'catalog.products.edit', 'product', newDraftId)) &&
            <button type="button" disabled={draftBusy} onClick={() => saveNewDraft(true)}>{t('Preview')}</button>}
          {newDraftId
            ? hasAdminGrant(session, 'catalog.products.edit', 'product', newDraftId) && hasAdminGrant(session, 'catalog.products.publish', 'product', newDraftId) && <button disabled={busy || draftBusy}>{t('Publish draft')}</button>
            : canPublishGlobally && <button disabled={busy || draftBusy}>{t('Publish')}</button>}
        </div>
      </form>
      <p role="status">{t(message || draftMessage)}</p>
      {newPreview && <ProductPreview product={newPreview} />}
      {newDraftId && !hasAdminGrant(session, 'catalog.products.edit', 'product', newDraftId) &&
        hasAdminGrant(session, 'catalog.products.publish', 'product', newDraftId) &&
        <button type="button" disabled={busy || draftBusy} onClick={() => void publishNewDraft()}>{t('Publish draft')}</button>}
      {newDraftId && !hasAdminGrant(session, 'catalog.products.edit', 'product', newDraftId) &&
        <p>{t('Further draft edits need a product-scoped edit grant.')}</p>}
    </section>}
    {canRead && <section className="workspace product-management">
      <h2>{t('Manage products')}</h2>
      {loadError && <p role="alert">{t('Catalog unavailable.')}</p>}
      {loadingProducts && <p role="status">{t('Loading products…')}</p>}
      {!loadingProducts && !loadError && products.length === 0 && <p>{t('No products to translate.')}</p>}
      <ul className="managed-products">{products.map(product => {
        const content = product.draft ?? product.published
        const label = content?.slug ?? product.id
        return <li key={product.id}>
          <div><strong>{label}</strong><p>{t(product.status)}{content ? ' · ' + content.translations.tr.name + ' · ' + content.translations.en.name : ''}</p></div>
          <button type="button" aria-expanded={selectedId === product.id} onClick={() => setSelectedId(selectedId === product.id ? null : product.id)}>
            {t(selectedId === product.id ? 'Close editor' : 'Edit product')} · {label}
          </button>
        </li>
      })}</ul>
    </section>}
    {selected && <ProductEditor key={selected.id} product={selected} language={language} reload={reloadProducts} refresh={refresh}
      close={() => setSelectedId(null)}
      canRead={hasAdminGrant(session, 'catalog.products.read', 'product', selected.id)}
      canEdit={hasAdminGrant(session, 'catalog.products.edit', 'product', selected.id)}
      canPublish={hasAdminGrant(session, 'catalog.products.publish', 'product', selected.id)} />}
  </>
}

export function OfferEditor({ variant, sellerId, refresh }: { variant: Variant; sellerId: string; refresh: () => void }) {
  const t = useText()
  const existing = variant.offers.find(offer => offer.sellerId === sellerId)
  const { busy, message, submit } = useSubmission()
  return <form className="editor" aria-label={t('Edit offer for') + ' ' + variant.label} onSubmit={e => submit(e, async fields => {
    const terms = { priceMinor: Math.round(Number(fields.get('price')) * 100), stock: Number(fields.get('stock')) }
    if (existing) await request('seller/offers/' + existing.id, 'PUT', { terms, version: existing.version })
    else await request('seller/offers', 'POST', { terms, variantId: variant.id })
    refresh()
  }, 'Offer saved.')}>
    <label>{t('Price (TRY)')}<input type="number" name="price" min=".01" max="21474836.47" step=".01" required defaultValue={existing && existing.priceMinor / 100} /></label>
    <label>{t('Stock')}<input type="number" name="stock" min="0" max="2147483647" required defaultValue={existing?.onHand ?? existing?.stock} /></label>
    <button disabled={busy}>{t(existing ? 'Update offer' : 'Add offer')}</button><span role="status">{t(message)}</span>
  </form>
}
