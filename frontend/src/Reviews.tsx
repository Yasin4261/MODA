import { useEffect, useState, type FormEvent } from 'react'
import { request } from './catalog'
import { useText } from './language'

type Review = {
  id: string; productId: string; rating: number; comment: string
  status: 'pending' | 'approved' | 'rejected'; version: number; createdAt: string
}
type PublicReview = { id: string; rating: number; comment: string; createdAt: string }
type Summary = { count: number; average: number; items: PublicReview[]; nextCursor: string | null }
type Queue = { items: Review[]; nextCursor: string | null }

export function ProductReviews({ productId }: { productId: string }) {
  const t = useText()
  const [page, setPage] = useState<Summary | null>(null)
  const [error, setError] = useState(false)
  const [revision, setRevision] = useState(0)
  const [busy, setBusy] = useState(false)
  useEffect(() => {
    const controller = new AbortController()
    setPage(null)
    setError(false)
    request('products/' + productId + '/reviews', 'GET', undefined, { signal: controller.signal })
      .then(response => response.json()).then(setPage)
      .catch(() => { if (!controller.signal.aborted) setError(true) })
    return () => controller.abort()
  }, [productId, revision])
  async function more() {
    if (!page?.nextCursor) return
    setBusy(true)
    setError(false)
    try {
      const next: Summary = await (await request('products/' + productId + '/reviews?cursor=' + page.nextCursor, 'GET')).json()
      setPage({ ...next, items: [...page.items, ...next.items] })
    } catch { setError(true) } finally { setBusy(false) }
  }
  return <section className="review-panel" aria-labelledby="product-reviews-title">
    <h2 id="product-reviews-title">{t('Verified reviews')}</h2>
    {!page && !error && <p role="status">{t('Loading…')}</p>}
    {error && <p role="alert">{t('Could not load reviews.')} <button type="button" onClick={() => setRevision(v => v + 1)}>{t('Retry')}</button></p>}
    {page && <>
      <p>{page.count ? `${page.average.toFixed(1)} / 5 · ${page.count} ${t('Reviews')}` : t('No verified reviews yet.')}</p>
      <ul>{page.items.map(review => <li key={review.id}><strong>{review.rating} / 5</strong><p>{review.comment}</p></li>)}</ul>
      {page.nextCursor && <button type="button" disabled={busy} onClick={() => void more()}>{t('Load more')}</button>}
    </>}
  </section>
}

export function OrderItemReview({ itemId, name }: { itemId: string; name: string }) {
  const t = useText()
  const [open, setOpen] = useState(false)
  const [review, setReview] = useState<Review | null>(null)
  const [loaded, setLoaded] = useState(false)
  const [rating, setRating] = useState(5)
  const [comment, setComment] = useState('')
  const [error, setError] = useState(false)
  const [busy, setBusy] = useState(false)
  const [revision, setRevision] = useState(0)
  useEffect(() => {
    if (!open) return
    const controller = new AbortController()
    setLoaded(false)
    setError(false)
    fetch('/api/v1/me/reviews/by-order-item/' + itemId, { signal: controller.signal })
      .then(async response => {
        if (response.status === 404) return null
        if (!response.ok) throw new Error()
        return await response.json() as Review
      }).then(value => {
        if (controller.signal.aborted) return
        setReview(value); setRating(value?.rating ?? 5); setComment(value?.comment ?? ''); setLoaded(true)
      }).catch(() => { if (!controller.signal.aborted) setError(true) })
    return () => controller.abort()
  }, [open, itemId, revision])
  async function save(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    setBusy(true); setError(false)
    try {
      const response = await request(review ? 'me/reviews/' + review.id : 'order-items/' + itemId + '/review',
        review ? 'PUT' : 'POST', { rating, comment: comment.trim(), ...(review ? { version: review.version } : {}) })
      setReview(await response.json())
    } catch { setError(true) } finally { setBusy(false) }
  }
  async function remove() {
    if (!review) return
    setBusy(true); setError(false)
    try {
      await request('me/reviews/' + review.id, 'DELETE')
      setReview(null); setComment(''); setRating(5)
    } catch { setError(true) } finally { setBusy(false) }
  }
  return <details className="review-editor" open={open} onToggle={event => setOpen(event.currentTarget.open)}>
    <summary>{t('Review product')} · {name}</summary>
    {open && <>
      {!loaded && !error && <p role="status">{t('Loading…')}</p>}
      {error && <p role="alert">{t('Could not save or load the review.')} <button type="button"
        onClick={() => setRevision(v => v + 1)}>{t('Retry')}</button></p>}
      {loaded && <form onSubmit={event => void save(event)}>
        {review && <p role="status">{t('Review status')}: {t(review.status)}</p>}
        <label>{t('Rating')} <select value={rating} onChange={event => setRating(Number(event.target.value))}>
          {[1, 2, 3, 4, 5].map(value => <option key={value} value={value}>{value} / 5</option>)}
        </select></label>
        <label>{t('Your review')} <textarea required maxLength={1000} value={comment}
          onChange={event => setComment(event.target.value)} /></label>
        <button disabled={busy || !comment.trim()}>{t('Save review')}</button>
        {review && <button type="button" disabled={busy} onClick={() => void remove()}>{t('Delete review')}</button>}
      </form>}
    </>}
  </details>
}

export function AdminReviews() {
  const t = useText()
  const [items, setItems] = useState<Review[]>([])
  const [cursor, setCursor] = useState<string | null>(null)
  const [loaded, setLoaded] = useState(false)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState(false)
  async function load(next?: string) {
    setBusy(true); setError(false)
    try {
      const page: Queue = await (await request('admin/reviews' + (next ? '?cursor=' + next : ''), 'GET')).json()
      setItems(previous => next ? [...previous, ...page.items] : page.items)
      setCursor(page.nextCursor); setLoaded(true)
    } catch { setError(true) } finally { setBusy(false) }
  }
  async function decide(review: Review, decision: 'approved' | 'rejected') {
    setBusy(true); setError(false)
    try {
      const response = await request('admin/reviews/' + review.id + '/decisions', 'POST', { decision, version: review.version })
      const updated: Review = await response.json()
      if (updated.id !== review.id || updated.status !== decision) throw new Error('Unexpected review response')
      setItems(previous => previous.filter(item => item.id !== review.id))
    } catch { setError(true) } finally { setBusy(false) }
  }
  return <section className="review-panel" aria-labelledby="moderation-title">
    <h2 id="moderation-title">{t('Review moderation')}</h2>
    <button type="button" disabled={busy} onClick={() => void load()}>{t('Load pending reviews')}</button>
    {error && <p role="alert">{t('Could not load or moderate reviews. Refresh and try again.')}</p>}
    {loaded && !items.length && <p role="status">{t('No pending reviews.')}</p>}
    <ul>{items.map(review => <li key={review.id}>
      <p><strong>{review.rating} / 5</strong> · {review.productId}</p><p>{review.comment}</p>
      <button type="button" disabled={busy} onClick={() => void decide(review, 'approved')}>{t('Approve review')}</button>
      <button type="button" disabled={busy} onClick={() => void decide(review, 'rejected')}>{t('Reject review')}</button>
    </li>)}</ul>
    {cursor && <button type="button" disabled={busy} onClick={() => void load(cursor)}>{t('Load more')}</button>}
  </section>
}
