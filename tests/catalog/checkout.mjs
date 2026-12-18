import assert from 'node:assert/strict'
import { randomUUID } from 'node:crypto'
import { chromium } from 'playwright'
import { signInPage } from './mfa.mjs'

const baseURL = 'http://storefront'
const slug = process.env.MODA_TEST_SLUG
assert.ok(slug && /^[a-z0-9-]+$/.test(slug), 'Set MODA_TEST_SLUG to the product and two-offer fixture from journey.mjs')
const runId = slug + '-' + Date.now().toString(36) + '-' + randomUUID().slice(0, 8)
const headers = { 'X-Moda-Request': '1' }
const password = 'Local-checkout-password-1!'
const browser = await chromium.launch({ args: ['--disable-dev-shm-usage'] })
let contentionStockCleanup

async function newEnglishPage() {
  const page = await browser.newPage({ baseURL, viewport: { width: 390, height: 844 } })
  await page.goto('/sign-in')
  await page.getByRole('button', { name: 'English', exact: true }).click()
  return page
}

async function signIn(page, account, secret) {
  await signInPage(page, account, secret)
}

async function followMailpitLink(page, email, path) {
  for (let attempt = 0; attempt < 20; attempt++) {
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

async function createCustomer(label) {
  const page = await newEnglishPage()
  const email = `checkout-${label}-${runId}@example.test`
  await page.getByRole('link', { name: 'Create a customer account', exact: true }).click()
  await page.getByLabel('Display name').fill('Checkout Fixture ' + label)
  await page.getByLabel('Email', { exact: true }).fill(email)
  await page.getByLabel('New password').fill(password)
  await page.getByRole('button', { name: 'Create account', exact: true }).click()
  await page.getByText('Check your email to verify your account.').waitFor()
  await followMailpitLink(page, email, '/verify-email')
  await page.getByRole('button', { name: 'Verify email', exact: true }).click()
  await page.getByText('Email verified. You can now sign in.').waitFor()
  await signIn(page, email, password)
  const session = await (await page.request.get('/api/v1/auth/session', { headers })).json()
  assert.equal(session.role, 'Customer')
  return page
}

async function readProduct(page) {
  const response = await page.request.get('/api/catalog/products/' + slug + '?lang=en', { headers })
  assert.equal(response.status(), 200)
  return response.json()
}

function fixtureOffers(product) {
  const variant = product.variants.find(item => item.label === 'M')
  assert.ok(variant, 'journey.mjs must publish the M variant')
  const deniz = variant.offers.find(offer => offer.sellerId === 'deniz')
  const kiyi = variant.offers.find(offer => offer.sellerId === 'kiyi')
  assert.ok(deniz && kiyi, 'journey.mjs must create both deniz and kiyi M offers')
  assert.ok(deniz.stock > 0 && kiyi.stock > 0, 'Both fixture offers need sellable stock')
  return { variant, deniz, kiyi }
}

async function addOfferFromPage(page, sellerName, offerId) {
  const sellerId = sellerName === 'Atelier Deniz' ? 'deniz' : 'kiyi'
  await page.goto('/products/' + slug + '?seller=' + sellerId)
  await page.getByRole('radio', { name: 'M', exact: true }).click()
  const region = page.getByRole('region', { name: 'M', exact: true })
  const offerRow = region.locator('.product-offer').filter({ hasText: sellerName })
  const responsePromise = page.waitForResponse(response =>
    response.url().includes('/api/v1/cart/items/' + offerId) && response.request().method() === 'PUT',
  { timeout: 15000 })
  await offerRow.getByRole('button', { name: 'Add to cart', exact: true }).click()
  const response = await responsePromise
  assert.equal(response.status(), 200, 'adding an offer returns the updated cart')
  await offerRow.getByText('Added to cart.', { exact: true }).waitFor({ timeout: 10000 })
  return getCart(page)
}

async function getCart(page) {
  const response = await page.request.get('/api/v1/cart?lang=en', { headers })
  assert.equal(response.status(), 200)
  const cart = await response.json()
  assert.ok(cart.id)
  assert.ok(Number.isInteger(cart.version))
  assert.ok(Array.isArray(cart.lines))
  return cart
}

async function requestQuote(page) {
  const responsePromise = page.waitForResponse(response =>
    response.url().includes('/api/v1/checkout/quote') && response.request().method() === 'POST',
  { timeout: 15000 })
  await page.getByRole('button', { name: 'Review quote', exact: true }).click()
  const response = await responsePromise
  assert.equal(response.status(), 200)
  await page.getByRole('heading', { name: 'Checkout quote', exact: true }).waitFor({ timeout: 10000 })
  const quote = await page.evaluate(() => {
    const entry = Object.entries(sessionStorage).find(([key]) => key.startsWith('moda.checkout.'))
    return entry ? JSON.parse(entry[1]).quote : null
  })
  assert.ok(quote?.quoteId, 'the UI saved the returned quote')
  return quote
}

async function createAddressFromCart(page) {
  await page.getByRole('button', { name: 'Add address', exact: true }).click()
  await page.getByLabel('Recipient name').fill('Checkout Buyer')
  await page.getByLabel('Phone number').fill('+905551112233')
  await page.getByLabel('City').fill('İstanbul')
  await page.getByLabel('District').fill('Kadıköy')
  await page.getByLabel('Neighborhood').fill('Moda')
  await page.getByLabel('Postal code').fill('34710')
  await page.getByLabel('Street address').fill('Test Sokak 12')
  await page.getByLabel('Apartment, floor, or unit').fill('Daire 3')
  await page.getByLabel('Delivery instructions').fill('Sentetik test adresi')
  const responsePromise = page.waitForResponse(response =>
    response.url().includes('/api/v1/customer/addresses') && response.request().method() === 'POST',
  { timeout: 15000 })
  await page.getByRole('button', { name: 'Save address', exact: true }).click()
  const response = await responsePromise
  assert.equal(response.status(), 201, 'the customer saves an owned delivery address')
  const saved = await response.json()
  return saved.id
}

async function submitQuote(page) {
  const requestPromise = page.waitForRequest(request =>
    request.url().includes('/api/v1/orders') && request.method() === 'POST',
  { timeout: 15000 })
  const responsePromise = page.waitForResponse(response =>
    response.url().includes('/api/v1/orders') && response.request().method() === 'POST',
  { timeout: 15000 })
  const navigationPromise = page.waitForURL(/\/orders\/[0-9a-f-]+$/i, { timeout: 15000 })
  await page.getByRole('button', { name: 'Reserve stock', exact: true }).click()
  const [request, response] = await Promise.all([requestPromise, responsePromise])
  assert.equal(response.status(), 202, 'first order submission is accepted for reservation')
  await navigationPromise
  const orderId = new URL(page.url()).pathname.split('/').pop()
  assert.ok(orderId)
  if (contentionStockCleanup) contentionStockCleanup.orders.push({ page, orderId })
  const idempotencyKey = request.headers()['idempotency-key']
  assert.ok(idempotencyKey, 'order submission sends an Idempotency-Key')
  return { orderId, quoteRequest: request.postDataJSON(), idempotencyKey }
}

async function readOrder(page, orderId) {
  const response = await page.request.get('/api/v1/orders/' + orderId, { headers })
  assert.equal(response.status(), 200)
  return response.json()
}

async function waitForOrderStatus(page, orderId, wanted, timeoutMs = 10000) {
  const deadline = Date.now() + timeoutMs
  let last
  while (Date.now() < deadline) {
    last = await readOrder(page, orderId)
    if (wanted.includes(last.status)) return last
    await new Promise(resolve => setTimeout(resolve, 200))
  }
  assert.fail(`Order ${orderId} did not reach ${wanted.join(' or ')}; last status was ${last?.status}`)
}

try {
  if (process.env.MODA_TELEMETRY_WORKER_PROBE === '1') {
    const customer = await createCustomer('telemetry')
    const product = await readProduct(customer)
    const offer = product.variants.find(variant => variant.label === 'M')?.offers
      .find(candidate => candidate.sellerId === 'deniz')
    assert.ok(offer && offer.stock > 0, 'synthetic telemetry offer is available')
    await customer.goto('/products/' + slug)
    await customer.getByRole('radio', { name: 'M', exact: true }).click()
    await addOfferFromPage(customer, 'Atelier Deniz', offer.id)
    await customer.getByRole('link', { name: 'Cart', exact: true }).click()
    await customer.getByRole('heading', { name: 'Cart', exact: true }).waitFor()
    await createAddressFromCart(customer)
    await requestQuote(customer)
    const { orderId } = await submitQuote(customer)
    await waitForOrderStatus(customer, orderId, ['awaiting_payment'], 30000)
    console.log('TELEMETRY_ORDER_ID=' + orderId)
  } else {
  const customer = await createCustomer('buyer-a')
  const otherCustomer = await createCustomer('buyer-b')
  const product = await readProduct(customer)
  const { deniz, kiyi } = fixtureOffers(product)
  const largeVariant = product.variants.find(variant => variant.label === 'L')
  const largeDenizOffer = largeVariant?.offers.find(offer => offer.sellerId === 'deniz')
  assert.ok(largeDenizOffer, 'journey.mjs must create one L offer for the sold-out storefront check')

  const seller = await newEnglishPage()
  await signIn(seller, 'deniz', process.env.MODA_DENIZ_PASSWORD || 'deniz-local')
  const sellerLargeOffer = (await readProduct(seller)).variants.find(variant => variant.label === 'L')?.offers.find(offer => offer.id === largeDenizOffer.id)
  assert.ok(sellerLargeOffer, 'the owning seller can read the L offer')
  const resetLargeStock = sellerLargeOffer.onHand ?? sellerLargeOffer.stock
  assert.ok(resetLargeStock > 0, 'the L offer starts with sellable stock')
  const largeOutOfStock = await seller.request.put('/api/v1/seller/offers/' + sellerLargeOffer.id, {
    headers,
    data: { terms: { priceMinor: sellerLargeOffer.priceMinor, stock: 0 }, version: sellerLargeOffer.version },
  })
  assert.equal(largeOutOfStock.status(), 204, 'the owning seller can mark its L offer sold out')
  try {
    await customer.goto('/products/' + slug)
    const largeRadio = customer.getByRole('radio', { name: 'L', exact: true })
    await largeRadio.focus()
    await customer.keyboard.press('Space')
    assert.equal(await largeRadio.isChecked(), true, 'the authenticated customer can select a size by keyboard')
    const largeRegion = customer.getByRole('region', { name: 'L', exact: true })
    await largeRegion.getByRole('status').filter({ hasText: 'Out of stock' }).waitFor()
    const disabledAddButton = largeRegion.getByRole('button', { name: 'Add to cart', exact: true })
    assert.equal(await disabledAddButton.count(), 1)
    assert.equal(await disabledAddButton.isDisabled(), true, 'a signed-in customer cannot add an out-of-stock offer')
  } finally {
    const currentLargeOffer = (await readProduct(seller)).variants.find(variant => variant.label === 'L')?.offers.find(offer => offer.id === sellerLargeOffer.id)
    assert.ok(currentLargeOffer)
    const restore = await seller.request.put('/api/v1/seller/offers/' + currentLargeOffer.id, {
      headers,
      data: { terms: { priceMinor: currentLargeOffer.priceMinor, stock: resetLargeStock }, version: currentLargeOffer.version },
    })
    assert.equal(restore.status(), 204, 'restore the L offer stock after the sold-out check')
  }

  await customer.goto('/products/' + slug)
  const mediumRadio = customer.getByRole('radio', { name: 'M', exact: true })
  await mediumRadio.click()
  assert.equal(await mediumRadio.isChecked(), true, 'M is selected before adding M offers')
  await customer.getByRole('heading', { name: 'M', exact: true }).waitFor()
  const afterFirstAdd = await addOfferFromPage(customer, 'Atelier Deniz', deniz.id)
  const afterSecondAdd = await addOfferFromPage(customer, 'Kıyı Studio', kiyi.id)
  assert.ok(afterSecondAdd.version > afterFirstAdd.version)
  assert.deepEqual(afterSecondAdd.lines.map(line => line.sellerId).sort(), ['deniz', 'kiyi'])

  await customer.getByRole('link', { name: 'Cart', exact: true }).click()
  await customer.getByRole('heading', { name: 'Cart', exact: true }).waitFor()
  const initialCart = await getCart(customer)
  assert.deepEqual(initialCart.lines.map(line => line.offerId).sort(), [deniz.id, kiyi.id].sort())

  const denizLine = customer.locator('.cart-group').filter({ hasText: 'Atelier Deniz' }).getByRole('listitem')
  await denizLine.getByLabel('Quantity').fill('2')
  const updatePromise = customer.waitForResponse(response =>
    response.url().includes('/api/v1/cart/items/' + deniz.id) && response.request().method() === 'PUT',
  { timeout: 15000 })
  await denizLine.getByRole('button', { name: 'Update quantity', exact: true }).click()
  const updatedResponse = await updatePromise
  assert.equal(updatedResponse.status(), 200, 'cart quantity update returns the updated cart')
  const updatedCart = await getCart(customer)
  assert.ok(updatedCart.version > initialCart.version)
  assert.equal(updatedCart.lines.find(line => line.offerId === deniz.id).quantity, 2)

  const kiyiLine = customer.locator('.cart-group').filter({ hasText: 'Kıyı Studio' }).getByRole('listitem')
  const deletePromise = customer.waitForResponse(response =>
    response.url().includes('/api/v1/cart/items/' + kiyi.id) && response.request().method() === 'DELETE',
  { timeout: 15000 })
  await kiyiLine.getByRole('button', { name: 'Remove', exact: true }).click()
  const deletedResponse = await deletePromise
  assert.equal(deletedResponse.status(), 200, 'cart item deletion returns the updated cart')
  const deletedCart = await getCart(customer)
  assert.ok(deletedCart.version > updatedCart.version)
  assert.deepEqual(deletedCart.lines.map(line => line.offerId), [deniz.id])

  await customer.goto('/products/' + slug)
  await customer.getByRole('radio', { name: 'M', exact: true }).click()
  await addOfferFromPage(customer, 'Kıyı Studio', kiyi.id)
  await customer.getByRole('link', { name: 'Cart', exact: true }).click()
  const readyCart = await getCart(customer)
  assert.equal(readyCart.lines.length, 2)
  assert.equal(readyCart.lines.find(line => line.offerId === deniz.id).quantity, 2)
  assert.equal(readyCart.lines.find(line => line.offerId === kiyi.id).quantity, 1)

  const deliveryAddressId = await createAddressFromCart(customer)
  const addressList = await customer.request.get('/api/v1/customer/addresses', { headers })
  assert.equal(addressList.status(), 200)
  const ownAddresses = (await addressList.json()).items
  assert.ok(ownAddresses.some(address => address.id === deliveryAddressId))
  const otherAddresses = await otherCustomer.request.get('/api/v1/customer/addresses', { headers })
  assert.equal(otherAddresses.status(), 200)
  assert.equal((await otherAddresses.json()).items.some(address => address.id === deliveryAddressId), false,
    'customer address reads are owner-scoped')
  const otherAddressQuote = await otherCustomer.request.post('/api/v1/checkout/quote', {
    headers: { ...headers, 'Idempotency-Key': randomUUID() }, data: { cartVersion: 0, addressId: deliveryAddressId },
  })
  assert.ok([404, 409].includes(otherAddressQuote.status()), 'checkout rejects an address owned by another customer')
  const otherAddressResponse = await otherCustomer.request.post('/api/v1/customer/addresses', { headers, data: {
    recipient: 'Checkout Fixture buyer-b', phone: '+905551112244', countryCode: 'TR',
    city: 'İzmir', district: 'Konak', neighborhood: 'Alsancak', postalCode: '35220',
    addressLine1: 'Test Cadde 8', addressLine2: 'Kat 2', deliveryInstructions: 'Başka sentetik fixture',
  } })
  assert.equal(otherAddressResponse.status(), 201)
  const otherAddressId = (await otherAddressResponse.json()).id

  const staleAddressQuote = await requestQuote(customer)
  assert.equal(staleAddressQuote.deliveryAddress.neighborhood, 'Moda')
  assert.equal(staleAddressQuote.sellerGroups.length, 2)
  assert.ok(staleAddressQuote.sellerGroups.every(group => group.deliveryFeeMinor === 6000))
  assert.equal(staleAddressQuote.deliverySubtotalMinor, 12000)
  assert.equal(staleAddressQuote.payableTotalMinor, staleAddressQuote.merchandiseSubtotalMinor + 12000)
  assert.equal(await customer.getByText('Development test fee', { exact: true }).count(), 3,
    'both boutique fee rows and the delivery total are explicitly marked as a Development test fixture')
  for (const width of [320, 768, 1440]) {
    await customer.setViewportSize({ width, height: 900 })
    const addressPanelFits = await customer.locator('.delivery-address-book').evaluate(element => element.scrollWidth <= element.clientWidth)
    assert.equal(addressPanelFits, true, `delivery address editor fits a ${width}px viewport`)
  }
  await customer.setViewportSize({ width: 390, height: 844 })
  const addressVersion = ownAddresses.find(address => address.id === deliveryAddressId).version
  const changedAddressResponse = await customer.request.put('/api/v1/customer/addresses/' + deliveryAddressId, {
    headers, data: {
      recipient: 'Checkout Buyer', phone: '+905551112233', countryCode: 'TR', city: 'İstanbul',
      district: 'Kadıköy', neighborhood: 'Moda', postalCode: '34710', addressLine1: 'New Test Sokak 15',
      addressLine2: 'Daire 3', deliveryInstructions: 'Sentetik test adresi', expectedVersion: addressVersion,
    },
  })
  assert.equal(changedAddressResponse.status(), 200)
  const staleAddressSubmit = await customer.request.post('/api/v1/orders', {
    headers: { ...headers, 'Idempotency-Key': 'stale-address-' + runId },
    data: { quoteId: staleAddressQuote.quoteId },
  })
  assert.equal(staleAddressSubmit.status(), 409, 'address edits invalidate an old quote')
  assert.equal((await staleAddressSubmit.json()).code, 'quote_changed')
  await customer.reload()

  const staleQuote = await requestQuote(customer)
  assert.equal(staleQuote.cartVersion, readyCart.version)
  assert.equal(staleQuote.sellerGroups.length, 2)
  assert.deepEqual(staleQuote.sellerGroups.map(group => group.sellerId).sort(), ['deniz', 'kiyi'])
  assert.equal(staleQuote.sellerGroups.find(group => group.sellerId === 'deniz').lines[0].quantity, 2)
  assert.equal(staleQuote.sellerGroups.find(group => group.sellerId === 'kiyi').lines[0].quantity, 1)
  assert.equal(staleQuote.merchandiseSubtotalMinor,
    staleQuote.sellerGroups.reduce((sum, group) => sum + group.merchandiseSubtotalMinor, 0))

  const sellerOffer = fixtureOffers(await readProduct(seller)).deniz
  const changedPrice = sellerOffer.priceMinor + 137
  const sellerUpdate = await seller.request.put('/api/v1/seller/offers/' + sellerOffer.id, {
    headers,
    data: {
      terms: { priceMinor: changedPrice, stock: sellerOffer.onHand ?? sellerOffer.stock },
      version: sellerOffer.version,
    },
  })
  assert.equal(sellerUpdate.status(), 204, 'the fixture seller can change its own offer price')

  const rejected = await submitQuote(customer)
  const rejectedOrder = await waitForOrderStatus(customer, rejected.orderId, ['reservation_failed'])
  assert.equal(rejectedOrder.failureCode, 'quote_changed')
  await customer.getByRole('heading', { name: 'Reservation failed', exact: true }).waitFor()
  const preservedCart = await getCart(customer)
  assert.equal(preservedCart.lines.length, 2, 'a rejected quote leaves the cart intact')

  await customer.getByRole('link', { name: 'Back to cart', exact: true }).click()
  const currentCart = await getCart(customer)
  const freshQuote = await requestQuote(customer)
  assert.equal(freshQuote.cartVersion, currentCart.version)
  assert.equal(freshQuote.sellerGroups.find(group => group.sellerId === 'deniz').lines[0].unitPriceMinor, changedPrice)

  const accepted = await submitQuote(customer)
  const replay = await customer.request.post('/api/v1/orders', {
    headers: { ...headers, 'Idempotency-Key': accepted.idempotencyKey },
    data: accepted.quoteRequest,
  })
  assert.equal(replay.status(), 200, 'same-key order replay returns the existing order')
  assert.equal((await replay.json()).orderId, accepted.orderId)

  const differentBody = await customer.request.post('/api/v1/orders', {
    headers: { ...headers, 'Idempotency-Key': accepted.idempotencyKey },
    data: { quoteId: randomUUID() },
  })
  assert.equal(differentBody.status(), 409, 'same key with a different body conflicts')

  const crossCustomer = await otherCustomer.request.get('/api/v1/orders/' + accepted.orderId, { headers })
  assert.ok([403, 404].includes(crossCustomer.status()), 'another customer cannot read the order')

  const activeOrder = await waitForOrderStatus(customer, accepted.orderId, ['awaiting_payment', 'expired'])
  assert.equal(activeOrder.status, 'awaiting_payment', 'stock is reserved before expiry')
  assert.deepEqual(activeOrder.sellerOrders.map(group => group.sellerId).sort(), ['deniz', 'kiyi'])
  assert.equal(activeOrder.merchandiseSubtotalMinor, freshQuote.merchandiseSubtotalMinor)
  assert.equal(activeOrder.deliverySubtotalMinor, 12000)
  assert.equal(activeOrder.payableTotalMinor, freshQuote.payableTotalMinor)
  assert.equal(activeOrder.deliveryAddress.addressLine1, 'New Test Sokak 15', 'the order captures the current address snapshot')
  assert.ok(activeOrder.sellerOrders.every(group => group.deliveryFeeMinor === 6000))
  assert.equal(activeOrder.sellerOrders.find(group => group.sellerId === 'deniz').lines[0].quantity, 2)
  assert.equal(activeOrder.sellerOrders.find(group => group.sellerId === 'kiyi').lines[0].quantity, 1)

  const remainingMs = Date.parse(activeOrder.reservationExpiresAt) - Date.now()
  assert.ok(remainingMs > 0, 'the accepted order must expose its active reservation expiry')
  assert.ok(remainingMs <= 30_000, 'configure MODA_RESERVATION_TTL_SECONDS to a short value for this test')
  await customer.getByRole('heading', { name: 'Stock reserved', exact: true }).waitFor({ timeout: 5000 })
  await customer.getByRole('heading', { name: 'Reservation expired', exact: true }).waitFor({ timeout: remainingMs + 8000 })
  const expiredOrder = await waitForOrderStatus(customer, accepted.orderId, ['expired'])
  assert.equal(expiredOrder.status, 'expired')
  assert.ok(Date.parse(expiredOrder.reservationExpiresAt) <= Date.now())

  const availableDenizOffer = fixtureOffers(await readProduct(seller)).deniz
  const originalDenizStock = availableDenizOffer.onHand ?? availableDenizOffer.stock
  assert.ok(originalDenizStock > 0, 'capture Deniz M stock before the final-unit contention fixture')
  contentionStockCleanup = {
    offerId: availableDenizOffer.id,
    originalStock: originalDenizStock,
    seller,
    orders: [],
  }
  const stockUpdate = await seller.request.put('/api/v1/seller/offers/' + availableDenizOffer.id, {
    headers,
    data: {
      terms: { priceMinor: availableDenizOffer.priceMinor, stock: 1 },
      version: availableDenizOffer.version,
    },
  })
  assert.equal(stockUpdate.status(), 204, 'the fixture can set one final unit for checkout contention')

  for (const page of [customer, otherCustomer]) {
    await page.goto('/products/' + slug)
    const mediumSize = page.getByRole('radio', { name: 'M', exact: true })
    await mediumSize.click()
    assert.equal(await mediumSize.isChecked(), true, 'M is selected before reserving its offer')
    await addOfferFromPage(page, 'Atelier Deniz', availableDenizOffer.id)
    await page.goto('/cart')
  }

  const competingQuotes = await Promise.all([requestQuote(customer), requestQuote(otherCustomer)])
  assert.ok(competingQuotes[1].deliveryAddress.addressId === otherAddressId)
  assert.ok(competingQuotes.every(quote => quote.sellerGroups.length === 1))
  assert.ok(competingQuotes.every(quote => quote.sellerGroups[0].lines[0].quantity === 1))

  const competingSubmissions = await Promise.all([submitQuote(customer), submitQuote(otherCustomer)])
  const competitors = [
    { page: customer, orderId: competingSubmissions[0].orderId },
    { page: otherCustomer, orderId: competingSubmissions[1].orderId },
  ]
  const outcomes = await Promise.all(competitors.map(async competitor => ({
    ...competitor,
    order: await waitForOrderStatus(competitor.page, competitor.orderId, ['awaiting_payment', 'reservation_failed']),
  })))
  const winners = outcomes.filter(({ order }) => order.status === 'awaiting_payment')
  const rejectedOrders = outcomes.filter(({ order }) => order.status === 'reservation_failed')
  assert.equal(winners.length, 1, 'exactly one customer reserves the final unit')
  assert.equal(rejectedOrders.length, 1, 'the competing checkout is rejected without overselling')
  assert.equal(rejectedOrders[0].order.failureCode, 'insufficient_stock')

  const winnerCart = await getCart(winners[0].page)
  const rejectedCart = await getCart(rejectedOrders[0].page)
  assert.equal(winnerCart.lines.length, 0, 'a successful reservation removes its cart line')
  assert.equal(rejectedCart.lines.length, 1, 'a stock rejection preserves the customer cart')
  const finalProduct = await readProduct(seller)
  const finalMediumVariant = finalProduct.variants.find(variant => variant.label === 'M')
  const finalDenizOffer = finalMediumVariant?.offers.find(offer => offer.sellerId === 'deniz')
  assert.ok(finalDenizOffer, 'the reserved fixture offer remains visible to its seller')
  assert.equal(finalDenizOffer.stock, 0, 'the final unit is reserved exactly once')

  console.log('Verified multi-seller checkout, idempotency, reservation expiry and competing customers:', slug)
  }
} finally {
  let cleanupError
  if (contentionStockCleanup) {
    for (const { page, orderId } of contentionStockCleanup.orders) {
      try {
        await waitForOrderStatus(page, orderId, ['expired', 'reservation_failed'], 35000)
      } catch (error) {
        cleanupError ??= error
      }
    }
    try {
      const currentProduct = await readProduct(contentionStockCleanup.seller)
      const currentOffer = currentProduct.variants.find(variant => variant.label === 'M')?.offers
        .find(offer => offer.id === contentionStockCleanup.offerId)
      assert.ok(currentOffer, 'the Deniz M offer remains visible while restoring the contention fixture')
      const restoreStock = await contentionStockCleanup.seller.request.put(
        '/api/v1/seller/offers/' + contentionStockCleanup.offerId,
        {
          headers,
          data: {
            terms: { priceMinor: currentOffer.priceMinor, stock: contentionStockCleanup.originalStock },
            version: currentOffer.version,
          },
        })
      assert.equal(restoreStock.status(), 204, 'restore Deniz M stock after the short contention reservation expires')
    } catch (error) {
      cleanupError ??= error
    }
  }
  await browser.close()
  if (cleanupError) throw cleanupError
}
