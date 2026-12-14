import assert from 'node:assert/strict'
import { createHmac } from 'node:crypto'

const requestHeader = { 'X-Moda-Request': '1' }

function decodeBase32(value) {
  const alphabet = 'ABCDEFGHIJKLMNOPQRSTUVWXYZ234567'
  const bytes = []
  let buffer = 0
  let bits = 0
  for (const character of value.toUpperCase().replaceAll('=', '')) {
    const index = alphabet.indexOf(character)
    assert.notEqual(index, -1, 'MFA test secret must be Base32')
    buffer = (buffer << 5) | index
    bits += 5
    if (bits >= 8) {
      bits -= 8
      bytes.push((buffer >> bits) & 0xff)
      buffer &= (1 << bits) - 1
    }
  }
  return Buffer.from(bytes)
}

export function totp(secret, time = Date.now()) {
  const step = BigInt(Math.floor(time / 30_000))
  const message = Buffer.alloc(8)
  message.writeBigUInt64BE(step)
  const digest = createHmac('sha1', decodeBase32(secret)).update(message).digest()
  const offset = digest[digest.length - 1] & 0x0f
  const binary = ((digest[offset] & 0x7f) << 24) |
    ((digest[offset + 1] & 0xff) << 16) |
    ((digest[offset + 2] & 0xff) << 8) |
    (digest[offset + 3] & 0xff)
  return String(binary % 1_000_000).padStart(6, '0')
}

export function invalidTotp(secret, time = Date.now()) {
  const accepted = new Set([-60_000, -30_000, 0, 30_000, 60_000].map(offset => totp(secret, time + offset)))
  for (let value = 0; value < 1_000_000; value++) {
    const candidate = String(value).padStart(6, '0')
    if (!accepted.has(candidate)) return candidate
  }
  throw new Error('Could not generate an invalid test code')
}

async function nextTotpWindow() {
  const now = Date.now()
  await new Promise(resolve => setTimeout(resolve, Math.floor(now / 30_000 + 1) * 30_000 - now + 80))
}

async function verifyPageChallenge(page, secret, enrollment) {
  const path = enrollment ? '/api/v1/auth/mfa/enrollment' : '/api/v1/auth/mfa/challenge'
  const method = enrollment ? 'PUT' : 'POST'
  const input = page.getByLabel('Authentication or recovery code', { exact: true })
  for (let window = 0; window < 2; window++) {
    const now = Date.now()
    const candidateTimes = [now, (Math.floor(now / 30_000) + 1) * 30_000 + 100]
    for (const time of candidateTimes) {
      const responsePromise = page.waitForResponse(response => new URL(response.url()).pathname === path &&
        response.request().method() === method)
      await input.fill(totp(secret, time))
      await page.getByRole('button', { name: 'Verify', exact: true }).click()
      const response = await responsePromise
      if (response.ok()) return { code: totp(secret, time) }
      assert.equal(response.status(), 401, 'MFA proof')
    }
    if (window === 0) await nextTotpWindow()
  }
  assert.fail('No unused MFA time step was accepted')
}

async function verifyApiChallenge(api, secret, headers) {
  for (let window = 0; window < 2; window++) {
    const now = Date.now()
    const candidateTimes = [now, (Math.floor(now / 30_000) + 1) * 30_000 + 100]
    for (const time of candidateTimes) {
      const response = await api.post('/api/v1/auth/mfa/challenge', {
        headers: { ...requestHeader, ...headers }, data: { code: totp(secret, time) },
      })
      if (response.status() === 200) return response
      assert.equal(response.status(), 401, 'MFA proof')
    }
    if (window === 0) await nextTotpWindow()
  }
  assert.fail('No unused MFA time step was accepted')
}

