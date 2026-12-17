import { useText, LanguageContext, type Language } from './language'
import { StrictMode, useEffect, useRef, useState } from 'react'
import { createRoot } from 'react-dom/client'
import { Account, OfferEditor, Publish } from './Management'
import { AccountLinks, AccountPage, BoutiqueApplications, accountPages, type AccountPath } from './ManagedAccounts'
import { AdminAccess } from './AdminAccess'
import { AddToCart, CartPage, OrderPage, SellerOrders } from './Checkout'
import { ProductGallery } from './ProductGallery'
import { FavoriteButton, FavoritesPage } from './Favorites'
import { AdminReviews, ProductReviews } from './Reviews'
import { RelatedProducts } from './RelatedProducts'
import { CatalogFilters } from './CatalogFilterPanel'
import { catalogSizeOptions, filterCatalogProducts, readCatalogFilters, writeCatalogFilters, type CatalogFilterState } from './catalogFilters'
import { readCatalogSearch, writeCatalogSearch } from './catalogSearch'
import { SellerCatalogRequests } from './SellerCatalogRequests'
import { AdminCatalogRequests } from './AdminCatalogRequests'
import { AdminCustomers } from './AdminCustomers'
import { AdminMfaRecovery } from './AdminMfaRecovery'
import { AdminSettlementSimulation } from './AdminSettlementSimulation'
import { AdminPaymentExceptions } from './AdminPaymentExceptions'
import { AdminReturnsQueue } from './AdminReturnsQueue'
import { AdminOrderTimeline } from './AdminOrderTimeline'
import { SellerSocialLinks } from './SellerSocialLinks'
import { hasAdminCapability, hasGlobalAdminGrant, money, visitor, type Product, type ProductImage, type Session } from './catalog'
import { readCampaignCode, readSafeReturnTo, safeProductReturnPath } from './socialLinks'
import './styles.css'
import './product-detail.css'
import './offer-comparison.css'
import './social-links.css'

function ProductPhoto({ images, name }: { images: ProductImage[]; name: string }) {
  const t = useText()
  const image = images[0]
  const [failed, setFailed] = useState(false)
  useEffect(() => setFailed(false), [image?.id, image?.url])
  if (!image || failed) return <div className="photo-empty" role="img" aria-label={t('Photo unavailable')}>{t('Photo unavailable')}</div>
  return <img className="product-photo" src={image.url} alt={image.altText || name} onError={() => setFailed(true)} />
}

function OfferSummary({ product }: { product: Product }) {
  const t = useText()
  const offers = product.variants.flatMap(variant => variant.offers)
  const available = offers.filter(offer => offer.stock > 0)
  if (!available.length) return <p className="summary">{t(offers.length ? 'Out of stock' : 'No offers yet')}</p>
  const boutiques = new Set(available.map(offer => offer.sellerId)).size
  return <p className="summary"><strong>{t('From')} {money.format(Math.min(...available.map(o => o.priceMinor)) / 100)}</strong>
    <span className="summary-boutiques">{boutiques} {t(boutiques === 1 ? 'boutique' : 'boutiques')}</span></p>
}

