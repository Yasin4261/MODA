<script setup lang="ts">
import { computed, onMounted, onUnmounted, ref, watch } from 'vue'
import { turkish } from '../translations'
import { hasAdminCapability, hasGlobalAdminGrant, visitor, type Product, type Session } from '../catalog'
import { catalogSizeOptions, filterCatalogProducts, readCatalogFilters, writeCatalogFilters, type CatalogFilterState } from '../catalogFilters'
import { readCatalogSearch, writeCatalogSearch } from '../catalogSearch'
import { readSafeReturnTo } from '../socialLinks'
import Account from './Account.vue'
import AccountLinks from './AccountLinks.vue'
import AccountPage from './AccountPage.vue'
import AdminAccess from './AdminAccess.vue'
import AdminCatalogRequests from './AdminCatalogRequests.vue'
import AdminCustomers from './AdminCustomers.vue'
import AdminMfaRecovery from './AdminMfaRecovery.vue'
import AdminOrderTimeline from './AdminOrderTimeline.vue'
import AdminPaymentExceptions from './AdminPaymentExceptions.vue'
import AdminReturnsQueue from './AdminReturnsQueue.vue'
import AdminReviews from './AdminReviews.vue'
import AdminSettlementSimulation from './AdminSettlementSimulation.vue'
import BoutiqueApplications from './BoutiqueApplications.vue'
import AddToCart from './AddToCart.vue'
import CartPage from './CartPage.vue'
import CatalogFilters from './CatalogFilters.vue'
import CatalogListings from './CatalogListings.vue'
import FavoriteButton from './FavoriteButton.vue'
import FavoritesPage from './FavoritesPage.vue'
import OfferEditor from './OfferEditor.vue'
import OrderPage from './OrderPage.vue'
import ProductDetail from './ProductDetail.vue'
import ProductReviews from './ProductReviews.vue'
import Publish from './Publish.vue'
import RelatedProducts from './RelatedProducts.vue'
import SellerCatalogRequests from './SellerCatalogRequests.vue'
import SellerOrders from './SellerOrders.vue'
import SellerSocialLinks from './SellerSocialLinks.vue'
import '../styles.css'
import '../product-detail.css'
import '../social-links.css'
const editorialLogo = new URL('../../../marketing/brand/moda-editorial.svg', import.meta.url).href
const language = ref<'tr' | 'en'>(localStorage.getItem('moda.language') === 'en' ? 'en' : 'tr')
const t = (text: string) => language.value === 'tr' && Object.prototype.hasOwnProperty.call(turkish, text) ? turkish[text] : text
watch(language, value => { document.documentElement.lang = value; document.title = value === 'tr' ? 'MODA Pazaryeri' : 'MODA Marketplace'; localStorage.setItem('moda.language', value) }, { immediate: true })
const path = window.location.pathname.replace(/\/$/, '') || '/'
const productSlug = path.match(/^\/products\/([a-z0-9-]+)\/?$/)?.[1]
const admin = path === '/admin', seller = path === '/seller', signIn = path === '/sign-in', favorites = path === '/favorites', cart = path === '/cart'
const orderId = path.match(/^\/orders\/([0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12})$/i)?.[1]
const accountTitles: Record<string, string> = { '/register': 'Create a customer account', '/register/boutique': 'Apply as a boutique', '/verify-email': 'Verify your email', '/verify-email/resend': 'Resend verification email', '/recover': 'Recover your account', '/reset-password': 'Reset your password' }
const accountPath = Object.hasOwn(accountTitles, path)
const session = ref<Session>(visitor)
function updateSession(value: Session) {
  session.value = value
  if (signIn && value.role === 'Admin') window.location.assign('/admin')
  if (signIn && value.role === 'Seller') window.location.assign('/seller')
  if (signIn && value.role === 'Customer') window.location.assign(readSafeReturnTo(window.location.hash) ?? '/')
  if (!value.role && (admin || seller)) window.location.assign('/')
}
const canBrowse = computed(() => !admin && !signIn && !accountPath && !cart && !favorites && !orderId && (!seller || session.value.role === 'Seller'))
const query = ref(path === '/' ? readCatalogSearch(window.location.search) : '')
const filters = ref(readCatalogFilters(window.location.search))
const mine = ref(true)
const sellerView = ref<'products' | 'requests' | 'orders' | 'social'>('products')
const revision = ref(0)
const products = ref<Product[]>([])
const viewedCampaigns = new Set<string>()
const status = ref<'loading' | 'ready' | 'error'>('loading')
const visibleProducts = computed(() => seller && mine.value ? products.value.filter(product => product.variants.some(variant => variant.offers.some(offer => offer.sellerId === session.value.id))) : products.value)
const filtered = computed(() => filterCatalogProducts(visibleProducts.value, filters.value))
const resultCount = computed(() => filtered.value.reduce((sum, product) => sum + new Set(product.variants.flatMap(variant => variant.offers.map(offer => offer.sellerId))).size, 0))
function refresh() { revision.value++ }
function applyFilters(value: CatalogFilterState) { filters.value = value; const url = new URL(window.location.href); url.search = writeCatalogFilters(url.search, value); if (path === '/') url.search = writeCatalogSearch(url.search, query.value); if (url.href !== window.location.href) window.history.pushState({}, '', url) }
function commitSearch(value: string) { query.value = value.trim(); if (path !== '/') return; const url = new URL(window.location.href); url.search = writeCatalogSearch(url.search, query.value); if (url.href !== window.location.href) window.history.pushState({}, '', url) }
function syncUrl() { filters.value = readCatalogFilters(window.location.search); if (path === '/') query.value = readCatalogSearch(window.location.search) }
const sessionController = new AbortController()
onMounted(() => { window.addEventListener('popstate', syncUrl); fetch('/api/v1/auth/session', { signal: sessionController.signal }).then(response => response.ok ? response.json() : visitor).then(value => { if (!sessionController.signal.aborted) session.value = value }).catch(() => {}) })
onUnmounted(() => { window.removeEventListener('popstate', syncUrl); sessionController.abort() })
watch(() => [query.value, revision.value, language.value, canBrowse.value, sellerView.value] as const, ([q, , lang, browsing, view], _, onCleanup) => {
  if (!browsing || (seller && view !== 'products')) return
  const controller = new AbortController(); status.value = 'loading'
  const timer = window.setTimeout(async () => {
    try { const url = productSlug ? '/api/catalog/products/' + productSlug + '?lang=' + lang : (seller ? '/api/v1/seller/products' : '/api/v1/products') + '?q=' + encodeURIComponent(q) + '&lang=' + lang
      const response = await fetch(url, { signal: controller.signal })
      if (productSlug && response.status === 404) { if (!controller.signal.aborted) { products.value = []; status.value = 'ready' }; return }
      if (!response.ok) throw new Error()
      const data = await response.json(); if (!controller.signal.aborted) { products.value = productSlug ? [data] : data.items; status.value = 'ready' }
    } catch { if (!controller.signal.aborted) status.value = 'error' }
  }, q && !productSlug ? 250 : 0)
  onCleanup(() => { clearTimeout(timer); controller.abort() })
}, { immediate: true })
const pageTitle = computed(() => accountPath ? accountTitles[path] : signIn ? 'Sign in' : admin ? 'Admin' : seller ? 'Seller offers' : favorites ? 'Favorites' : cart ? 'Cart' : orderId ? 'Order' : productSlug ? 'Product' : 'Product catalog')
const selectedProduct = computed(() => productSlug ? products.value[0] : undefined)
function selectSellerView(index: number) { sellerView.value = index === 2 ? 'requests' : index === 3 ? 'orders' : index === 4 ? 'social' : 'products'; if (index < 2) mine.value = index === 0 }
</script>
<template>
<header><div class="brand-nav"><a class="wordmark" href="/"><img :src="editorialLogo" alt="MODA" width="360" height="94"></a><nav :aria-label="t('Main navigation')"><a :aria-current="path === '/' ? 'page' : undefined" href="/">{{ t('Catalog') }}</a><a v-if="session.role === 'Admin'" href="/admin">{{ t('Admin') }}</a><a v-if="session.role === 'Seller'" href="/seller">{{ t('Seller') }}</a><a v-if="session.role === 'Customer'" :aria-current="favorites ? 'page' : undefined" href="/favorites">{{ t('Favorites') }}</a><a v-if="session.role === 'Customer'" :aria-current="cart ? 'page' : undefined" href="/cart">{{ t('Cart') }}</a></nav></div><div class="header-tools"><template v-if="!signIn"><Account v-if="session.id" :session="session" :t="t" @change="updateSession" /><a v-else class="staff-link" href="/sign-in">{{ t('Sign in') }} <span aria-hidden="true">↗</span></a></template><div class="language-switch" role="group" :aria-label="language === 'tr' ? 'Dil' : 'Language'"><button v-for="code in (['tr','en'] as const)" :key="code" :lang="code" :aria-label="code === 'tr' ? 'Türkçe' : 'English'" :aria-pressed="language === code" @click="language = code">{{ code.toUpperCase() }}</button></div></div></header>
<main :class="signIn || accountPath ? 'sign-in-page' : productSlug ? 'detail-page' : undefined"><div class="catalog-heading"><div><h1>{{ selectedProduct ? selectedProduct.name : t(pageTitle) }}</h1><p v-if="path === '/'" class="page-description">{{ t('Discover products from boutiques on MODA.') }}</p><p v-if="session.role === 'SellerApplicant'" role="status">{{ t(session.sellerStatus === 'Rejected' ? 'Your boutique application was declined.' : 'Your boutique application is pending review.') }}</p></div><form v-if="canBrowse && !productSlug" role="search" class="product-search" @submit.prevent="commitSearch(query)"><div class="search-field"><span aria-hidden="true" class="search-icon" /><input v-model="query" :aria-label="t('Search products')" :placeholder="t('Search products')" type="search" @input="!query && commitSearch('')"></div><button type="submit">{{ t('Search') }}</button></form></div>
<template v-if="favorites"><FavoritesPage v-if="session.role === 'Customer' && session.id" :language="language" :t="t" /><a v-else href="/sign-in">{{ t('Sign in as a customer') }}</a></template>
<template v-else-if="cart || orderId"><template v-if="session.role === 'Customer' && session.id"><OrderPage v-if="orderId" :id="orderId" :language="language" :t="t" /><CartPage v-else :customer-id="session.id" :language="language" :t="t" /></template><a v-else href="/sign-in">{{ t('Sign in as a customer') }}</a></template>
<AccountPage v-else-if="accountPath" :path="path" :t="t" />
<template v-else-if="signIn"><Account :session="session" expanded :t="t" @change="updateSession" /><AccountLinks v-if="!session.id" :t="t" /></template>
<template v-else-if="admin"><template v-if="session.role === 'Admin'"><Publish v-if="hasAdminCapability(session, 'catalog.products.read') || hasGlobalAdminGrant(session, 'catalog.products.create')" :refresh="refresh" :language="language" :session="session" :t="t" /><AdminCatalogRequests v-if="hasGlobalAdminGrant(session, 'catalog.products.read')" :language="language" :session="session" /><BoutiqueApplications v-if="hasAdminCapability(session, 'identity.sellers.read')" :session="session" :t="t" /><AdminCustomers v-if="hasAdminCapability(session, 'identity.customers.read') || hasAdminCapability(session, 'identity.customers.status')" :session="session" :language="language" /><AdminMfaRecovery v-if="hasAdminCapability(session, 'identity.mfa.recover')" :session="session" :language="language" /><AdminPaymentExceptions v-if="hasGlobalAdminGrant(session, 'payments.reconciliation.read')" :language="language" /><AdminReturnsQueue v-if="hasGlobalAdminGrant(session, 'fulfillment.returns.read')" :language="language" :t="t" /><AdminOrderTimeline v-if="hasGlobalAdminGrant(session, 'orders.timeline.read')" :session="session" :language="language" :t="t" /><AdminSettlementSimulation v-if="hasGlobalAdminGrant(session, 'payments.settlements.simulate')" :t="t" /><AdminReviews v-if="hasGlobalAdminGrant(session, 'engagement.reviews.moderate')" :t="t" /><AdminAccess :session="session" :t="t" /></template><a v-else href="/sign-in">{{ t('Sign in as an admin') }}</a></template>
<a v-else-if="seller && session.role !== 'Seller'" href="/sign-in">{{ t('Sign in as a seller') }}</a>
<template v-else><div v-if="seller" class="choices"><button v-for="(label, i) in ['My offers', 'Find products', 'Request catalog products', 'Orders and shipping', 'Social links']" :key="label" :aria-pressed="i === 2 ? sellerView === 'requests' : i === 3 ? sellerView === 'orders' : i === 4 ? sellerView === 'social' : sellerView === 'products' && mine === (i === 0)" @click="selectSellerView(i)">{{ t(label) }}</button></div>
<SellerCatalogRequests v-if="seller && sellerView === 'requests'" :language="language" /><SellerOrders v-else-if="seller && sellerView === 'orders'" :t="t" /><SellerSocialLinks v-else-if="seller && sellerView === 'social'" :language="language" :t="t" />
<template v-else><CatalogFilters v-if="canBrowse && !productSlug && !seller && status === 'ready'" :language="language" :size-options="catalogSizeOptions(visibleProducts, language)" :filters="filters" :result-count="resultCount" @apply="applyFilters" /><p v-if="status === 'loading'" role="status">{{ t('Loading products…') }}</p><div v-else-if="status === 'error'" role="alert">{{ t('Catalog unavailable.') }} <button @click="refresh">{{ t('Try again') }}</button></div><template v-else-if="status === 'ready'"><p v-if="productSlug && !selectedProduct || !productSlug && (seller ? !visibleProducts.length : !resultCount)">{{ t(productSlug ? 'Product not found.' : 'No matching products.') }}</p><template v-else-if="productSlug && selectedProduct"><div class="catalog"><ProductDetail :product="selectedProduct" :session="session" :language="language" :t="t" :viewed-campaigns="viewedCampaigns"><template #favorite><FavoriteButton v-if="session.role === 'Customer'" :product-id="selectedProduct.id" :t="t" /></template><template #cart="{ offer, campaignCode }"><AddToCart :offer="offer" :language="language" :campaign-code="campaignCode ?? undefined" :t="t" /></template></ProductDetail></div><ProductReviews :product-id="selectedProduct.id" :t="t" /><RelatedProducts :product-id="selectedProduct.id" :language="language" :t="t" /></template><div v-else-if="seller" class="inventory"><article v-for="product in visibleProducts" :key="product.id" class="product"><div class="product-details"><p class="category">{{ product.category }}</p><h2>{{ product.name }}</h2><section v-for="variant in product.variants.filter(v => !mine || v.offers.some(o => o.sellerId === session.id))" :key="variant.id" :aria-label="variant.label"><h3>{{ variant.label }}</h3><OfferEditor v-if="session.id" :seller-id="session.id" :variant="variant" :refresh="refresh" :t="t" /></section></div></article></div><CatalogListings v-else :products="visibleProducts" :filters="filters" :t="t" /></template></template></template>
</main>
</template>
