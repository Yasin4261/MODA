<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import type { Offer, Product } from '../catalog'
import { money } from '../catalog'
import { filterCatalogProducts, type CatalogFilterState } from '../catalogFilters'

const props = defineProps<{ products: Product[]; filters: CatalogFilterState; t: (text: string) => string }>()
const failedImages = ref(new Set<string>())
watch(() => props.products, () => { failedImages.value = new Set() })
type Listing = { product: Product; offer: Offer; variantId: string; varyingPrice: boolean }
const listings = computed<Listing[]>(() => filterCatalogProducts(props.products, props.filters).flatMap(product => {
  const groups = new Map<string, { offer: Offer; variantId: string }[]>()
  for (const variant of product.variants) for (const offer of variant.offers) {
    const group = groups.get(offer.sellerId) ?? []
    group.push({ offer, variantId: variant.id })
    groups.set(offer.sellerId, group)
  }
  return [...groups.values()].map(group => {
    const available = group.filter(item => item.offer.stock > 0)
    const candidates = available.length ? available : group
    const representative = candidates.reduce((best, item) => item.offer.priceMinor < best.offer.priceMinor ? item : best)
    return { product, ...representative, varyingPrice: candidates.some(item => item.offer.priceMinor !== representative.offer.priceMinor) }
  }).sort((a, b) => a.offer.seller.localeCompare(b.offer.seller) || a.offer.sellerId.localeCompare(b.offer.sellerId))
}))

function markImageFailed(id: string) {
  failedImages.value = new Set([...failedImages.value, id])
}
</script>

<template>
  <div class="catalog">
    <article v-for="listing in listings" :key="listing.product.id + '-' + listing.offer.sellerId" class="product">
      <a class="card-link" :aria-label="listing.product.name + ' · ' + listing.offer.seller" :href="'/products/' + listing.product.slug + '?variant=' + encodeURIComponent(listing.variantId) + '&seller=' + encodeURIComponent(listing.offer.sellerId)">
        <img v-if="listing.product.images[0] && !failedImages.has(listing.product.id)" class="product-photo" :src="listing.product.images[0].url" :alt="listing.product.images[0].altText || listing.product.name" @error="markImageFailed(listing.product.id)">
        <div v-else class="photo-empty" role="img" :aria-label="t('Photo unavailable')">{{ t('Photo unavailable') }}</div>
        <div class="product-details">
          <p class="category">{{ listing.product.category }}</p><h2>{{ listing.product.name }}</h2>
          <div class="summary"><p class="listing-boutique">{{ listing.offer.seller }}</p>
            <p><strong>{{ listing.varyingPrice ? t('From') + ' ' : '' }}{{ money.format(listing.offer.priceMinor / 100) }}</strong></p>
            <p v-if="listing.offer.stock === 0">{{ t('Out of stock') }}</p>
          </div>
        </div>
      </a>
    </article>
  </div>
</template>
