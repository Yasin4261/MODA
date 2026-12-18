<script setup lang="ts">
import { ref, watch } from 'vue'
import { request } from '../catalog'
const props = defineProps<{ productId: string; t: (text: string) => string }>()
const saved = ref(false), ready = ref(false), busy = ref(false), error = ref(false), revision = ref(0)
watch(() => [props.productId, revision.value] as const, ([id], _, onCleanup) => {
  const controller = new AbortController()
  onCleanup(() => controller.abort())
  ready.value = false; error.value = false
  request('me/favorites/' + id, 'GET', undefined, { signal: controller.signal })
    .then(response => response.json()).then((value: { saved: boolean }) => {
      if (!controller.signal.aborted) { saved.value = value.saved; ready.value = true }
    }).catch(() => { if (!controller.signal.aborted) error.value = true })
}, { immediate: true })
async function toggle() {
  busy.value = true; error.value = false
  try { await request('me/favorites/' + props.productId, saved.value ? 'DELETE' : 'PUT'); saved.value = !saved.value }
  catch { error.value = true } finally { busy.value = false }
}
</script>
<template>
  <div class="favorite-action">
    <button type="button" :aria-pressed="saved" :disabled="!ready || busy" @click="toggle">{{ t(saved ? 'Remove from favorites' : 'Add to favorites') }}</button>
    <p v-if="error" role="alert">{{ t('Favorites are unavailable. Please try again.') }} <button type="button" @click="revision++">{{ t('Retry') }}</button></p>
  </div>
</template>
