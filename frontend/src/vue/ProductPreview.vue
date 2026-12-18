<script setup lang="ts">
import { ref, watch } from 'vue'
import type { Product } from '../catalog'
const props = defineProps<{ product: Product; language: 'tr' | 'en'; t: (text: string) => string }>()
const failed = ref(false)
watch(() => [props.product.images[0]?.id, props.product.images[0]?.url], () => { failed.value = false })
</script>
<template><section class="product-preview" :aria-label="t('Preview')"><h3>{{ product.name }}</h3><p class="category">{{ product.category }}</p>
  <p v-if="product.color"><strong>{{ t('Color') }}:</strong> {{ product.color }}</p><p v-if="product.material"><strong>{{ t('Material') }}:</strong> {{ product.material }}</p><p v-if="product.description">{{ product.description }}</p><p v-if="product.measurementMethod"><strong>{{ t('How to measure') }}:</strong> {{ product.measurementMethod }}</p>
  <img v-if="product.images[0] && !failed" class="product-photo" :src="product.images[0].url" :alt="product.images[0].altText || product.name" @error="failed = true"><div v-else class="photo-empty" role="img" :aria-label="t('Photo unavailable')">{{ t('Photo unavailable') }}</div>
  <ul><li v-for="variant in product.variants" :key="variant.id">{{ variant.label }}<span v-for="measurement in variant.measurements" :key="measurement.key"> · {{ language === 'tr' ? measurement.labelTr : measurement.labelEn }} {{ measurement.value }} {{ measurement.unit }}</span></li></ul>
</section></template>
