<script setup lang="ts">
import { computed, ref } from 'vue'
import { request } from '../catalog'
import { readSafeReturnTo, safeProductReturnPath } from '../socialLinks'

const props = defineProps<{ path: string; t: (text: string) => string }>()
const pages: Record<string, { title: string; endpoint: string; button: string; success: string }> = {
  '/register': { title: 'Create a customer account', endpoint: 'auth/customers/register', button: 'Create account', success: 'Check your email to verify your account.' },
  '/register/boutique': { title: 'Apply as a boutique', endpoint: 'auth/sellers/register', button: 'Submit application', success: 'Verify your email. A MODA admin will review your boutique application.' },
  '/verify-email': { title: 'Verify your email', endpoint: 'auth/email/verify', button: 'Verify email', success: 'Email verified. You can now sign in.' },
  '/verify-email/resend': { title: 'Resend verification email', endpoint: 'auth/email/resend', button: 'Send verification link', success: 'If an eligible account exists, a verification link will be sent.' },
  '/recover': { title: 'Recover your account', endpoint: 'auth/password/forgot', button: 'Send reset link', success: 'If an eligible account exists, a reset link will be sent.' },
  '/reset-password': { title: 'Reset your password', endpoint: 'auth/password/reset', button: 'Reset password', success: 'Password reset. Sign in again with your new password.' },
}
const page = computed(() => pages[props.path])
const registering = computed(() => props.path === '/register' || props.path === '/register/boutique')
const tokenForm = computed(() => props.path === '/verify-email' || props.path === '/reset-password')
const params = new URLSearchParams(window.location.search)
const returnTo = readSafeReturnTo(window.location.hash)
const fragment = returnTo ? '#returnTo=' + encodeURIComponent(returnTo) : ''
const status = ref<'idle' | 'submitting' | 'done'>('idle')
const message = ref('')
async function submit(event: Event) {
  const fields = Object.fromEntries(new FormData(event.currentTarget as HTMLFormElement))
  status.value = 'submitting'
  message.value = ''
  try {
    await request(page.value.endpoint, 'POST', fields)
    if (tokenForm.value) window.history.replaceState(null, '', props.path + fragment)
    status.value = 'done'
    message.value = page.value.success
  } catch (error) {
    status.value = 'idle'
    message.value = error instanceof Error ? error.message : 'Request failed.'
  }
}
</script>

<template>
  <section class="workspace">
    <p v-if="tokenForm && !(params.get('userId') && params.get('token'))">{{ t('Open the link from your email to continue.') }}</p>
    <form v-if="status !== 'done' && (!tokenForm || (params.get('userId') && params.get('token')))" @submit.prevent="submit">
      <label v-if="registering">{{ t('Display name') }}<input name="displayName" autocomplete="name" maxlength="120" required></label>
      <label v-if="!tokenForm">{{ t('Email') }}<input name="email" type="email" autocomplete="email" required></label>
      <template v-if="path === '/register/boutique'">
        <label>{{ t('Boutique name') }}<input name="boutiqueName" autocomplete="organization" maxlength="120" required></label>
        <label>{{ t('Boutique URL slug') }}<input name="slug" pattern="[a-z0-9]+(-[a-z0-9]+)*" maxlength="80" required></label>
        <label>{{ t('City') }}<input name="city" autocomplete="address-level2" maxlength="120"></label>
        <label>{{ t('Business description') }}<textarea name="description" maxlength="1000" /></label>
        <label>{{ t('Contact phone') }}<input name="contactPhone" type="tel" autocomplete="tel" maxlength="40"></label>
      </template>
      <template v-if="tokenForm"><input type="hidden" name="userId" :value="params.get('userId') ?? ''"><input type="hidden" name="token" :value="params.get('token') ?? ''"></template>
      <input v-if="path === '/register' && returnTo" type="hidden" name="returnTo" :value="safeProductReturnPath(returnTo) ?? ''">
      <label v-if="registering || path === '/reset-password'">{{ t('New password') }}<input :name="registering ? 'password' : 'newPassword'" type="password" minlength="12" autocomplete="new-password" aria-describedby="password-requirements" required><small id="password-requirements">{{ t('Use at least 12 characters, including uppercase and lowercase letters, a number, and a symbol.') }}</small></label>
      <button :disabled="status === 'submitting'">{{ t(page.button) }}</button>
    </form>
    <p role="status">{{ t(message) }}</p>
    <p v-if="registering && status === 'done'">{{ t('Open the verification link in your email and select Verify email before signing in. Check your spam folder or request another link if it does not arrive.') }}</p>
    <a v-if="registering && status === 'done'" href="/verify-email/resend">{{ t('Resend verification email') }}</a>
    <a :href="'/sign-in' + fragment">{{ t('Back to sign in') }}</a>
  </section>
</template>
