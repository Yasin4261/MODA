import { useEffect, useState } from 'react'
import { request } from './catalog'
import { useText, type Language } from './language'

type Favorite = { productId: string; slug: string; name: string }
type Page = { items: Favorite[]; nextCursor: string | null }

export function FavoriteButton({ productId }: { productId: string }) {
  const t = useText()
  const [saved, setSaved] = useState(false)
  const [ready, setReady] = useState(false)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState(false)
  const [revision, setRevision] = useState(0)

  useEffect(() => {
    const controller = new AbortController()
    setReady(false)
    setError(false)
    request('me/favorites/' + productId, 'GET', undefined, { signal: controller.signal })
      .then(response => response.json()).then((value: { saved: boolean }) => {
        if (!controller.signal.aborted) { setSaved(value.saved); setReady(true) }
      }).catch(() => { if (!controller.signal.aborted) setError(true) })
    return () => controller.abort()
  }, [productId, revision])

  async function toggle() {
    setBusy(true)
    setError(false)
    try {
      await request('me/favorites/' + productId, saved ? 'DELETE' : 'PUT')
      setSaved(!saved)
    } catch { setError(true) } finally { setBusy(false) }
  }

  return <div className="favorite-action">
    <button type="button" aria-pressed={saved} disabled={!ready || busy} onClick={() => void toggle()}>
      {t(saved ? 'Remove from favorites' : 'Add to favorites')}
    </button>
    {error && <p role="alert">{t('Favorites are unavailable. Please try again.')} <button type="button"
      onClick={() => setRevision(value => value + 1)}>{t('Retry')}</button></p>}
  </div>
}

export function FavoritesPage({ language }: { language: Language }) {
  const t = useText()
  const [items, setItems] = useState<Favorite[]>([])
  const [cursor, setCursor] = useState<string | null>(null)
  const [loading, setLoading] = useState(true)
  const [error, setError] = useState(false)
  const [revision, setRevision] = useState(0)

  useEffect(() => {
    const controller = new AbortController()
    setLoading(true)
    setError(false)
    request('me/favorites?lang=' + language, 'GET', undefined, { signal: controller.signal })
      .then(response => response.json()).then((page: Page) => {
        if (!controller.signal.aborted) { setItems(page.items); setCursor(page.nextCursor) }
      }).catch(() => { if (!controller.signal.aborted) setError(true) })
      .finally(() => { if (!controller.signal.aborted) setLoading(false) })
    return () => controller.abort()
  }, [language, revision])

  async function more() {
    if (!cursor || loading) return
    setLoading(true)
    setError(false)
    try {
      const page: Page = await (await request('me/favorites?lang=' + language + '&cursor=' + cursor, 'GET')).json()
      setItems(previous => [...previous, ...page.items])
      setCursor(page.nextCursor)
    } catch { setError(true) } finally { setLoading(false) }
  }

  async function remove(id: string) {
    setError(false)
    setLoading(true)
    try {
      await request('me/favorites/' + id, 'DELETE')
      setItems(previous => previous.filter(item => item.productId !== id))
    } catch { setError(true) } finally { setLoading(false) }
  }

  return <section className="favorites-page" aria-label={t('Favorites')}>
    {loading && <p role="status">{t('Loading…')}</p>}
    {error && <p role="alert">{t('Favorites are unavailable. Please try again.')} <button type="button"
      onClick={() => setRevision(value => value + 1)}>{t('Retry')}</button></p>}
    {!loading && !error && items.length === 0 && !cursor && <p>{t('No favorites yet.')}</p>}
    <ul>{items.map(item => <li key={item.productId}>
      <a href={'/products/' + item.slug}>{item.name}</a>
      <button type="button" disabled={loading} onClick={() => void remove(item.productId)}>{t('Remove from favorites')}</button>
    </li>)}</ul>
    {cursor && <button type="button" disabled={loading} onClick={() => void more()}>{t('Load more')}</button>}
  </section>
}
