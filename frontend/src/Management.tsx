import { useState, type FormEvent } from 'react'
import { request, visitor, type Session, type Variant } from './catalog'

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
  const { busy, message, submit } = useSubmission()
  const [open, setOpen] = useState(expanded)
  if (session.id) return <form className="account" onSubmit={e => submit(e, async () => {
    await request('session', 'DELETE')
    change(visitor)
    setOpen(false)
  }, '')}>
    <span>{session.name}</span><button disabled={busy}>Sign out</button><span role="status">{message}</span>
  </form>
  if (!open) return <button onClick={() => setOpen(true)}>Staff sign in</button>
  return <form className="account" onSubmit={e => submit(e, async fields => {
    const response = await request('session', 'POST', Object.fromEntries(fields))
    change(await response.json())
  }, '')}>
    <label>Account<input name="account" autoComplete="username" required /></label>
    <label>Password<input name="password" type="password" autoComplete="current-password" required /></label>
    <button disabled={busy}>Sign in</button><span role="status">{message}</span>
  </form>
}

export function Publish({ refresh }: { refresh: () => void }) {
  const { busy, message, submit } = useSubmission()
  return <section className="workspace"><h2>Publish a product</h2>
    <form onSubmit={e => submit(e, async fields => {
      await request('admin/products', 'POST', {
        name: fields.get('name'), slug: fields.get('slug'), category: fields.get('category'),
        sizes: String(fields.get('sizes')).split(',').map(size => size.trim()),
      })
      refresh()
    }, 'Product published.')}>
      <label>Product name<input name="name" required maxLength={150} /></label>
      <label>URL slug<input name="slug" required pattern="[a-z0-9]+(-[a-z0-9]+)*" /></label>
      <label>Category<input name="category" required /></label>
      <label>Sizes, separated by commas<input name="sizes" required /></label>
      <button disabled={busy}>Publish</button>
    </form><p role="status">{message}</p>
  </section>
}

export function OfferEditor({ variant, sellerId, refresh }: { variant: Variant; sellerId: string; refresh: () => void }) {
  const existing = variant.offers.find(offer => offer.sellerId === sellerId)
  const { busy, message, submit } = useSubmission()
  return <form className="editor" aria-label={'Edit offer for ' + variant.label} onSubmit={e => submit(e, async fields => {
    const terms = { priceMinor: Math.round(Number(fields.get('price')) * 100), stock: Number(fields.get('stock')) }
    if (existing) await request('seller/offers/' + existing.id, 'PUT', { terms, version: existing.version })
    else await request('seller/offers', 'POST', { terms, variantId: variant.id })
    refresh()
  }, 'Offer saved.')}>
    <label>Price (TRY)<input type="number" name="price" min=".01" max="21474836.47" step=".01" required defaultValue={existing && existing.priceMinor / 100} /></label>
    <label>Stock<input type="number" name="stock" min="0" max="2147483647" required defaultValue={existing?.stock} /></label>
    <button disabled={busy}>{existing ? 'Update offer' : 'Add offer'}</button><span role="status">{message}</span>
  </form>
}
