<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { emptyCatalogFilters, parseTryPrice, type CatalogFilterState } from '../catalogFilters'
import '../catalog-filters.css'
const props = defineProps<{ language: 'tr' | 'en'; sizeOptions: string[]; filters: CatalogFilterState; resultCount: number }>()
const emit = defineEmits<{ apply: [filters: CatalogFilterState] }>()
const draft = ref({ ...props.filters })
const error = ref<string | null>(null)
const expanded = ref(typeof window === 'undefined' || window.matchMedia('(min-width: 721px)').matches)
watch(() => [props.filters.size, props.filters.inStock, props.filters.minPrice, props.filters.maxPrice], () => { draft.value = { ...props.filters }; error.value = null })
const text = computed(() => props.language === 'tr' ? {
  title: 'Filtreler', size: 'Beden', allSizes: 'Tüm bedenler', inStock: 'Stokta olanlar', minPrice: 'En düşük fiyat (TRY)', maxPrice: 'En yüksek fiyat (TRY)', apply: 'Filtreleri uygula', clear: 'Filtreleri temizle', results: (count: number) => `${count} butik ilanı bulundu`, invalid: 'Fiyatı kuruş hassasiyetinde girin.', range: 'En düşük fiyat en yüksek fiyattan büyük olamaz.',
} : {
  title: 'Filters', size: 'Size', allSizes: 'All sizes', inStock: 'In stock', minPrice: 'Minimum price (TRY)', maxPrice: 'Maximum price (TRY)', apply: 'Apply filters', clear: 'Clear filters', results: (count: number) => `${count} boutique ${count === 1 ? 'listing' : 'listings'} found`, invalid: 'Enter a price with up to two decimal places.', range: 'Minimum price must not exceed maximum price.',
})
function apply() {
  const min = parseTryPrice(draft.value.minPrice)
  const max = parseTryPrice(draft.value.maxPrice)
  if (min.error || max.error) { error.value = text.value.invalid; return }
  if (min.minor !== null && max.minor !== null && min.minor > max.minor) { error.value = text.value.range; return }
  error.value = null
  emit('apply', { ...draft.value })
}
function clear() { draft.value = { ...emptyCatalogFilters }; error.value = null; emit('apply', { ...emptyCatalogFilters }) }
</script>
<template>
  <form class="catalog-filter-form" :aria-label="text.title" @submit.prevent="apply">
    <details class="catalog-filter-panel" :open="expanded" @toggle="expanded = ($event.target as HTMLDetailsElement).open">
      <summary>{{ text.title }}</summary><div class="catalog-filter-fields" @input="error = null" @change="error = null">
        <label><span>{{ text.size }}</span><select v-model="draft.size" :aria-label="text.size"><option value="">{{ text.allSizes }}</option><option v-for="size in sizeOptions" :key="size" :value="size">{{ size }}</option></select></label>
        <label class="catalog-filter-stock"><input v-model="draft.inStock" type="checkbox"><span>{{ text.inStock }}</span></label>
        <label><span>{{ text.minPrice }}</span><input v-model="draft.minPrice" :aria-label="text.minPrice" type="text" inputmode="decimal" autocomplete="off"></label>
        <label><span>{{ text.maxPrice }}</span><input v-model="draft.maxPrice" :aria-label="text.maxPrice" type="text" inputmode="decimal" autocomplete="off"></label>
        <div class="catalog-filter-actions"><button type="submit">{{ text.apply }}</button><button type="button" @click="clear">{{ text.clear }}</button></div>
        <p class="catalog-filter-count" role="status" aria-live="polite">{{ text.results(resultCount) }}</p><p v-if="error" class="catalog-filter-error" role="alert">{{ error }}</p>
      </div>
    </details>
  </form>
</template>
