<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import type { ProductImage } from '../catalog'
const props = defineProps<{ images: ProductImage[]; name: string; t: (text: string) => string }>()
const index = ref(0)
const failed = ref(new Set<string>())
const key = (image: ProductImage, position: number) => `${image.id}:${image.url}:${position}`
watch(() => props.images.map(key).join('\u0000'), () => { index.value = 0; failed.value = new Set() })
const selectedIndex = computed(() => Math.min(index.value, props.images.length - 1))
const selected = computed(() => props.images[selectedIndex.value])
function markFailed(value: string) { failed.value = new Set([...failed.value, value]) }
function move(offset: number) { index.value = (index.value + offset + props.images.length) % props.images.length }
function handleKey(event: KeyboardEvent) {
  if (props.images.length < 2) return
  if (event.key === 'ArrowLeft' || event.key === 'ArrowRight') {
    event.preventDefault()
    move(event.key === 'ArrowLeft' ? -1 : 1)
  }
}
</script>
<template>
  <div class="detail-photo-gallery" role="region" :aria-label="t('Photo gallery')" :tabindex="images.length > 1 ? 0 : undefined" @keydown="handleKey">
    <div class="gallery-stage">
      <div v-if="!selected || failed.has(key(selected, selectedIndex))" class="photo-empty" role="img" :aria-label="t('Photo unavailable')">{{ t('Photo unavailable') }}</div>
      <img v-else class="product-photo" :src="selected.url" :alt="selected.altText || name" @error="markFailed(key(selected, selectedIndex))">
    </div>
    <template v-if="images.length > 1">
      <div class="gallery-controls" role="group" :aria-label="t('Photo navigation')">
        <button type="button" :aria-label="t('Previous photo')" @click="move(-1)"><span aria-hidden="true">←</span></button>
        <span class="gallery-count" aria-live="polite">{{ selectedIndex + 1 }} {{ t('of') }} {{ images.length }}</span>
        <button type="button" :aria-label="t('Next photo')" @click="move(1)"><span aria-hidden="true">→</span></button>
      </div>
      <div class="gallery-thumbnails" role="group" :aria-label="t('Choose a photo')">
        <button v-for="(image, position) in images" :key="key(image, position)" type="button" class="gallery-thumbnail" :aria-label="`${t('Show photo')} ${position + 1} ${t('of')} ${images.length}${failed.has(key(image, position)) ? `, ${t('Photo unavailable')}` : ''}`" :aria-pressed="selectedIndex === position" @click="index = position">
          <span v-if="failed.has(key(image, position))" class="gallery-thumbnail-empty" aria-hidden="true" />
          <img v-else class="product-photo" :src="image.url" alt="" loading="lazy" @error="markFailed(key(image, position))">
        </button>
      </div>
    </template>
  </div>
</template>
