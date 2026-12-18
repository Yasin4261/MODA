import { useEffect, useState, type FormEvent } from 'react'
import { hasAdminGrant, request, type Session } from './catalog'
import { useText } from './language'
import { readSafeReturnTo, safeProductReturnPath } from './socialLinks'

export const accountPages = {
  '/register': { title: 'Create a customer account', endpoint: 'auth/customers/register', button: 'Create account', success: 'Check your email to verify your account.' },
  '/register/boutique': { title: 'Apply as a boutique', endpoint: 'auth/sellers/register', button: 'Submit application', success: 'Verify your email. A MODA admin will review your boutique application.' },
  '/verify-email': { title: 'Verify your email', endpoint: 'auth/email/verify', button: 'Verify email', success: 'Email verified. You can now sign in.' },
  '/verify-email/resend': { title: 'Resend verification email', endpoint: 'auth/email/resend', button: 'Send verification link', success: 'If an eligible account exists, a verification link will be sent.' },
  '/recover': { title: 'Recover your account', endpoint: 'auth/password/forgot', button: 'Send reset link', success: 'If an eligible account exists, a reset link will be sent.' },
  '/reset-password': { title: 'Reset your password', endpoint: 'auth/password/reset', button: 'Reset password', success: 'Password reset. Sign in again with your new password.' },
} as const

export type AccountPath = keyof typeof accountPages

export function AccountLinks() {
  const t = useText()
  const returnTo = readSafeReturnTo(window.location.hash)
  const customerRegistration = returnTo ? '/register#returnTo=' + encodeURIComponent(returnTo) : '/register'
  return <nav className="account-links" aria-label={t('Account options')}>
    <a href={customerRegistration}>{t('Create a customer account')}</a>
    <a href="/register/boutique">{t('Apply as a boutique')}</a>
    <a href="/verify-email/resend">{t('Resend verification email')}</a>
    <a href="/recover">{t('Forgot password?')}</a>
  </nav>
}

export function AccountPage({ path }: { path: AccountPath }) {
  const t = useText()
  const page = accountPages[path]
  const registering = path === '/register' || path === '/register/boutique'
  const tokenForm = path === '/verify-email' || path === '/reset-password'
  const [params] = useState(() => new URLSearchParams(window.location.search))
  const returnTo = useState(() => readSafeReturnTo(window.location.hash))[0]
  const returnToFragment = returnTo ? '#returnTo=' + encodeURIComponent(returnTo) : ''
  const signInPath = '/sign-in' + returnToFragment
  const hasToken = Boolean(params.get('userId') && params.get('token'))
  const [status, setStatus] = useState<'idle' | 'submitting' | 'done'>('idle')
  const [message, setMessage] = useState('')

  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    const fields = Object.fromEntries(new FormData(event.currentTarget))
    setStatus('submitting')
    setMessage('')
    try {
      await request(page.endpoint, 'POST', fields)
      if (tokenForm) window.history.replaceState(null, '', path + returnToFragment)
      setStatus('done')
      setMessage(page.success)
    } catch (error) {
      setStatus('idle')
      setMessage(error instanceof Error ? error.message : 'Request failed.')
    }
  }

  return <section className="workspace">
    {tokenForm && !hasToken && <p>{t('Open the link from your email to continue.')}</p>}
    {status !== 'done' && (!tokenForm || hasToken) && <form onSubmit={submit}>
      {registering && <label>{t('Display name')}<input name="displayName" autoComplete="name" maxLength={120} required /></label>}
      {!tokenForm && <label>{t('Email')}<input name="email" type="email" autoComplete="email" required /></label>}
      {path === '/register/boutique' && <>
        <label>{t('Boutique name')}<input name="boutiqueName" autoComplete="organization" maxLength={120} required /></label>
        <label>{t('Boutique URL slug')}<input name="slug" pattern="[a-z0-9]+(-[a-z0-9]+)*" maxLength={80} required /></label>
        <label>{t('City')}<input name="city" autoComplete="address-level2" maxLength={120} /></label>
        <label>{t('Business description')}<textarea name="description" maxLength={1000} /></label>
        <label>{t('Contact phone')}<input name="contactPhone" type="tel" autoComplete="tel" maxLength={40} /></label>
      </>}
      {tokenForm && <>
        <input type="hidden" name="userId" value={params.get('userId') ?? ''} />
        <input type="hidden" name="token" value={params.get('token') ?? ''} />
      </>}
      {path === '/register' && returnTo && <input type="hidden" name="returnTo" value={safeProductReturnPath(returnTo) ?? ''} />}
      {(registering || path === '/reset-password') && <label>{t('New password')}
        <input name={registering ? 'password' : 'newPassword'} type="password" minLength={12} autoComplete="new-password" aria-describedby="password-requirements" required />
        <small id="password-requirements">{t('Use at least 12 characters, including uppercase and lowercase letters, a number, and a symbol.')}</small>
      </label>}
      <button disabled={status === 'submitting'}>{t(page.button)}</button>
    </form>}
    <p role="status">{t(message)}</p>
    {registering && status === 'done' && <p>{t('Open the verification link in your email and select Verify email before signing in. Check your spam folder or request another link if it does not arrive.')}</p>}
    {registering && status === 'done' && <a href="/verify-email/resend">{t('Resend verification email')}</a>}
    <a href={signInPath}>{t('Back to sign in')}</a>
  </section>
}

