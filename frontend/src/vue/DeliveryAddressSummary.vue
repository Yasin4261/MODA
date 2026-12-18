<script setup lang="ts">
import type { AddressDraft } from './checkout'
defineProps<{address: AddressDraft, t:(s:string)=>string}>()
</script>
<template><section class="delivery-address-summary"><h3>{{ t('Delivering to') }}</h3><strong>{{ address.recipient }}</strong><p>{{ address.addressLine1 }}{{ address.addressLine2 ? ', ' + address.addressLine2 : '' }}</p><p>{{ address.neighborhood }}, {{ address.district }}, {{ address.city }} · {{ t('Türkiye') }}</p><p>{{ address.phone }}{{ address.postalCode ? ' · ' + address.postalCode : '' }}</p><small v-if="address.deliveryInstructions">{{ t('Delivery instructions') }}: {{ address.deliveryInstructions }}</small></section></template>