function Storefront({ language, select }: { language: Language; select: (value: Language) => void }) {
  const t = useText()
  const path = window.location.pathname.replace(/\/$/, '') || '/'
  const productSlug = path.match(/^\/products\/([a-z0-9-]+)\/?$/)?.[1]
  const admin = path === '/admin'
  const seller = path === '/seller'
  const signIn = path === '/sign-in'
  const signInReturnTo = signIn ? readSafeReturnTo(window.location.hash) : null
  const campaignCode = productSlug ? readCampaignCode(window.location.hash) : null
  const accountPath = Object.hasOwn(accountPages, path) ? path as AccountPath : null
  const favorites = path === '/favorites'
  const cart = path === '/cart'
  const orderId = path.match(/^\/orders\/([0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12})$/i)?.[1]
  function updateSession(value: Session) {
    changeSession(value)
    if (signIn && value.role === 'Admin') window.location.assign('/admin')
    if (signIn && value.role === 'Seller') window.location.assign('/seller')
    if (signIn && value.role === 'Customer') window.location.assign(signInReturnTo ?? '/')
    if (!value.role && (admin || seller)) window.location.assign('/')
  }
  const [session, changeSession] = useState<Session>(visitor)
  const canBrowse = !admin && !signIn && !accountPath && !cart && !favorites && !orderId && (!seller || session.role === 'Seller')
  const [query, setQuery] = useState(() => path === '/' ? readCatalogSearch(window.location.search) : '')
  const [size, setSize] = useState(() => new URLSearchParams(window.location.search).get('variant') ?? '')
  const campaignLinkVariantId = useRef(new URLSearchParams(window.location.search).get('campaignVariant') ??
    new URLSearchParams(window.location.search).get('variant') ?? '')
  const [measurementGuideOpen, setMeasurementGuideOpen] = useState(false)
  const [catalogFilters, setCatalogFilters] = useState<CatalogFilterState>(() => readCatalogFilters(window.location.search))
  const [mine, setMine] = useState(true)
  const [requestProductsView, setRequestProductsView] = useState(false)
  const [sellerOrdersView, setSellerOrdersView] = useState(false)
  const [sellerSocialView, setSellerSocialView] = useState(false)
  const [revision, setRevision] = useState(0)
  const [products, setProducts] = useState<Product[]>([])
  const viewedCampaigns = useRef(new Set<string>())
  const visibleProducts = seller && mine ? products.filter(p => p.variants.some(v => v.offers.some(o => o.sellerId === session.id))) : products
  const displayedProducts = !seller && canBrowse && !productSlug
    ? filterCatalogProducts(visibleProducts, catalogFilters)
    : visibleProducts
  const [status, setStatus] = useState<'loading' | 'ready' | 'error'>('loading')
  const refresh = () => setRevision(value => value + 1)

  function applyCatalogFilters(filters: CatalogFilterState) {
    setCatalogFilters(filters)
    const url = new URL(window.location.href)
    url.search = writeCatalogFilters(url.search, filters)
    if (path === '/') url.search = writeCatalogSearch(url.search, query)
    if (url.href !== window.location.href) window.history.pushState({}, '', url)
  }

  function commitCatalogSearch(value: string) {
    const normalized = value.trim()
    setQuery(normalized)
    if (path !== '/') return
    const url = new URL(window.location.href)
    url.search = writeCatalogSearch(url.search, normalized)
    if (url.href !== window.location.href) window.history.pushState({}, '', url)
  }

  useEffect(() => {
    const syncFiltersFromUrl = () => {
      setCatalogFilters(readCatalogFilters(window.location.search))
      if (path === '/') setQuery(readCatalogSearch(window.location.search))
    }
    window.addEventListener('popstate', syncFiltersFromUrl)
    return () => window.removeEventListener('popstate', syncFiltersFromUrl)
  }, [path])

  useEffect(() => {
    const syncVariantFromUrl = () => setSize(new URLSearchParams(window.location.search).get('variant') ?? '')
    window.addEventListener('popstate', syncVariantFromUrl)
    return () => window.removeEventListener('popstate', syncVariantFromUrl)
  }, [])

  useEffect(() => {
    const controller = new AbortController()
    fetch('/api/v1/auth/session', { signal: controller.signal })
      .then(response => response.ok ? response.json() : visitor).then(changeSession).catch(() => {})
    return () => controller.abort()
  }, [])
  useEffect(() => {
    if (!canBrowse || (seller && requestProductsView)) return
    const controller = new AbortController()
    setStatus('loading')
    async function load() {
      try {
        const url = productSlug
          ? '/api/catalog/products/' + productSlug + '?lang=' + language
          : (seller ? '/api/v1/seller/products' : '/api/v1/products') + '?q=' + encodeURIComponent(query) + '&lang=' + language
        const response = await fetch(url, { signal: controller.signal })
        if (productSlug && response.status === 404) {
          if (!controller.signal.aborted) { setProducts([]); setStatus('ready') }
          return
        }
        if (!response.ok) throw new Error()
        const data = await response.json()
        if (!controller.signal.aborted) { setProducts(productSlug ? [data] : data.items); setStatus('ready') }
      } catch {
        if (!controller.signal.aborted) setStatus('error')
      }
    }
    const timer = window.setTimeout(() => void load(), query && !productSlug ? 250 : 0)
    return () => { window.clearTimeout(timer); controller.abort() }
  }, [query, revision, productSlug, language, seller, canBrowse, requestProductsView])

  const product = productSlug ? products[0] : undefined
  const selectedProductVariant = product?.variants.find(variant => variant.id === size) ?? product?.variants[0]

  function recordCampaignInteraction(kind: 'size-selection' | 'measurement-guide-open', selectedVariantId: string) {
    if (!productSlug || !campaignCode || !campaignLinkVariantId.current) return
    void fetch('/api/v1/share-links/interactions/' + kind, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json', 'X-Moda-Request': '1' },
      body: JSON.stringify({ code: campaignCode, slug: productSlug,
        linkVariantId: campaignLinkVariantId.current, selectedVariantId }),
    }).then(response => response.text()).catch(() => {})
  }

  useEffect(() => {
    if (!productSlug || !product || status !== 'ready' || !campaignCode || !campaignLinkVariantId.current ||
      !product.variants.some(variant => variant.id === campaignLinkVariantId.current)) return
    const viewKey = `${productSlug}:${campaignCode}`
    if (viewedCampaigns.current.has(viewKey)) return
    viewedCampaigns.current.add(viewKey)
    void fetch('/api/v1/share-links/views', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json', 'X-Moda-Request': '1' },
      body: JSON.stringify({ code: campaignCode, slug: productSlug, variantId: campaignLinkVariantId.current }),
    }).then(response => response.json()).catch(() => {})
  }, [productSlug, product, status, campaignCode])

  function selectProductVariant(variantId: string) {
    if (variantId !== selectedProductVariant?.id)
      recordCampaignInteraction('size-selection', variantId)
    setSize(variantId)
    setMeasurementGuideOpen(false)
    if (!productSlug) return
    const linkedVariant = campaignLinkVariantId.current
    const campaignTarget = campaignCode && linkedVariant && linkedVariant !== variantId
      ? `&campaignVariant=${linkedVariant}`
      : ''
    const safeCurrent = safeProductReturnPath(`/products/${productSlug}?variant=${variantId}${campaignTarget}${campaignCode ? `#campaign=${campaignCode}` : ''}`)
    if (safeCurrent) window.history.replaceState({}, '', safeCurrent)
  }

  const pageTitle = accountPath ? accountPages[accountPath].title : signIn ? 'Sign in' : admin ? 'Admin'
    : seller ? 'Seller offers' : favorites ? 'Favorites' : cart ? 'Cart' : orderId ? 'Order' : productSlug ? 'Product' : 'Product catalog'

  return <>
    <header><div className="brand-nav"><a className="wordmark" href="/">MODA</a><nav aria-label={t('Main navigation')}>
      <a aria-current={path === "/" ? "page" : undefined} href="/">{t('Catalog')}</a>
      {session.role === 'Admin' && <a href="/admin">{t('Admin')}</a>}
      {session.role === 'Seller' && <a href="/seller">{t('Seller')}</a>}
      {session.role === 'Customer' && <a aria-current={favorites ? 'page' : undefined} href="/favorites">{t('Favorites')}</a>}
      {session.role === 'Customer' && <a aria-current={cart ? 'page' : undefined} href="/cart">{t('Cart')}</a>}
    </nav></div><div className="header-tools">
      {!signIn && (session.id ? <Account session={session} change={updateSession} /> : <a className="staff-link" href="/sign-in">{t('Sign in')} <span aria-hidden="true">↗</span></a>)}
      <div className="language-switch" role="group" aria-label={language === 'tr' ? 'Dil' : 'Language'}>
        {(['tr', 'en'] as const).map(code => <button key={code} lang={code} aria-label={code === 'tr' ? 'Türkçe' : 'English'} aria-pressed={language === code} onClick={() => select(code)}>{code.toUpperCase()}</button>)}
      </div>
    </div></header>
    <main className={signIn || accountPath ? 'sign-in-page' : productSlug ? 'detail-page' : undefined}>
      <div className="catalog-heading"><div><h1>{productSlug && products[0] ? products[0].name : t(pageTitle)}</h1>
        {path === '/' && <p className="page-description">{t('Compare prices and availability by size across boutiques.')}</p>}
        {session.role === 'SellerApplicant' && <p role="status">{t(session.sellerStatus === 'Rejected' ? 'Your boutique application was declined.' : 'Your boutique application is pending review.')}</p>}
        </div>
        {canBrowse && !productSlug && <form role="search" className="product-search" onSubmit={event => {
          event.preventDefault()
          commitCatalogSearch(query)
        }}>
          <div className="search-field">
            <span aria-hidden="true" className="search-icon" />
            <input aria-label={t('Search products')} placeholder={t('Search products')} type="search" value={query}
              onChange={event => {
                const value = event.target.value
                if (!value) commitCatalogSearch('')
                else setQuery(value)
              }} />
          </div>
          <button type="submit">{t('Search')}</button>
        </form>}
      </div>
      {favorites ? (
        session.role === 'Customer' && session.id
          ? <FavoritesPage language={language} />
          : <a href="/sign-in">{t('Sign in as a customer')}</a>
      ) : cart || orderId ? (
        session.role === 'Customer' && session.id
          ? (orderId ? <OrderPage id={orderId} language={language} /> : <CartPage key={session.id} customerId={session.id} language={language} />)
          : <a href="/sign-in">{t('Sign in as a customer')}</a>
      ) : accountPath ? <AccountPage path={accountPath} /> : signIn ? <>
        <Account session={session} change={updateSession} expanded />
        {!session.id && <AccountLinks />}
      </> : admin ? (
        session.role === 'Admin' ? <>
          {(hasAdminCapability(session, 'catalog.products.read') || hasGlobalAdminGrant(session, 'catalog.products.create')) &&
            <Publish refresh={refresh} language={language} session={session} />}
          {hasGlobalAdminGrant(session, 'catalog.products.read') && <AdminCatalogRequests language={language} session={session} />}
          {hasAdminCapability(session, 'identity.sellers.read') && <BoutiqueApplications session={session} />}
          {(hasAdminCapability(session, 'identity.customers.read') || hasAdminCapability(session, 'identity.customers.status')) &&
            <AdminCustomers session={session} language={language} />}
          {hasAdminCapability(session, 'identity.mfa.recover') &&
            <AdminMfaRecovery session={session} language={language} />}
          {hasGlobalAdminGrant(session, 'payments.reconciliation.read') &&
            <AdminPaymentExceptions language={language} />}
          {hasGlobalAdminGrant(session, 'fulfillment.returns.read') &&
            <AdminReturnsQueue language={language} />}
          {hasGlobalAdminGrant(session, 'orders.timeline.read') && <AdminOrderTimeline session={session} />}
          {hasGlobalAdminGrant(session, 'payments.settlements.simulate') && <AdminSettlementSimulation />}
          {hasGlobalAdminGrant(session, 'engagement.reviews.moderate') && <AdminReviews />}
          <AdminAccess session={session} />
        </> : <a href="/sign-in">{t('Sign in as an admin')}</a>
      ) : seller && session.role !== 'Seller' ? <a href="/sign-in">{t('Sign in as a seller')}</a> : <>
      {seller && <div className="choices">{['My offers', 'Find products', 'Request catalog products', 'Orders and shipping', 'Social links'].map((label, i) => <button key={label}
        aria-pressed={i === 2 ? requestProductsView : i === 3 ? sellerOrdersView : i === 4 ? sellerSocialView : !requestProductsView && !sellerOrdersView && !sellerSocialView && mine === (i === 0)}
        onClick={() => {
          setRequestProductsView(i === 2)
          setSellerOrdersView(i === 3)
          setSellerSocialView(i === 4)
          if (i < 2) setMine(i === 0)
        }}>
        {t(label)}</button>)}</div>}
      {seller && requestProductsView && <SellerCatalogRequests language={language} />}
      {seller && sellerOrdersView && <SellerOrders />}
      {seller && sellerSocialView && <SellerSocialLinks language={language} />}
      {!requestProductsView && !sellerOrdersView && !sellerSocialView && <>
      {canBrowse && !productSlug && !seller && status === 'ready' && <CatalogFilters
        language={language}
        sizeOptions={catalogSizeOptions(visibleProducts, language)}
        filters={catalogFilters}
        resultCount={displayedProducts.length}
        onApply={applyCatalogFilters}
      />}
      {status === 'loading' && <p role="status">{t('Loading products…')}</p>}
      {status === 'error' && <div role="alert">{t('Catalog unavailable.')} <button onClick={refresh}>{t('Try again')}</button></div>}
      {status === 'ready' && (displayedProducts.length === 0 ? <p>{t(productSlug ? 'Product not found.' : 'No matching products.')}</p> : <div className={seller ? "inventory" : "catalog"}>
        {displayedProducts.map(product => {
          const selectedVariant = productSlug
            ? product.variants.find(variant => variant.id === size) ?? product.variants[0]
            : undefined
          const orderedOffers = selectedVariant
            ? [...selectedVariant.offers].sort((a, b) => {
              const availability = Number(b.stock > 0) - Number(a.stock > 0)
              return availability || a.priceMinor - b.priceMinor || a.seller.localeCompare(b.seller, language)
            })
            : []
          const availableOffers = orderedOffers.filter(offer => offer.stock > 0)
          const lowestAvailablePrice = availableOffers.length > 1
            ? Math.min(...availableOffers.map(offer => offer.priceMinor))
            : null
          return <article key={product.id} className="product">
          {!productSlug && !seller ? <a className="card-link" aria-label={product.name} href={'/products/' + product.slug}>
            <ProductPhoto images={product.images} name={product.name} />
            <div className="product-details"><p className="category">{product.category}</p><h2>{product.name}</h2><OfferSummary product={product} /></div>
          </a> : <>
          {productSlug && <ProductGallery images={product.images} name={product.name} />}
          <div className="product-details">
          <p className="category">{product.category}</p>{seller && <h2>{product.name}</h2>}
          {productSlug && <>
            {session.role === 'Customer' && <FavoriteButton key={product.id} productId={product.id} />}
            {(product.color || product.material || product.description || product.measurementMethod) && <section className="product-specifications" aria-label={t('Product details')}>
              <h3>{t('Product details')}</h3>
              <dl className="product-specifications-list">
                {product.color && <div><dt>{t('Color')}</dt><dd>{product.color}</dd></div>}
                {product.material && <div><dt>{t('Material')}</dt><dd>{product.material}</dd></div>}
              </dl>
              {product.description && <p className="product-description">{product.description}</p>}
              {product.measurementMethod && <p className="measurement-method"><strong>{t('How to measure')}:</strong> {product.measurementMethod}</p>}
            </section>}
            <fieldset className="product-size-selector">
              <legend>{t('Size')}</legend>
              <div className="product-size-options">
                {product.variants.map(variant => <label className="product-size-option" key={variant.id}>
                  <input
                    type="radio"
                    name={'product-size-' + product.id}
                    value={variant.id}
                    checked={selectedVariant?.id === variant.id}
                    onChange={() => selectProductVariant(variant.id)}
                  />
                  <span>{variant.label}</span>
                </label>)}
              </div>
            </fieldset>
            <h2 className="product-offers-title">{t('Boutique offers')}</h2>
          </>}
          {product.variants.filter(v => productSlug ? v.id === selectedVariant?.id : !mine || v.offers.some(o => o.sellerId === session.id)).map(variant => <section key={variant.id} aria-label={variant.label}>
            <h3>{variant.label}</h3>
            {productSlug && variant.measurements?.length ? <section className="variant-measurement-guide">
              <button type="button" aria-expanded={measurementGuideOpen} aria-controls={'size-guide-' + product.id}
                onClick={() => {
                  const opening = !measurementGuideOpen
                  setMeasurementGuideOpen(opening)
                  if (opening) recordCampaignInteraction('measurement-guide-open', variant.id)
                }}>{t(measurementGuideOpen ? 'Hide size guide' : 'Show size guide')}</button>
              <div id={'size-guide-' + product.id} className="variant-measurements-display" aria-label={t('Size measurements')} hidden={!measurementGuideOpen}>
                <h4>{t('Size measurements')}</h4>
                <dl>{variant.measurements.map(measurement => <div key={measurement.key}>
                  <dt>{language === 'tr' ? measurement.labelTr : measurement.labelEn}</dt>
                  <dd>{new Intl.NumberFormat(language === 'tr' ? 'tr-TR' : 'en-US', { maximumFractionDigits: 2 }).format(measurement.value)} {measurement.unit}</dd>
                </div>)}</dl>
              </div>
            </section> : null}
            {variant.offers.length === 0 && <p>{t('No offers yet.')}</p>}
            {productSlug && selectedVariant?.id === variant.id && orderedOffers.length > 0 && variant.offers.every(offer => offer.stock === 0) &&
              <p className="product-sold-out" role="status">{t('This size is sold out across boutiques.')}</p>}
            {productSlug && selectedVariant?.id === variant.id && variant.offers.length > 0 && <ul className="product-offer-comparison" aria-label={t('Boutique offers')}>
              {orderedOffers.map(offer => <li className="product-offer" key={offer.id}>
                <h4 className="product-offer-seller">{offer.seller}</h4>
                {lowestAvailablePrice !== null && offer.stock > 0 && offer.priceMinor === lowestAvailablePrice &&
                  <p className="offer-price-badge">{language === 'tr' ? 'En düşük ürün fiyatı' : 'Lowest item price'}</p>}
                <dl className="product-offer-details">
                  <div><dt>{t('Price')}</dt><dd><strong>{money.format(offer.priceMinor / 100)}</strong></dd></div>
                  <div><dt>{t('Stock')}</dt><dd><span className={offer.stock > 0 ? 'offer-stock' : 'offer-stock offer-stock--empty'}>
                    {offer.stock ? offer.stock + ' ' + t('available') : t('Out of stock')}
                  </span></dd></div>
                </dl>
                {session.role === 'Customer' && <AddToCart offer={offer} language={language} campaignCode={campaignCode ?? undefined} />}
                {productSlug && !session.id && <div className="offer-cart-action">
                  <a className="button-link" href={'/sign-in#returnTo=' + encodeURIComponent(safeProductReturnPath(window.location.pathname + window.location.search + window.location.hash) ?? '')}>
                    {t('Sign in as a customer')}
                  </a>
                  <a className="offer-register-link" href={'/register#returnTo=' + encodeURIComponent(safeProductReturnPath(window.location.pathname + window.location.search + window.location.hash) ?? '')}>
                    {t('Create a customer account')}
                  </a>
                </div>}
              </li>)}
            </ul>}
            {seller && session.role === 'Seller' && session.id && <OfferEditor key={session.id} sellerId={session.id} variant={variant} refresh={refresh} />}
          </section>)}
          </div></>}
        </article>})}
      </div>)}
      {!seller && productSlug && status === 'ready' && product && <>
        <ProductReviews key={'reviews-' + product.id} productId={product.id} />
        <RelatedProducts key={'related-' + product.id} productId={product.id} language={language} />
      </>}
      </>}
      </>}
    </main>
  </>
}
function App() {
  const [language, select] = useState<Language>(() => localStorage.getItem('moda.language') === 'en' ? 'en' : 'tr')
  useEffect(() => {
    document.documentElement.lang = language
    document.title = language === 'tr' ? 'MODA Pazaryeri' : 'MODA Marketplace'
    localStorage.setItem('moda.language', language)
  }, [language])
  return <LanguageContext.Provider value={language}><Storefront language={language} select={select} /></LanguageContext.Provider>
}

createRoot(document.getElementById('root')!).render(<StrictMode><App /></StrictMode>)
