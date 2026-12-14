import { useEffect, useState, type FormEvent } from 'react'
import { hasAdminGrant, request, type Session } from './catalog'
import './admin-mfa-recovery.css'

type Language = 'tr' | 'en'
type VerificationMethod = 'in_person_id_review' | 'on_file_phone_callback' | 'existing_account_records'
type RecoveryChallenge = { recoveryRequestId: string; expiresAt: string }
const caseReferencePattern = '(?!.*[0-9](?:[._\\x2d]?[0-9]){11})[A-Za-z0-9][A-Za-z0-9._\\x2d]{1,62}[A-Za-z0-9]'

const copy = {
  tr: {
    title: 'Yönetici MFA kurtarma',
    lead: 'Kayıp doğrulayıcıyı yalnızca destek vakası ve bağımsız kimlik kontrolü tamamlandıktan sonra sıfırlayın.',
    target: 'Hedef hesap kimliği', case: 'Destek vaka referansı', reason: 'Kurtarma gerekçesi',
    method: 'Tamamlanan bağımsız kimlik kontrolü',
    methods: {
      in_person_id_review: 'Önceden belirlenmiş yüz yüze kimlik incelemesi',
      on_file_phone_callback: 'Hesapta önceden kayıtlı telefona geri arama',
      existing_account_records: 'Olay öncesinden var olan hesap veya işletme kayıtlarını karşılaştırma',
    },
    evidence: 'Opaque kanıt referansı', send: 'E-posta kodu gönder', sending: 'Gönderiliyor…',
    audit: 'Vaka, gerekçe, kontrol yöntemi ve kanıt referansı Identity denetim kaydına yazılır. Kimlik belgesi yüklemeyin veya ayrıntılarını buraya girmeyin. Tek kullanımlık e-posta kodu denetim kaydına eklenmez.',
    scopeMissing: 'Bu hesap için identity.mfa.recover kapsamınız yok. Yalnızca tam hesap kapsamına sahip olduğunuz hesaplar için işlem yapabilirsiniz.',
    scopeReady: 'Bu hedef hesap için kurtarma yetkiniz var.',
    challengeSent: 'Kod hedefin doğrulanmış e-posta adresine gönderildi. Kod 10 dakika geçerlidir ve en fazla 5 deneme hakkı vardır.',
    challengeExpires: 'Kodun son kullanma zamanı', expired: 'Kodun süresi doldu. Aynı vaka ve kanıt bilgileriyle yeni kod isteyebilirsiniz.',
    code: 'E-postadaki tek kullanımlık kod', complete: 'MFA sıfırlamasını tamamla', completing: 'Tamamlanıyor…',
    codeHelp: 'Kodu yalnızca bu alana girin. Vaka notlarına veya başka bir yere kaydetmeyin.',
    completed: 'MFA sıfırlandı. Önceki oturumlar, bekleyen doğrulama istekleri ve kurtarma kodları iptal edildi; sonraki yönetici veya butik girişi yeni doğrulayıcı kurulumu isteyecek. Hesap sahibine bildirim gönderildi.',
    completedNoNotice: 'MFA sıfırlandı ve eski oturumlar ile kodlar iptal edildi; sonraki girişte yeni doğrulayıcı kurulumu gerekir. Hesap sahibine e-posta bildirimi gönderilemedi. Bu vakayı destek ekibiyle takip edin.',
    startFailed: 'Kurtarma kodu gönderilemedi. Hedef kimliği, vaka bilgilerini, bağımsız kontrol referansını ve yetki kapsamınızı doğrulayın.',
    completeFailed: 'İşlem tamamlanamadı. Kod süresi dolmuş veya yanlış olabilir; istek, vaka ve hedef kimliğini kontrol edin. Sonucun belirsiz olduğu bir bağlantı hatasında yeniden başlatmadan önce denetim kaydını kontrol edin.',
    waiting: 'Önce geçerli bir kurtarma kodu isteyin.',
    retryNote: 'Kod beş yanlış denemeden sonra kapanır. Süresi dolan veya kapanan bir istek için yeni kod isteyin.',
    requestAgain: 'Yeni kod iste',
  },
  en: {
    title: 'Admin MFA recovery',
    lead: 'Reset a lost authenticator only after completing the support case and an independent identity check.',
    target: 'Target account ID', case: 'Support case reference', reason: 'Recovery reason',
    method: 'Independent identity check completed',
    methods: {
      in_person_id_review: 'Pre-established in-person ID review',
      on_file_phone_callback: 'Callback to the phone number already on file',
      existing_account_records: 'Compare account or business records established before the incident',
    },
    evidence: 'Opaque evidence reference', send: 'Send email code', sending: 'Sending…',
    audit: 'The case, reason, verification method, and evidence reference are recorded in the Identity audit. Do not upload or enter identity document details here. The one-time email code is never added to the audit.',
    scopeMissing: 'You do not have the identity.mfa.recover grant for this exact account. You can act only on accounts in your scope.',
    scopeReady: 'You have recovery permission for this target account.',
    challengeSent: 'A code was sent to the target’s confirmed email address. It expires in 10 minutes and allows at most 5 attempts.',
    challengeExpires: 'Code expires at', expired: 'The code expired. You can request a new code with the same case and evidence details.',
    code: 'One-time code from the email', complete: 'Complete MFA reset', completing: 'Completing…',
    codeHelp: 'Enter the code here only. Do not save it in case notes or elsewhere.',
    completed: 'MFA was reset. Previous sessions, pending challenges, and recovery codes were revoked; the next Admin or Seller sign-in will require fresh authenticator enrollment. The account owner was notified.',
    completedNoNotice: 'MFA was reset and previous sessions and codes were revoked; the next sign-in requires fresh authenticator enrollment. The account owner email notice could not be delivered. Follow up through the support case.',
    startFailed: 'The recovery code could not be sent. Check the target ID, case details, independent verification reference, and your grant scope.',
    completeFailed: 'The reset could not be completed. The code may be wrong or expired; check the request, case, and target ID. If a connection failure leaves the result unclear, review the audit before restarting.',
    waiting: 'Request a valid recovery code first.',
    retryNote: 'A code is closed after five incorrect attempts. Request a new code after the challenge expires or closes.',
    requestAgain: 'Request a new code',
  },
} as const

