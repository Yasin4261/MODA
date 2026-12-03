import assert from 'node:assert/strict'
import { chromium } from 'playwright'

const baseURL = 'http://storefront'
const slug = process.env.MODA_TEST_SLUG
assert.ok(slug && /^[a-z0-9-]+$/.test(slug), 'Set MODA_TEST_SLUG to a unique run identifier')
const accountRun = slug + '-' + Date.now().toString(36)
const headers = { 'X-Moda-Request': '1' }
const password = 'Local-fixture-password-1!'
const newPassword = 'Local-fixture-password-2!'
const browser = await chromium.launch()

async function post(request, path, data, expected) {
  const response = await request.post('/api/v1/' + path, { headers, data })
  assert.equal(response.status(), expected, path)
  return response
}

async function signIn(page, account, secret) {
  await page.goto('/sign-in')
  await page.getByLabel('Account', { exact: true }).fill(account)
  await page.getByLabel('Password', { exact: true }).fill(secret)
  await page.getByRole('button', { name: 'Sign in', exact: true }).click()
  await page.getByRole('button', { name: 'Sign out', exact: true }).waitFor()
}

async function newAccountPage() {
  const page = await browser.newPage({ baseURL, viewport: { width: 390, height: 844 } })
  await page.goto('/sign-in')
  await page.getByRole('button', { name: 'English' }).click()
  return page
}

async function checkEmail(page, email, path) {
  for (let attempt = 0; attempt < 15; attempt++) {
    const response = await fetch('http://mailpit:8025/api/v1/message/latest')
    if (response.ok) {
      const { To, Text } = await response.json()
      const link = Text?.match(/https?:\/\/[^\s<>]+/)?.[0]
      if (To?.some(recipient => recipient.Address === email) && link) {
        const url = new URL(link)
        if (url.pathname === path) {
          await page.goto(url.pathname + url.search)
          return
        }
      }
    }
    await new Promise(resolve => setTimeout(resolve, 500))
  }
  assert.fail('No test email delivered for ' + path)
}

async function verifyEmail(page, email) {
  await checkEmail(page, email, '/verify-email')
  await page.getByRole('button', { name: 'Verify email', exact: true }).click()
  await page.getByText('Email verified. You can now sign in.').waitFor()
}

try {
  const customer = await newAccountPage()
  const customerEmail = 'customer-' + accountRun + '@example.test'
  await customer.getByRole('link', { name: 'Create a customer account' }).click()
  await customer.getByLabel('Display name').fill('Customer Fixture')
  await customer.getByLabel('Email', { exact: true }).fill(customerEmail)
  await customer.getByLabel('New password').fill(password)
  await customer.getByRole('button', { name: 'Create account' }).click()
  await customer.getByText('Check your email to verify your account.').waitFor()
  await post(customer.request, 'auth/login', { email: customerEmail, password }, 401)
  await verifyEmail(customer, customerEmail)
  await signIn(customer, customerEmail, password)
  assert.equal((await (await customer.request.get('/api/v1/auth/session')).json()).role, 'Customer')
  assert.equal((await customer.request.get('/api/v1/admin/seller-applications')).status(), 403)

  const recovery = await newAccountPage()
  await recovery.getByRole('link', { name: 'Forgot password?' }).click()
  await recovery.getByLabel('Email', { exact: true }).fill(customerEmail)
  await recovery.getByRole('button', { name: 'Send reset link' }).click()
  await recovery.getByText('If an eligible account exists, a reset link will be sent.').waitFor()
  await checkEmail(recovery, customerEmail, '/reset-password')
  await recovery.getByLabel('New password').fill(newPassword)
  await recovery.getByRole('button', { name: 'Reset password', exact: true }).click()
  await recovery.getByText('Password reset. Sign in again with your new password.').waitFor()
  assert.equal((await (await customer.request.get('/api/v1/auth/session')).json()).role, null)
  await post(recovery.request, 'auth/login', { email: customerEmail, password }, 401)
  await signIn(recovery, customerEmail, newPassword)
  await recovery.getByRole('button', { name: 'Sign out', exact: true }).click()
  await recovery.getByRole('link', { name: 'Sign in', exact: true }).waitFor()

  const applicant = await newAccountPage()
  const sellerSlug = 'boutique-' + accountRun
  const sellerEmail = sellerSlug + '@example.test'
  const boutiqueName = 'Boutique Fixture ' + accountRun
  await applicant.getByRole('link', { name: 'Apply as a boutique' }).click()
  await applicant.getByLabel('Display name').fill('Boutique Owner')
  await applicant.getByLabel('Email', { exact: true }).fill(sellerEmail)
  await applicant.getByLabel('Boutique name').fill(boutiqueName)
  await applicant.getByLabel('Boutique URL slug').fill(sellerSlug)
  await applicant.getByLabel('New password').fill(password)
  await applicant.getByRole('button', { name: 'Submit application' }).click()
  await applicant.getByText('Verify your email. A MODA admin will review your boutique application.').waitFor()
  await verifyEmail(applicant, sellerEmail)
  await signIn(applicant, sellerEmail, password)
  await applicant.getByText('Your boutique application is pending review.').waitFor()
  const product = await (await applicant.request.get('/api/catalog/products/' + slug)).json()
  const variantId = product.variants.find(variant => variant.label === 'M').id
  const terms = { priceMinor: 92000, stock: 1 }
  await post(applicant.request, 'seller/offers', { variantId, terms }, 403)

  const admin = await newAccountPage()
  await signIn(admin, 'admin', process.env.MODA_ADMIN_PASSWORD || 'admin-local')
  const application = admin.getByRole('listitem').filter({ has: admin.getByRole('heading', { name: boutiqueName }) })
  await application.getByRole('button', { name: 'Approve', exact: true }).click()
  await application.getByText(/^Approved ·/).waitFor()
  const seller = await newAccountPage()
  await signIn(seller, sellerEmail, password)
  const session = await (await seller.request.get('/api/v1/auth/session')).json()
  assert.equal(session.role, 'Seller')
  assert.equal(session.name, boutiqueName)
  await post(seller.request, 'seller/offers', { variantId, terms }, 200)
  const readOffers = async () => {
    const response = await customer.request.get('/api/catalog/products/' + slug)
    assert.equal(response.status(), 200)
    return (await response.json()).variants.find(variant => variant.id === variantId).offers
  }
  assert.ok((await readOffers()).some(offer => offer.sellerId === session.sellerId))
  await application.getByLabel('Decision reason').fill('Local verification of seller suspension')
  await application.getByRole('button', { name: 'Suspend boutique' }).click()
  await application.getByText(/^Suspended ·/).waitFor()
  assert.equal((await (await seller.request.get('/api/v1/auth/session')).json()).role, null)
  assert.ok((await readOffers()).every(offer => offer.sellerId !== session.sellerId))
  await post(seller.request, 'seller/offers', { variantId, terms }, 401)

  console.log('Verified account registration, email, recovery, boutique approval and suspension:', slug)
} finally {
  await browser.close()
}
