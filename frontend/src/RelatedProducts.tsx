import { useEffect, useState } from 'react'
import { useText, type Language } from './language'
import type { ProductImage } from './catalog'

type RelatedProduct = { id: string; slug: string; name: string; category: string; image: ProductImage | null }

export function RelatedProducts({ productId, language }: { productId: string; language: Language }) {
  const t = useText()
  const [items, setItems] = useState<RelatedProduct[]>([])
  const [error, setError] = useState(false)
  const [revision, setRevision] = useState(0)

  useEffect(() => {
    const controller = new AbortController()
    setItems([])
    setError(false)
    fetch('/api/v1/products/' + productId + '/related?lang=' + language, { signal: controller.signal })
      .then(response => {
        if (!response.ok) throw new Error()
        return response.json()
      }).then((page: { items: RelatedProduct[] }) => {
        if (!controller.signal.aborted) setItems(page.items)
      }).catch(() => { if (!controller.signal.aborted) setError(true) })
    return () => controller.abort()
  }, [productId, language, revision])

  if (error) return <section className="related-products" aria-label={t('More in this category')}>
    <p role="status">{t('Related products are unavailable.')} <button type="button"
      onClick={() => setRevision(value => value + 1)}>{t('Retry')}</button></p>
  </section>
  if (!items.length) return null

  return <section className="related-products" aria-labelledby="related-products-title">
    <h2 id="related-products-title">{t('More in this category')}</h2>
    <ul>{items.map(item => <li key={item.id}>
      <a href={'/products/' + item.slug}>
        {item.image && <img src={item.image.url} alt="" loading="lazy" onError={event => { event.currentTarget.hidden = true }} />}
        <span>{item.name}</span>
      </a>
    </li>)}</ul>
  </section>
}
