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

function Storefront() {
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
  const [revision, setRevision] = useState(0)
  const [products, setProducts] = useState<Product[]>([])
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
    <header><a className="wordmark" href="/">MODA</a><nav aria-label="Main navigation">
      <a href="/">Catalog</a>
      {session.role === 'Admin' && <a href="/admin">Admin</a>}
      {session.role === 'Seller' && <a href="/seller">Seller</a>}
      {!signIn && (session.id ? <Account session={session} change={updateSession} /> : <a href="/sign-in">Staff sign in</a>)}
    </nav></header>
    <main className={productSlug ? 'detail-page' : undefined}>
      <div className="catalog-heading"><h1>{signIn ? 'Staff sign in' : admin ? 'Admin' : seller ? 'Seller offers' : productSlug ? products[0]?.name ?? 'Product' : 'Shop the marketplace'}</h1></div>
      {signIn ? <Account session={session} change={updateSession} expanded /> : admin ? (
        session.role === 'Admin' ? <Publish refresh={refresh} /> : <a href="/sign-in">Sign in as an admin</a>
      ) : seller && session.role !== 'Seller' ? <a href="/sign-in">Sign in as a seller</a> : <>
      {!productSlug && <label className="search">Search products<input type="search" value={query} onChange={e => setQuery(e.target.value)} /></label>}
      {status === 'loading' && <p role="status">Loading products…</p>}
      {status === 'error' && <div role="alert">Catalog unavailable. <button onClick={refresh}>Try again</button></div>}
      {status === 'ready' && (products.length === 0 ? <p>No matching products.</p> : <div className="catalog">
        {products.map(product => <article key={product.id} className="product">
          {photography[product.slug] && <a href={'/products/' + product.slug}><img className="product-photo" src={photography[product.slug]} alt={product.name} /></a>}
          <div className="product-details">
          <p className="category">{product.category}</p>{!productSlug && <h2><a href={'/products/' + product.slug}>{product.name}</a></h2>}
          {(productSlug || seller) && product.variants.map(variant => <section key={variant.id} aria-label={variant.label}>
            <h3>{variant.label}</h3>
            {variant.offers.length === 0 && <p>No offers yet.</p>}
            <ul>{variant.offers.map(offer => <li key={offer.id}>
              <span>{offer.seller}</span><strong>{money.format(offer.priceMinor / 100)}</strong>
              <small>{offer.stock ? offer.stock + ' available' : 'Out of stock'}</small>
            </li>)}</ul>
            {seller && session.role === 'Seller' && session.id && <OfferEditor key={session.id} sellerId={session.id} variant={variant} refresh={refresh} />}
          </section>)}
          </div>
        </article>)}
      </div>)}
      </>}
    </main>
  </>
}
createRoot(document.getElementById('root')!).render(<StrictMode><Storefront /></StrictMode>)
