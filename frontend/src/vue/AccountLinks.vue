<script setup lang="ts">
import { readSafeReturnTo } from '../socialLinks'
defineProps<{ t: (text: string) => string }>()
const returnTo = readSafeReturnTo(window.location.hash)
const customerRegistration = returnTo ? '/register#returnTo=' + encodeURIComponent(returnTo) : '/register'
</script>
<template><nav class="account-links" :aria-label="t('Account options')"><a :href="customerRegistration">{{ t('Create a customer account') }}</a><a href="/register/boutique">{{ t('Apply as a boutique') }}</a><a href="/verify-email/resend">{{ t('Resend verification email') }}</a><a href="/recover">{{ t('Forgot password?') }}</a></nav></template>
