import { StrictMode, useEffect, useState } from 'react'
import { createRoot } from 'react-dom/client'
import { Account, OfferEditor, Publish } from './Management'
import { money, visitor, type Product, type Session } from './catalog'
import './styles.css'

function Storefront() {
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
        const response = await fetch('/api/v1/products?q=' + encodeURIComponent(query), { signal: controller.signal })
        if (!response.ok) throw new Error()
        const data = await response.json()
        if (!controller.signal.aborted) { setProducts(data.items); setStatus('ready') }
      } catch {
        if (!controller.signal.aborted) setStatus('error')
      }
    }
    void load()
    return () => controller.abort()
  }, [query, revision])

  return <>
    <header><span className="wordmark">MODA</span><Account session={session} change={changeSession} /></header>
    <main><h1>Shop the marketplace</h1>
      {session.role === 'Admin' && <Publish refresh={refresh} />}
      <label className="search">Search products<input type="search" value={query} onChange={e => setQuery(e.target.value)} /></label>
      {status === 'loading' && <p role="status">Loading products…</p>}
      {status === 'error' && <div role="alert">Catalog unavailable. <button onClick={refresh}>Try again</button></div>}
      {status === 'ready' && (products.length === 0 ? <p>No matching products.</p> : <div className="catalog">
        {products.map(product => <article key={product.id}>
          <p className="category">{product.category}</p><h2>{product.name}</h2>
          {product.variants.map(variant => <section key={variant.id} aria-label={variant.label}>
            <h3>{variant.label}</h3>
            {variant.offers.length === 0 && <p>No offers yet.</p>}
            <ul>{variant.offers.map(offer => <li key={offer.id}>
              <span>{offer.seller}</span><strong>{money.format(offer.priceMinor / 100)}</strong>
              <small>{offer.stock ? offer.stock + ' available' : 'Out of stock'}</small>
            </li>)}</ul>
            {session.role === 'Seller' && session.id && <OfferEditor key={session.id} sellerId={session.id} variant={variant} refresh={refresh} />}
          </section>)}
        </article>)}
      </div>)}
    </main>
  </>
}
createRoot(document.getElementById('root')!).render(<StrictMode><Storefront /></StrictMode>)
