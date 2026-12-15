import { useEffect, useMemo, useState, type FormEvent } from 'react'
import { ApiError, money, request, type Product } from './catalog'
import { useText, type Language } from './language'

type ShareLink = {
  id: string
  offerId: string
  variantId: string
  productSlug: string
  channel: 'instagram' | 'tiktok'
  code: string | null
  shareUrl: string | null
  productPageLoads: number
  categoryId: string | null
  categoryName: string | null
  successfulCartAdds: number
  quotesCreated: number
  paymentAttemptsStarted: number
  paymentAttemptsFailed: number
  paymentAttemptsCaptured: number
  confirmedOrders: number
  purchasedBoutiques: { sellerId: string; sellerName: string; confirmedOrders: number }[]
  purchasedBoutiquesHasMore: boolean
  purchasedBoutiquesOmitted: number
  fitVariants: { variantId: string; variantLabel: string; sizeSelections: number; measurementGuideOpens: number }[]
  fitVariantsHasMore: boolean
  fitVariantsOmitted: number
  createdAt: string
  revokedAt: string | null
}

type EligibleOffer = { id: string; slug: string; productName: string; variant: string; priceMinor: number; stock: number }

export function SellerSocialLinks({ language }: { language: Language }) {
  const t = useText()
  const [offers, setOffers] = useState<EligibleOffer[]>([])
  const [links, setLinks] = useState<ShareLink[]>([])
  const [pageCursors, setPageCursors] = useState<(string | null)[]>([null])
  const [nextCursor, setNextCursor] = useState<string | null>(null)
  const [created, setCreated] = useState<ShareLink | null>(null)
  const [offerId, setOfferId] = useState('')
  const [channel, setChannel] = useState<'instagram' | 'tiktok'>('instagram')
  const [loading, setLoading] = useState(true)
  const [busy, setBusy] = useState(false)
  const [message, setMessage] = useState('')
  const [revision, setRevision] = useState(0)
  const offeredById = useMemo(() => new Map(offers.map(offer => [offer.id, offer])), [offers])
  const currentCursor = pageCursors[pageCursors.length - 1]

  useEffect(() => {
    let current = true
    setLoading(true)
    setMessage('')
    const linksPath = 'seller/share-links' + (currentCursor ? '?cursor=' + encodeURIComponent(currentCursor) : '')
    Promise.all([
      request('seller/products?lang=' + language, 'GET').then(response => response.json()),
      request(linksPath, 'GET').then(response => response.json()),
    ]).then(([productResult, linkResult]: [{ items: Product[] }, { items: ShareLink[]; nextCursor?: string | null }]) => {
      if (!current) return
      const eligible = productResult.items.flatMap(product => product.variants.flatMap(variant =>
        variant.offers.map(offer => ({
          id: offer.id, slug: product.slug, productName: product.name, variant: variant.label,
          priceMinor: offer.priceMinor, stock: offer.stock,
        }))))
      setOffers(eligible)
      setLinks(linkResult.items)
      setNextCursor(linkResult.nextCursor ?? null)
      setOfferId(value => eligible.some(offer => offer.id === value) ? value : eligible[0]?.id ?? '')
    }).catch(error => {
      if (current) setMessage(error instanceof ApiError ? 'Could not load social links.' : 'Could not load social links.')
    }).finally(() => { if (current) setLoading(false) })
    return () => { current = false }
  }, [language, revision, currentCursor])

  async function create(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    if (!offerId) return
    setBusy(true)
    setMessage('')
    try {
      const response = await request('seller/share-links', 'POST', { offerId, channel })
      const result: ShareLink = await response.json()
      setCreated(result)
      setMessage('Share link created. Copy it now; the code is shown only once.')
      setPageCursors([null])
      setRevision(value => value + 1)
    } catch {
      setMessage('Could not create a link for this offer. Refresh your offers and try again.')
    } finally {
      setBusy(false)
    }
  }

  async function revoke(link: ShareLink) {
    setBusy(true)
    setMessage('')
    try {
      await request('seller/share-links/' + link.id + '/revoke', 'POST', {})
      if (created?.id === link.id) setCreated(null)
      setMessage('Share link revoked.')
      setRevision(value => value + 1)
    } catch {
      setMessage('Could not revoke this link. Refresh the report and try again.')
    } finally {
      setBusy(false)
    }
  }

  async function copyCreatedLink() {
    if (!created?.shareUrl) return
    try {
      await navigator.clipboard.writeText(new URL(created.shareUrl, window.location.origin).href)
      setMessage('Share link copied.')
    } catch {
      setMessage('Copy is unavailable here. Select and copy the visible link.')
    }
  }

  return <section className="social-links workspace" aria-labelledby="social-links-title">
    <header className="social-links-heading">
      <div>
        <p className="social-links-eyebrow">MODA · {t('Seller tools')}</p>
        <h2 id="social-links-title">{t('Social links')}</h2>
        <p>{t('Create a reusable product link for Instagram or TikTok. Shoppers can compare all active boutique offers.')}</p>
      </div>
      <div className="social-links-mark" aria-hidden="true"><span>↗</span><small>INSTAGRAM<br />TIKTOK</small></div>
    </header>

    <form className="social-link-create" onSubmit={event => void create(event)}>
      <label>{t('Active offer')}
        <select required value={offerId} onChange={event => setOfferId(event.target.value)} disabled={loading || busy || offers.length === 0}>
          {offers.length === 0 && <option value="">{t('No active offers available.')}</option>}
          {offers.map(offer => <option key={offer.id} value={offer.id}>
            {offer.productName} · {offer.variant} · {money.format(offer.priceMinor / 100)} · {offer.stock} {t('available')}
          </option>)}
        </select>
      </label>
      <label>{t('Channel')}
        <select value={channel} onChange={event => setChannel(event.target.value as 'instagram' | 'tiktok')} disabled={busy}>
          <option value="instagram">Instagram</option>
          <option value="tiktok">TikTok</option>
        </select>
      </label>
      <button type="submit" disabled={busy || loading || !offerId}>{t('Create share link')}</button>
    </form>
    <p className="social-links-message" role="status">{t(loading ? 'Loading social links…' : message)}</p>

    {created?.shareUrl && <section className="social-link-created" aria-labelledby="created-link-title">
      <div><span className="social-links-eyebrow">{t('READY TO SHARE')}</span><h3 id="created-link-title">{t('Your new share link')}</h3></div>
      <label className="visually-hidden" htmlFor="created-share-url">{t('Copyable share URL')}</label>
      <input id="created-share-url" className="share-url" value={new URL(created.shareUrl, window.location.origin).href} readOnly onFocus={event => event.currentTarget.select()} />
      <button type="button" onClick={() => void copyCreatedLink()}>{t('Copy link')}</button>
    </section>}

    <section className="social-link-report" aria-labelledby="social-links-report-title">
      <div className="social-link-report-heading"><div><span className="social-links-eyebrow">{t('PERFORMANCE')}</span><h3 id="social-links-report-title">{t('Link performance')}</h3></div>
        <button type="button" className="social-refresh" onClick={() => setRevision(value => value + 1)} disabled={busy || loading}>{t('Refresh')}</button></div>
      <p className="social-links-note">{t('Page loads and fit interactions are raw, replayable requests, not unique people or available-stock visits. No conversion rate uses page loads as a denominator. Cart, quote, and payment counts are successful Checkout transitions. Confirmed orders require captured payment and order confirmation. A purchase may come from any boutique; the source boutique owns this report. Purchased-boutique counts are Checkout seller-order aggregates, not shipping status. No buyer or order details are shown.')}</p>
      {loading ? <p>{t('Loading social links…')}</p> : links.length === 0 ? <p className="social-links-empty">{t('No share links yet.')}</p> :
        <ul className="social-link-list">{links.map(link => {
          const offer = offeredById.get(link.offerId)
          return <li className="social-link-card" key={link.id}>
            <div className="social-link-card-top"><span className={'channel-pill channel-pill--' + link.channel}>{link.channel === 'instagram' ? 'Instagram' : 'TikTok'}</span>
              <span className={link.revokedAt ? 'link-state link-state--revoked' : 'link-state'}>{t(link.revokedAt ? 'Revoked' : 'Active')}</span></div>
            <h4>{offer ? offer.productName + ' · ' + offer.variant : link.productSlug}</h4>
            <p className="social-link-slug">/products/{link.productSlug} · {t('Source boutique')}: {t('Your boutique')}</p>
            {link.categoryName && <p className="social-link-category" data-category-id={link.categoryId ?? ''}>{t('Catalog category')}: {link.categoryName}</p>}
            <div className="social-link-metrics">
              <div><span>{t('Raw page loads')}</span><strong>{link.productPageLoads}</strong><small>{t('Replayable; not unique or in-stock visits')}</small></div>
              <div><span>{t('Attributed cart additions')}</span><strong>{link.successfulCartAdds}</strong><small>{t('Successful first-touch capture')}</small></div>
              <div><span>{t('Quotes created')}</span><strong>{link.quotesCreated}</strong><small>{t('Checkout transitions; retries counted once')}</small></div>
              <div><span>{t('Payment attempts started')}</span><strong>{link.paymentAttemptsStarted}</strong><small>{t('Checkout transitions; retries counted once')}</small></div>
              <div><span>{t('Failed payment attempts')}</span><strong>{link.paymentAttemptsFailed}</strong><small>{t('Synthetic payment outcomes')}</small></div>
              <div><span>{t('Captured payment attempts')}</span><strong>{link.paymentAttemptsCaptured}</strong><small>{t('Order confirmation required separately')}</small></div>
              <div><span>{t('Confirmed paid orders')}</span><strong>{link.confirmedOrders}</strong><small>{t('Captured and confirmed')}</small></div>
            </div>
            {(link.fitVariants.length > 0 || link.fitVariantsHasMore) && <section className="social-fit-report" aria-label={t('Fit interactions by size')}>
              <h5>{t('Fit interactions by size')}</h5>
              <ul>{link.fitVariants.map(fit => <li key={fit.variantId}>
                <strong>{fit.variantLabel}</strong>
                <span>{t('Size selections')}: {fit.sizeSelections}</span>
                <span>{t('Measurement guide opens')}: {fit.measurementGuideOpens}</span>
              </li>)}</ul>
              <small>{t('Fit counts are raw, replayable requests; they are not unique shoppers.')}</small>
              {link.fitVariantsHasMore && <small>{t('Showing up to 50 fit rows; omitted variant rows')}: {link.fitVariantsOmitted}</small>}
            </section>}
            <p className="social-link-purchases"><strong>{t('Purchased boutiques')}</strong>{' '}
              {link.purchasedBoutiques.length === 0 ? t('No confirmed orders yet.') : link.purchasedBoutiques.map(boutique =>
                `${boutique.sellerName} · ${boutique.confirmedOrders}`).join(' · ')}
              <small>{t('Counts are Checkout seller-order aggregates, not shipment or delivery status.')}</small>
              {link.purchasedBoutiquesHasMore && <small>{t('Showing up to 100 purchased boutiques; omitted rows')}: {link.purchasedBoutiquesOmitted}</small>}
            </p>
            {!link.revokedAt && <button type="button" className="revoke-link" disabled={busy} onClick={() => void revoke(link)}>{t('Revoke link')}</button>}
          </li>
        })}</ul>}
      {!loading && (pageCursors.length > 1 || nextCursor) && <nav className="social-link-report-heading social-link-report-pagination" aria-label={t('Share link report pages')}>
        <button type="button" className="social-refresh" disabled={busy || pageCursors.length <= 1}
          onClick={() => setPageCursors(cursors => cursors.length > 1 ? cursors.slice(0, -1) : cursors)}>{t('Newer links')}</button>
        <span>{t('Link page')} {pageCursors.length}</span>
        <button type="button" className="social-refresh" disabled={busy || !nextCursor}
          onClick={() => nextCursor && setPageCursors(cursors => [...cursors, nextCursor])}>{t('Older links')}</button>
      </nav>}
    </section>
  </section>
}
