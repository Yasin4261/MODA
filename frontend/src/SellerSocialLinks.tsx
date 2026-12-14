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
  confirmedOrders: number
  purchasedBoutiques: { sellerId: string; sellerName: string; confirmedOrders: number }[]
  createdAt: string
  revokedAt: string | null
}

type EligibleOffer = { id: string; slug: string; productName: string; variant: string; priceMinor: number; stock: number }

export function SellerSocialLinks({ language }: { language: Language }) {
  const t = useText()
  const [offers, setOffers] = useState<EligibleOffer[]>([])
  const [links, setLinks] = useState<ShareLink[]>([])
  const [created, setCreated] = useState<ShareLink | null>(null)
  const [offerId, setOfferId] = useState('')
  const [channel, setChannel] = useState<'instagram' | 'tiktok'>('instagram')
  const [loading, setLoading] = useState(true)
  const [busy, setBusy] = useState(false)
  const [message, setMessage] = useState('')
  const [revision, setRevision] = useState(0)
  const offeredById = useMemo(() => new Map(offers.map(offer => [offer.id, offer])), [offers])

  useEffect(() => {
    let current = true
    setLoading(true)
    setMessage('')
    Promise.all([
      request('seller/products?lang=' + language, 'GET').then(response => response.json()),
      request('seller/share-links', 'GET').then(response => response.json()),
    ]).then(([productResult, linkResult]: [{ items: Product[] }, { items: ShareLink[] }]) => {
      if (!current) return
      const eligible = productResult.items.flatMap(product => product.variants.flatMap(variant =>
        variant.offers.map(offer => ({
          id: offer.id, slug: product.slug, productName: product.name, variant: variant.label,
          priceMinor: offer.priceMinor, stock: offer.stock,
        }))))
      setOffers(eligible)
      setLinks(linkResult.items)
      setOfferId(value => eligible.some(offer => offer.id === value) ? value : eligible[0]?.id ?? '')
    }).catch(error => {
      if (current) setMessage(error instanceof ApiError ? 'Could not load social links.' : 'Could not load social links.')
    }).finally(() => { if (current) setLoading(false) })
    return () => { current = false }
  }, [language, revision])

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
      <p className="social-links-note">{t('Page loads are raw page-load events, not unique visitors. Orders are counted only after payment is captured and the order is confirmed. A conversion may include purchases from any boutique; the source boutique owns this report. The purchased-boutique breakdown counts seller orders in Checkout and does not indicate shipment or delivery. No buyer or order details are shown.')}</p>
      {loading ? <p>{t('Loading social links…')}</p> : links.length === 0 ? <p className="social-links-empty">{t('No share links yet.')}</p> :
        <ul className="social-link-list">{links.map(link => {
          const offer = offeredById.get(link.offerId)
          const denominator = link.productPageLoads
          const numerator = link.confirmedOrders
          const conversion = denominator > 0 ? (numerator / denominator * 100).toLocaleString(language === 'tr' ? 'tr-TR' : 'en-US', { maximumFractionDigits: 1 }) + '%' : '—'
          return <li className="social-link-card" key={link.id}>
            <div className="social-link-card-top"><span className={'channel-pill channel-pill--' + link.channel}>{link.channel === 'instagram' ? 'Instagram' : 'TikTok'}</span>
              <span className={link.revokedAt ? 'link-state link-state--revoked' : 'link-state'}>{t(link.revokedAt ? 'Revoked' : 'Active')}</span></div>
            <h4>{offer ? offer.productName + ' · ' + offer.variant : link.productSlug}</h4>
            <p className="social-link-slug">/products/{link.productSlug} · {t('Source boutique')}: {t('Your boutique')}</p>
            <div className="social-link-metrics">
              <div><span>{t('Product-page loads')}</span><strong>{link.productPageLoads}</strong><small>{t('Raw events; not unique visitors')}</small></div>
              <div><span>{t('Confirmed orders')}</span><strong>{numerator} <small>/ {denominator} {t('page loads')}</small></strong><small>{t('Captured and confirmed')}</small></div>
              <div><span>{t('Orders per page load')}</span><strong>{conversion}</strong><small>{t('Confirmed orders / product-page loads')}</small></div>
            </div>
            <p className="social-link-purchases"><strong>{t('Purchased boutiques')}</strong>{' '}
              {link.purchasedBoutiques.length === 0 ? t('No confirmed orders yet.') : link.purchasedBoutiques.map(boutique =>
                `${boutique.sellerName} · ${boutique.confirmedOrders}`).join(' · ')}
              <small>{t('Counts are Checkout seller-order aggregates, not shipment or delivery status.')}</small>
            </p>
            {!link.revokedAt && <button type="button" className="revoke-link" disabled={busy} onClick={() => void revoke(link)}>{t('Revoke link')}</button>}
          </li>
        })}</ul>}
    </section>
  </section>
}
