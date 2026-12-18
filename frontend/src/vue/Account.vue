<script setup lang="ts">
import { ref } from 'vue'
import { request, visitor, type Session } from '../catalog'

const props = withDefaults(defineProps<{ session: Session; expanded?: boolean; t: (text: string) => string }>(), { expanded: false })
const emit = defineEmits<{ change: [session: Session] }>()
const busy = ref(false)
const message = ref('')
const mfa = ref<'none' | 'enroll' | 'challenge' | 'change' | 'recovery'>('none')
const secret = ref('')
const recoveryCodes = ref<string[]>([])
const pendingSession = ref<Session | null>(null)
async function execute(action: () => Promise<void>) {
  busy.value = true
  message.value = ''
  try { await action() } catch (error) { message.value = error instanceof Error ? error.message : 'Request failed.' } finally { busy.value = false }
}
function logout() { return execute(async () => { await request('auth/logout', 'POST'); emit('change', visitor) }) }
function completeRecovery() { if (pendingSession.value) emit('change', pendingSession.value); mfa.value = 'none' }
function submitMfa(event: Event) {
  const fields = new FormData(event.currentTarget as HTMLFormElement)
  const value = String(fields.get('code') ?? '').trim()
  const payload = fields.get('recovery') === 'on' ? { recoveryCode: value } : { code: value }
  return execute(async () => {
    if (mfa.value === 'change') {
      await request('auth/mfa/change', 'POST', payload)
      const enrollment = await request('auth/mfa/enrollment', 'POST')
      secret.value = (await enrollment.json()).secret
      mfa.value = 'enroll'
      return
    }
    const response = await request(mfa.value === 'enroll' ? 'auth/mfa/enrollment' : 'auth/mfa/challenge', mfa.value === 'enroll' ? 'PUT' : 'POST', payload)
    const result = await response.json()
    if (mfa.value === 'enroll') { pendingSession.value = result.session; recoveryCodes.value = result.recoveryCodes; mfa.value = 'recovery' }
    else { emit('change', result); mfa.value = 'none' }
  })
}
function signIn(event: Event) {
  const fields = new FormData(event.currentTarget as HTMLFormElement)
  const account = String(fields.get('account')).trim()
  const password = fields.get('password')
  return execute(async () => {
    const response = await fetch('/api/v1/' + (account.includes('@') ? 'auth/login' : 'session'), {
      method: 'POST', headers: { 'Content-Type': 'application/json', 'X-Moda-Request': '1' },
      body: JSON.stringify(account.includes('@') ? { email: account, password } : { account, password }),
    }).catch(() => { throw new Error('The service is unavailable. Please try again.') })
    if (response.status === 428) { const enrollment = await request('auth/mfa/enrollment', 'POST'); secret.value = (await enrollment.json()).secret; mfa.value = 'enroll'; return }
    if (response.status === 202) { mfa.value = 'challenge'; return }
    if (!response.ok) throw new Error(response.status === 401 ? 'Check your sign-in details and verify your email.' : 'The service is unavailable. Please try again.')
    emit('change', await response.json())
  })
}
</script>

<template>
  <form v-if="session.id && mfa === 'none'" class="account" @submit.prevent="logout">
    <span>{{ session.name }}</span>
    <button v-if="session.role === 'Admin' || session.role === 'Seller'" type="button" :disabled="busy" @click="mfa = 'change'">{{ t('Change authenticator') }}</button>
    <button :disabled="busy">{{ t('Sign out') }}</button><span role="status">{{ t(message) }}</span>
  </form>
  <section v-else-if="mfa === 'recovery'" class="account">
    <p>{{ t('Save these recovery codes in a safe place. Each code can be used once.') }}</p>
    <ul><li v-for="code in recoveryCodes" :key="code"><code>{{ code }}</code></li></ul>
    <button type="button" @click="completeRecovery">{{ t('Continue') }}</button>
  </section>
  <form v-else-if="mfa !== 'none'" class="account" @submit.prevent="submitMfa">
    <template v-if="mfa === 'enroll'"><p>{{ t('Add this key to your authenticator app, then enter its code.') }}</p><code>{{ secret }}</code></template>
    <p v-if="mfa === 'change'">{{ t('Enter an authenticator or recovery code to rotate your factor.') }}</p>
    <label>{{ t('Authentication or recovery code') }}<input name="code" autocomplete="one-time-code" required></label>
    <label v-if="mfa === 'challenge' || mfa === 'change'"><input name="recovery" type="checkbox">{{ t('Use a recovery code') }}</label>
    <button :disabled="busy">{{ t('Verify') }}</button><span role="status">{{ t(message) }}</span>
  </form>
  <form v-else-if="expanded" class="account" @submit.prevent="signIn">
    <label>{{ t('Account') }}<input name="account" autocomplete="username" required></label>
    <label>{{ t('Password') }}<input name="password" type="password" autocomplete="current-password" required></label>
    <button :disabled="busy">{{ t('Sign in') }}</button><span role="status">{{ t(message) }}</span>
    <p v-if="message === 'Check your sign-in details and verify your email.'">{{ t('Check your email and password. If you recently registered, open the verification link in your email and select Verify email before signing in.') }}</p>
  </form>
</template>