type Application = {
  id: string
  sellerId: string
  displayName: string
  email: string
  boutiqueName: string
  city: string | null
  description: string | null
  contactPhone: string | null
  status: 'Pending' | 'Approved' | 'Rejected' | 'Suspended'
}

export function BoutiqueApplications({ session }: { session: Session }) {
  const t = useText()
  const [applications, setApplications] = useState<Application[]>([])
  const [loading, setLoading] = useState(true)
  const [busy, setBusy] = useState(false)
  const [revision, setRevision] = useState(0)
  const [message, setMessage] = useState('')
  const canRead = hasAdminGrant(session, 'identity.sellers.read', 'global', '*') ||
    session.adminGrants?.some(grant => grant.capability === 'identity.sellers.read' && grant.scopeType === 'seller') === true
  useEffect(() => {
    if (!canRead) {
      setApplications([])
      setLoading(false)
      return
    }
    let current = true
    setLoading(true)
    request('admin/seller-applications', 'GET')
      .then(response => response.json())
      .then(({ items }: { items: Application[] }) => { if (current) setApplications(items) })
      .catch(() => { if (current) setMessage('Boutique applications could not be loaded.') })
      .finally(() => { if (current) setLoading(false) })
    return () => { current = false }
  }, [revision, canRead])

  async function decide(event: FormEvent<HTMLFormElement>, application: Application) {
    event.preventDefault()
    const fields = new FormData(event.currentTarget, (event.nativeEvent as SubmitEvent).submitter)
    const decision = fields.get('decision')
    const reason = String(fields.get('reason') ?? '').trim()
    if (!reason) {
      setMessage('Enter a reason before changing boutique access.')
      return
    }
    setBusy(true)
    setMessage('')
    try {
      if (decision === 'approve' || decision === 'reject')
        await request('admin/seller-applications/' + application.id + '/decisions', 'POST', { decision, reason })
      else
        await request('admin/sellers/' + application.sellerId + '/' + decision, 'POST', { reason })
      setMessage('Boutique status updated.')
      setRevision(value => value + 1)
    } catch (error) {
      setMessage(error instanceof Error ? error.message : 'Request failed.')
    } finally {
      setBusy(false)
    }
  }

  return <section className="workspace">
    <h2>{t('Boutique applications')}</h2>
    <p role="status">{t(loading ? 'Loading applications…' : message)}</p>
    {!loading && !message && applications.length === 0 && <p>{t('No boutique applications.')}</p>}
    <ul className="application-list">{applications.map(application => <li key={application.id}>
      <h3>{application.boutiqueName}</h3>
      <p>{t(application.status)} · {application.displayName} · {application.email}</p>
      {application.city && <p>{application.city}</p>}
      {application.description && <p>{application.description}</p>}
      {application.contactPhone && <p>{application.contactPhone}</p>}
      {(application.status === 'Pending' && hasAdminGrant(session, 'identity.sellers.decide', 'seller', application.sellerId) ||
        (application.status === 'Approved' || application.status === 'Suspended') && hasAdminGrant(session, 'identity.sellers.status', 'seller', application.sellerId)) &&
        <form onSubmit={event => void decide(event, application)}>
        <label>{t('Decision reason')}<input name="reason" maxLength={500} required /></label>
        {application.status === 'Pending' && hasAdminGrant(session, 'identity.sellers.decide', 'seller', application.sellerId) && <div className="choices">
          <button disabled={busy || loading} name="decision" value="approve">{t('Approve')}</button>
          <button disabled={busy || loading} name="decision" value="reject">{t('Reject')}</button>
        </div>}
        {application.status === 'Approved' && hasAdminGrant(session, 'identity.sellers.status', 'seller', application.sellerId) && <button disabled={busy || loading} name="decision" value="suspension">{t('Suspend boutique')}</button>}
        {application.status === 'Suspended' && hasAdminGrant(session, 'identity.sellers.status', 'seller', application.sellerId) && <button disabled={busy || loading} name="decision" value="reactivation">{t('Reactivate boutique')}</button>}
      </form>}
    </li>)}</ul>
  </section>
}
