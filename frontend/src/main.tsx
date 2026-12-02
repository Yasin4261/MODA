import { useText, LanguageContext, type Language } from './language'
import { StrictMode, useEffect, useState } from 'react'
import { createRoot } from 'react-dom/client'
import { Account, OfferEditor, Publish } from './Management'
import { money, visitor, type Product, type Session } from './catalog'
import './styles.css'

const photography: Record<string, string> = {
  'canvas-tote': '/catalog/canvas-tote.jpg',
  'cotton-overshirt': '/catalog/cotton-overshirt.jpg',
  'everyday-sneakers': '/catalog/everyday-sneakers.jpg',
}

function OfferSummary({ product }: { product: Product }) {
  const t = useText()
  const offers = product.variants.flatMap(variant => variant.offers)
  const available = offers.filter(offer => offer.stock > 0)
  if (!available.length) return <p className="summary">{t(offers.length ? 'Out of stock' : 'No offers yet')}</p>
  const boutiques = new Set(available.map(offer => offer.sellerId)).size
  return <p className="summary"><strong>{t('From')} {money.format(Math.min(...available.map(o => o.priceMinor)) / 100)}</strong> · {boutiques} {t(boutiques === 1 ? 'boutique' : 'boutiques')}</p>
}

function Storefront({ language, select }: { language: Language; select: (value: Language) => void }) {
  const t = useText()
  const path = window.location.pathname.replace(/\/$/, '') || '/'
  const productSlug = path.match(/^\/products\/([a-z0-9-]+)\/?$/)?.[1]
  const admin = path === '/admin'
  const seller = path === '/seller'
  const signIn = path === '/sign-in'
  function updateSession(value: Session) {
    changeSession(value)
    if (signIn && value.role) window.location.assign(value.role === 'Admin' ? '/admin' : '/seller')
    if (!value.role && (admin || seller)) window.location.assign('/')
  }
  const [session, changeSession] = useState<Session>(visitor)
  const [query, setQuery] = useState('')
  const [size, setSize] = useState('')
  const [mine, setMine] = useState(true)
  const [revision, setRevision] = useState(0)
  const [products, setProducts] = useState<Product[]>([])
  const visibleProducts = seller && mine ? products.filter(p => p.variants.some(v => v.offers.some(o => o.sellerId === session.id))) : products
  const [status, setStatus] = useState<'loading' | 'ready' | 'error'>('loading')
  const refresh = () => setRevision(value => value + 1)

  useEffect(() => {
    const controller = new AbortController()
    fetch('/api/v1/session', { signal: controller.signal }).then(r => r.json()).then(changeSession).catch(() => {})
    return () => controller.abort()
  }, [])
  useEffect(() => {
    const controller = new AbortController()
    setStatus('loading')
    async function load() {
      try {
        const url = productSlug ? '/api/catalog/products/' + productSlug : '/api/v1/products?q=' + encodeURIComponent(query)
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
    void load()
    return () => controller.abort()
  }, [query, revision, productSlug])

  return <>
    <header><div className="brand-nav"><a className="wordmark" href="/">MODA</a><nav aria-label={t('Main navigation')}>
      <a aria-current={path === "/" ? "page" : undefined} href="/">{t('Catalog')}</a>
      {session.role === 'Admin' && <a href="/admin">{t('Admin')}</a>}
      {session.role === 'Seller' && <a href="/seller">{t('Seller')}</a>}
    </nav></div><div className="header-tools">
      {!signIn && (session.id ? <Account session={session} change={updateSession} /> : <a className="staff-link" href="/sign-in">{t('Staff sign in')} <span aria-hidden="true">↗</span></a>)}
      <div className="language-switch" role="group" aria-label={language === 'tr' ? 'Dil' : 'Language'}>
        {(['tr', 'en'] as const).map(code => <button key={code} lang={code} aria-label={code === 'tr' ? 'Türkçe' : 'English'} aria-pressed={language === code} onClick={() => select(code)}>{code.toUpperCase()}</button>)}
      </div>
    </div></header>
    <main className={signIn ? 'sign-in-page' : productSlug ? 'detail-page' : undefined}>
      <div className="catalog-heading"><div><h1>{productSlug && products[0] ? products[0].name : t(signIn ? 'Staff sign in' : admin ? 'Admin' : seller ? 'Seller offers' : productSlug ? products[0]?.name ?? 'Product' : 'Product catalog')}</h1>
        {path === '/' && <p className="page-description">{t('Compare prices and availability by size across boutiques.')}</p>}
        {signIn && !session.id && <p className="page-description">{t('Sign in with your boutique or admin account.')}</p>}
        </div>
        {!admin && !signIn && !productSlug && (!seller || session.role === 'Seller') && <div role="search" className="product-search">
          <span aria-hidden="true" className="search-icon" />
          <input aria-label={t('Search products')} placeholder={t('Search products')} type="search" value={query} onChange={e => setQuery(e.target.value)} />
        </div>}
      </div>
      {signIn ? <Account session={session} change={updateSession} expanded /> : admin ? (
        session.role === 'Admin' ? <Publish refresh={refresh} /> : <a href="/sign-in">{t('Sign in as an admin')}</a>
      ) : seller && session.role !== 'Seller' ? <a href="/sign-in">{t('Sign in as a seller')}</a> : <>
      {seller && <div className="choices">{['My offers', 'Find products'].map((label, i) => <button key={label} aria-pressed={mine === (i === 0)} onClick={() => setMine(i === 0)}>{t(label)}</button>)}</div>}
      {status === 'loading' && <p role="status">{t('Loading products…')}</p>}
      {status === 'error' && <div role="alert">{t('Catalog unavailable.')} <button onClick={refresh}>{t('Try again')}</button></div>}
      {status === 'ready' && (visibleProducts.length === 0 ? <p>{t('No matching products.')}</p> : <div className={seller ? "inventory" : "catalog"}>
        {visibleProducts.map(product => <article key={product.id} className="product">
          {!productSlug && !seller ? <a className="card-link" aria-label={product.name} href={'/products/' + product.slug}>
            {typeof photography[product.slug] === 'string' ? <img className="product-photo" src={photography[product.slug]} alt="" /> : <div className="photo-empty">{t('Photo unavailable')}</div>}
            <div className="product-details"><p className="category">{product.category}</p><h2>{product.name}</h2><OfferSummary product={product} /></div>
          </a> : <>
          {productSlug && typeof photography[product.slug] === 'string' && <img className="product-photo" src={photography[product.slug]} alt={product.name} />}
          <div className="product-details">
          <p className="category">{product.category}</p>{seller && <h2>{product.name}</h2>}
          {productSlug && <><OfferSummary product={product} /><fieldset><legend>{t('Size')}</legend>{product.variants.map(v => <button key={v.id} aria-pressed={(size || product.variants[0]?.id) === v.id} onClick={() => setSize(v.id)}>{v.label}</button>)}</fieldset></>}
          {product.variants.filter(v => productSlug ? v.id === (size || product.variants[0]?.id) : !mine || v.offers.some(o => o.sellerId === session.id)).map(variant => <section key={variant.id} aria-label={variant.label}>
            <h3>{variant.label}</h3>
            {variant.offers.length === 0 && <p>{t('No offers yet.')}</p>}
            {!seller && <ul>{variant.offers.map(offer => <li key={offer.id}>
              <span>{offer.seller}</span><strong>{money.format(offer.priceMinor / 100)}</strong>
              <small>{offer.stock ? offer.stock + ' ' + t('available') : t('Out of stock')}</small>
            </li>)}</ul>}
            {seller && session.role === 'Seller' && session.id && <OfferEditor key={session.id} sellerId={session.id} variant={variant} refresh={refresh} />}
          </section>)}
          </div></>}
        </article>)}
      </div>)}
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