export function AdminMfaRecovery({ session, language = 'tr' }: { session: Session; language?: Language }) {
  const t = copy[language]
  const [targetId, setTargetId] = useState('')
  const [caseReference, setCaseReference] = useState('')
  const [reason, setReason] = useState('')
  const [method, setMethod] = useState<VerificationMethod | ''>('')
  const [evidenceReference, setEvidenceReference] = useState('')
  const [challenge, setChallenge] = useState<RecoveryChallenge | null>(null)
  const [code, setCode] = useState('')
  const [busy, setBusy] = useState<'start' | 'complete' | null>(null)
  const [message, setMessage] = useState('')
  const [error, setError] = useState('')
  const [clock, setClock] = useState(Date.now())

  useEffect(() => {
    if (!challenge) return
    const timer = window.setInterval(() => setClock(Date.now()), 15_000)
    return () => window.clearInterval(timer)
  }, [challenge])

  const normalizedTarget = targetId.trim()
  const hasScope = normalizedTarget.length > 0 && hasAdminGrant(
    session, 'identity.mfa.recover', 'account', normalizedTarget,
  )
  const challengeExpired = challenge !== null && Date.parse(challenge.expiresAt) <= clock
  const mayStart = challenge === null || challengeExpired
  const expiryLabel = challenge
    ? new Intl.DateTimeFormat(language === 'tr' ? 'tr-TR' : 'en-US', { dateStyle: 'medium', timeStyle: 'short' })
      .format(new Date(challenge.expiresAt))
    : ''

  async function startRecovery(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    setError('')
    setMessage('')
    if (!hasScope) { setError(t.scopeMissing); return }
    setBusy('start')
    try {
      const response = await request(`admin/accounts/${encodeURIComponent(normalizedTarget)}/mfa-recovery`, 'POST', {
        caseReference: caseReference.trim(), reason: reason.trim(),
        verificationMethod: method, verificationReference: evidenceReference.trim(),
      })
      const result = await response.json() as RecoveryChallenge
      if (!result.recoveryRequestId || !result.expiresAt) throw new Error('Missing challenge details')
      setChallenge(result)
      setCode('')
      setMessage(t.challengeSent)
    } catch {
      setError(t.startFailed)
    } finally { setBusy(null) }
  }

  async function completeRecovery(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    setError('')
    setMessage('')
    if (!challenge || !hasScope) { setError(challenge ? t.scopeMissing : t.waiting); return }
    setBusy('complete')
    try {
      const response = await request(
        `admin/accounts/${encodeURIComponent(normalizedTarget)}/mfa-recovery/${challenge.recoveryRequestId}/complete`,
        'POST', { caseReference: caseReference.trim(), code: code.trim() },
      )
      const result = response.status === 202 ? await response.json() as { resetCompleted?: boolean; ownerNotified?: boolean } : null
      setChallenge(null)
      setCode('')
      setMessage(result?.ownerNotified === false ? t.completedNoNotice : t.completed)
    } catch {
      setError(t.completeFailed)
    } finally { setBusy(null) }
  }

  return <section className="admin-mfa-recovery" aria-labelledby="admin-mfa-recovery-title">
    <div className="admin-mfa-recovery-heading">
      <span className="admin-mfa-recovery-eyebrow">MODA · IDENTITY SUPPORT</span>
      <h2 id="admin-mfa-recovery-title">{t.title}</h2>
      <p>{t.lead}</p>
    </div>
    <p className="admin-mfa-recovery-audit">{t.audit}</p>
    {message && <p className="admin-mfa-recovery-success" role="status">{message}</p>}
    {error && <p className="admin-mfa-recovery-error" role="alert">{error}</p>}

    <form className="admin-mfa-recovery-form" onSubmit={startRecovery}>
      <label>{t.target}
        <input required maxLength={450} autoComplete="off" spellCheck={false} value={targetId}
          disabled={challenge !== null && !challengeExpired}
          onChange={event => { setTargetId(event.target.value); setError(''); setMessage('') }} />
      </label>
      {normalizedTarget && <p className={hasScope ? 'admin-mfa-recovery-scope-ok' : 'admin-mfa-recovery-scope-error'} role={hasScope ? 'status' : 'alert'}>
        {hasScope ? t.scopeReady : t.scopeMissing}
      </p>}
      <div className="admin-mfa-recovery-grid">
        <label>{t.case}
          <input required minLength={3} maxLength={64} pattern={caseReferencePattern} value={caseReference}
            disabled={challenge !== null && !challengeExpired}
            onChange={event => setCaseReference(event.target.value)} />
        </label>
        <label>{t.reason}
          <input required minLength={8} maxLength={200} value={reason}
            disabled={challenge !== null && !challengeExpired}
            onChange={event => setReason(event.target.value)} />
        </label>
        <label>{t.method}
          <select required value={method} disabled={challenge !== null && !challengeExpired}
            onChange={event => setMethod(event.target.value as VerificationMethod | '')}>
            <option value="">{language === 'tr' ? 'Kontrol yöntemini seçin' : 'Select the verification method'}</option>
            {(Object.keys(t.methods) as VerificationMethod[]).map(value => <option key={value} value={value}>{t.methods[value]}</option>)}
          </select>
        </label>
        <label>{t.evidence}
          <input required minLength={1} maxLength={96} pattern="[A-Za-z0-9][A-Za-z0-9._:/-]*" value={evidenceReference}
            disabled={challenge !== null && !challengeExpired}
            onChange={event => setEvidenceReference(event.target.value)} />
        </label>
      </div>
      <button type="submit" disabled={busy !== null || !mayStart || !hasScope}>
        {busy === 'start' ? t.sending : challenge && !challengeExpired ? t.send : challengeExpired ? t.requestAgain : t.send}
      </button>
    </form>

    {challenge && <form className="admin-mfa-recovery-code-form" onSubmit={completeRecovery}>
      <div className="admin-mfa-recovery-code-heading">
        <h3>{t.code}</h3>
        <p>{t.challengeExpires}: <time dateTime={challenge.expiresAt}>{expiryLabel}</time></p>
      </div>
      {challengeExpired && <p className="admin-mfa-recovery-expired" role="status">{t.expired}</p>}
      <label>{t.code}
        <input required minLength={40} maxLength={64} pattern="[A-Za-z0-9_-]{40,64}" inputMode="text"
          autoComplete="one-time-code" autoCapitalize="off" spellCheck={false} value={code}
          onChange={event => setCode(event.target.value)} disabled={challengeExpired || busy !== null} />
      </label>
      <p className="admin-mfa-recovery-note">{t.codeHelp} {t.retryNote}</p>
      <button type="submit" disabled={busy !== null || challengeExpired || code.trim().length < 40 || !hasScope}>
        {busy === 'complete' ? t.completing : t.complete}
      </button>
    </form>}
  </section>
}
