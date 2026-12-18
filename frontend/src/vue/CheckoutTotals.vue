<script setup lang="ts">
import { money } from '../catalog'
import type { SellerGroup } from './checkout'
defineProps<{groups: SellerGroup[], subtotal: number, deliverySubtotal: number, payableTotal: number, syntheticPricing: boolean, t: (s:string)=>string}>()
</script>
<template>
<section v-for="group in groups" :key="group.sellerId" class="cart-group"><h3>{{ group.sellerName }}</h3><ul><li v-for="line in group.lines" :key="line.offerId"><span>{{ line.productName }} · {{ line.variantLabel }}</span><strong>{{ money.format(line.lineSubtotalMinor / 100) }}</strong><small>{{ line.quantity }} × {{ money.format(line.unitPriceMinor / 100) }}</small></li></ul><p>{{ t('Boutique subtotal') }} <strong>{{ money.format(group.merchandiseSubtotalMinor / 100) }}</strong></p><p class="delivery-total-line">{{ t('Delivery fee') }}<small v-if="syntheticPricing">{{ t('Development test fee') }}</small><strong>{{ money.format(group.deliveryFeeMinor / 100) }}</strong></p><p>{{ t('Boutique total') }} <strong>{{ money.format(group.totalMinor / 100) }}</strong></p></section>
<p>{{ t('Merchandise subtotal') }} <strong>{{ money.format(subtotal / 100) }}</strong></p><p class="delivery-total-line">{{ t('Delivery total') }}<small v-if="syntheticPricing">{{ t('Development test fee') }}</small><strong>{{ money.format(deliverySubtotal / 100) }}</strong></p><p class="checkout-grand-total">{{ t('Payable total') }} <strong>{{ money.format(payableTotal / 100) }}</strong></p>
</template>
