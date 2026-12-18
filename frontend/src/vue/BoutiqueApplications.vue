<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { hasAdminGrant, request, type Session } from '../catalog'
type Application = { id: string; sellerId: string; displayName: string; email: string; boutiqueName: string; city: string | null; description: string | null; contactPhone: string | null; status: 'Pending' | 'Approved' | 'Rejected' | 'Suspended' }
const props = defineProps<{ session: Session; t: (text: string) => string }>()
const applications = ref<Application[]>([]), loading = ref(true), busy = ref(false), revision = ref(0), message = ref('')
const canRead = computed(() => hasAdminGrant(props.session, 'identity.sellers.read', 'global', '*') || props.session.adminGrants?.some(grant => grant.capability === 'identity.sellers.read' && grant.scopeType === 'seller') === true)
watch([canRead, revision], ([can], _, onCleanup) => {
  if (!can) { applications.value = []; loading.value = false; return }
  let current = true; onCleanup(() => { current = false }); loading.value = true
  request('admin/seller-applications', 'GET').then(response => response.json()).then(({ items }: { items: Application[] }) => { if (current) applications.value = items }).catch(() => { if (current) message.value = 'Boutique applications could not be loaded.' }).finally(() => { if (current) loading.value = false })
}, { immediate: true })
async function decide(event: SubmitEvent, application: Application) {
  const fields = new FormData(event.currentTarget as HTMLFormElement, event.submitter)
  const decision = fields.get('decision'), reason = String(fields.get('reason') ?? '').trim()
  if (!reason) { message.value = 'Enter a reason before changing boutique access.'; return }
  busy.value = true; message.value = ''
  try { if (decision === 'approve' || decision === 'reject') await request('admin/seller-applications/' + application.id + '/decisions', 'POST', { decision, reason }); else await request('admin/sellers/' + application.sellerId + '/' + decision, 'POST', { reason }); message.value = 'Boutique status updated.'; revision.value++ }
  catch (error) { message.value = error instanceof Error ? error.message : 'Request failed.' } finally { busy.value = false }
}
</script>
<template><section class="workspace"><h2>{{ t('Boutique applications') }}</h2><p role="status">{{ t(loading ? 'Loading applications…' : message) }}</p><p v-if="!loading && !message && !applications.length">{{ t('No boutique applications.') }}</p><ul class="application-list"><li v-for="application in applications" :key="application.id"><h3>{{ application.boutiqueName }}</h3><p>{{ t(application.status) }} · {{ application.displayName }} · {{ application.email }}</p><p v-if="application.city">{{ application.city }}</p><p v-if="application.description">{{ application.description }}</p><p v-if="application.contactPhone">{{ application.contactPhone }}</p>
<form v-if="application.status === 'Pending' && hasAdminGrant(session, 'identity.sellers.decide', 'seller', application.sellerId) || (application.status === 'Approved' || application.status === 'Suspended') && hasAdminGrant(session, 'identity.sellers.status', 'seller', application.sellerId)" @submit.prevent="decide($event, application)"><label>{{ t('Decision reason') }}<input name="reason" maxlength="500" required></label><div v-if="application.status === 'Pending' && hasAdminGrant(session, 'identity.sellers.decide', 'seller', application.sellerId)" class="choices"><button :disabled="busy || loading" name="decision" value="approve">{{ t('Approve') }}</button><button :disabled="busy || loading" name="decision" value="reject">{{ t('Reject') }}</button></div><button v-if="application.status === 'Approved' && hasAdminGrant(session, 'identity.sellers.status', 'seller', application.sellerId)" :disabled="busy || loading" name="decision" value="suspension">{{ t('Suspend boutique') }}</button><button v-if="application.status === 'Suspended' && hasAdminGrant(session, 'identity.sellers.status', 'seller', application.sellerId)" :disabled="busy || loading" name="decision" value="reactivation">{{ t('Reactivate boutique') }}</button></form></li></ul></section></template>
