<script setup lang="ts">
import { ref, watch } from 'vue'
import { request } from '../catalog'
type Favorite = { productId: string; slug: string; name: string }
type Page = { items: Favorite[]; nextCursor: string | null }
const props = defineProps<{ language: 'tr' | 'en'; t: (text: string) => string }>()
const items = ref<Favorite[]>([]), cursor = ref<string | null>(null)
const loading = ref(true), error = ref(false), revision = ref(0)
watch(() => [props.language, revision.value] as const, ([language], _, onCleanup) => {
  const controller = new AbortController()
  onCleanup(() => controller.abort())
  loading.value = true; error.value = false
  request('me/favorites?lang=' + language, 'GET', undefined, { signal: controller.signal })
    .then(response => response.json()).then((page: Page) => {
      if (!controller.signal.aborted) { items.value = page.items; cursor.value = page.nextCursor }
    }).catch(() => { if (!controller.signal.aborted) error.value = true })
    .finally(() => { if (!controller.signal.aborted) loading.value = false })
}, { immediate: true })
async function more() {
  if (!cursor.value || loading.value) return
  loading.value = true; error.value = false
  try {
    const page: Page = await (await request('me/favorites?lang=' + props.language + '&cursor=' + cursor.value, 'GET')).json()
    items.value = [...items.value, ...page.items]; cursor.value = page.nextCursor
  } catch { error.value = true } finally { loading.value = false }
}
async function remove(id: string) {
  error.value = false; loading.value = true
  try { await request('me/favorites/' + id, 'DELETE'); items.value = items.value.filter(item => item.productId !== id) }
  catch { error.value = true } finally { loading.value = false }
}
</script>
<template>
  <section class="favorites-page" :aria-label="t('Favorites')">
    <p v-if="loading" role="status">{{ t('Loading…') }}</p>
    <p v-if="error" role="alert">{{ t('Favorites are unavailable. Please try again.') }} <button type="button" @click="revision++">{{ t('Retry') }}</button></p>
    <p v-if="!loading && !error && !items.length && !cursor">{{ t('No favorites yet.') }}</p>
    <ul><li v-for="item in items" :key="item.productId"><a :href="'/products/' + item.slug">{{ item.name }}</a> <button type="button" :disabled="loading" @click="remove(item.productId)">{{ t('Remove from favorites') }}</button></li></ul>
    <button v-if="cursor" type="button" :disabled="loading" @click="more">{{ t('Load more') }}</button>
  </section>
</template>