export async function signInPage(page, account, password) {
  await page.addInitScript(() => localStorage.setItem('moda.language', 'en'))
  await page.goto('/sign-in', { waitUntil: 'domcontentloaded' })
  const language = page.getByRole('button', { name: 'English' })
  assert.equal(await language.getAttribute('aria-pressed'), 'true', 'sign-in helper uses the English UI locale')
  const path = account.includes('@') ? 'auth/login' : 'session'
  const loginResponse = page.waitForResponse(response => {
    const url = new URL(response.url())
    return response.request().method() === 'POST' &&
      (url.pathname === '/api/v1/auth/login' || url.pathname === '/api/v1/session')
  })
  await page.getByLabel('Account', { exact: true }).fill(account)
  await page.getByLabel('Password', { exact: true }).fill(password)
  await page.getByRole('button', { name: 'Sign in', exact: true }).click()
  const response = await loginResponse
  if (![202, 428].includes(response.status())) {
    assert.equal(response.status(), 200, path)
    await page.getByRole('button', { name: 'Sign out', exact: true }).waitFor()
    const session = await (await page.request.get('/api/v1/auth/session')).json()
    await waitForLanding(page, session)
    return null
  }

  await page.getByLabel('Authentication or recovery code', { exact: true }).waitFor()
  let secret = process.env.MODA_TEST_MFA_SECRET
  let recoveryCodes = []
  if (response.status() === 428) {
    secret = (await page.locator('.account code').first().textContent())?.trim()
  }
  assert.ok(secret, 'Set MODA_TEST_MFA_SECRET for pre-enrolled development fixtures')
  const { code: enrollmentCode } = await verifyPageChallenge(page, secret, response.status() === 428)

  if (response.status() === 428) {
    await page.getByText('Save these recovery codes in a safe place. Each code can be used once.', { exact: true }).waitFor()
    recoveryCodes = await page.locator('li code').allTextContents()
    await page.getByRole('button', { name: 'Continue', exact: true }).click()
  }
  await page.getByRole('button', { name: 'Sign out', exact: true }).waitFor()
  const session = await (await page.request.get('/api/v1/auth/session')).json()
  await waitForLanding(page, session)
  return { secret, enrollmentCode, recoveryCodes }
}

async function waitForLanding(page, session) {
  const target = session?.role === 'Admin' ? '/admin'
    : session?.role === 'Seller' ? '/seller'
    : session?.role === 'Customer' ? '/'
    : null
  if (target) {
    try {
      await page.waitForURL(url => url.pathname === target, { timeout: 15000 })
    } catch (error) {
      const actualPath = await page.evaluate(() => location.pathname).catch(() => '<unavailable>')
      throw new Error(`Sign-in did not reach ${target}; current path is ${actualPath}`, { cause: error })
    }
  }
}

export async function signInApi(api, account, password, headers = {}, configuredMfaSecret = process.env.MODA_TEST_MFA_SECRET) {
  const path = account.includes('@') ? 'auth/login' : 'session'
  const response = await api.post('/api/v1/' + path, {
    headers: { ...requestHeader, ...headers },
    data: account.includes('@') ? { email: account, password } : { account, password },
  })
  if (![202, 428].includes(response.status())) {
    assert.equal(response.status(), 200, path)
    return response
  }

  let secret = configuredMfaSecret
  if (response.status() === 428) {
    const enrollment = await api.post('/api/v1/auth/mfa/enrollment', { headers: { ...requestHeader, ...headers } })
    assert.equal(enrollment.status(), 200)
    secret = (await enrollment.json()).secret
  }
  assert.ok(secret, 'Set MODA_TEST_MFA_SECRET for pre-enrolled development fixtures')
  let verification
  if (response.status() === 428) {
    verification = await api.put('/api/v1/auth/mfa/enrollment', {
      headers: { ...requestHeader, ...headers }, data: { code: totp(secret) },
    })
  } else {
    verification = await verifyApiChallenge(api, secret, headers)
  }
  assert.equal(verification.status(), 200, 'MFA proof')
  return verification
}
