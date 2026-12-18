<script setup lang="ts">
import { ref, watch } from 'vue'
import type { ProductImage } from '../catalog'

type RelatedProduct = { id: string; slug: string; name: string; category: string; image: ProductImage | null }
const props = defineProps<{ productId: string; language: 'tr' | 'en'; t: (text: string) => string }>()
const items = ref<RelatedProduct[]>([])
const error = ref(false)
const revision = ref(0)

watch(() => [props.productId, props.language, revision.value] as const, ([productId, language], _, onCleanup) => {
  const controller = new AbortController()
  onCleanup(() => controller.abort())
  items.value = []
  error.value = false
  fetch('/api/v1/products/' + encodeURIComponent(productId) + '/related?lang=' + language, { signal: controller.signal })
    .then(response => {
      if (!response.ok) throw new Error('Related products unavailable')
      return response.json() as Promise<{ items: RelatedProduct[] }>
    }).then(page => { if (!controller.signal.aborted) items.value = page.items })
    .catch(() => { if (!controller.signal.aborted) error.value = true })
}, { immediate: true })

function hideFailedImage(event: Event) {
  const image = event.currentTarget
  if (image instanceof HTMLImageElement) image.hidden = true
}
</script>

<template>
  <section v-if="error" class="related-products" :aria-label="t('More in this category')">
    <p role="status">{{ t('Related products are unavailable.') }} <button type="button" @click="revision++">{{ t('Retry') }}</button></p>
  </section>
  <section v-else-if="items.length" class="related-products" aria-labelledby="related-products-title">
    <h2 id="related-products-title">{{ t('More in this category') }}</h2>
    <ul><li v-for="item in items" :key="item.id">
      <a :href="'/products/' + item.slug">
        <img v-if="item.image" :src="item.image.url" alt="" loading="lazy" @error="hideFailedImage">
        <span>{{ item.name }}</span>
      </a>
    </li></ul>
  </section>
</template>
