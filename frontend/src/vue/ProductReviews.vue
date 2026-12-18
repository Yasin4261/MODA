<script setup lang="ts">
import { ref, watch } from 'vue'
import { request } from '../catalog'
const props=defineProps<{productId:string,t:(s:string)=>string}>()
type Summary={count:number,average:number,items:Array<{id:string,rating:number,comment:string,createdAt:string}>,nextCursor:string|null}
const page=ref<Summary|null>(null),error=ref(false),revision=ref(0),busy=ref(false)
watch(()=>[props.productId,revision.value] as const,([id],_,onCleanup)=>{const controller=new AbortController();onCleanup(()=>controller.abort());page.value=null;error.value=false;request('products/'+id+'/reviews','GET',undefined,{signal:controller.signal}).then(r=>r.json()).then(v=>{if(!controller.signal.aborted)page.value=v}).catch(()=>{if(!controller.signal.aborted)error.value=true})},{immediate:true})
async function more(){const current=page.value;const productId=props.productId;if(!current?.nextCursor)return;busy.value=true;error.value=false;try{const next:Summary=await(await request('products/'+productId+'/reviews?cursor='+current.nextCursor,'GET')).json();if(props.productId===productId)page.value={...next,items:[...current.items,...next.items]}}catch{if(props.productId===productId)error.value=true}finally{busy.value=false}}
</script>
<template><section class="review-panel" aria-labelledby="product-reviews-title"><h2 id="product-reviews-title">{{ t('Verified reviews') }}</h2><p v-if="!page && !error" role="status">{{ t('Loading…') }}</p><p v-if="error" role="alert">{{ t('Could not load reviews.') }} <button type="button" @click="revision++">{{ t('Retry') }}</button></p><template v-if="page"><p>{{ page.count ? `${page.average.toFixed(1)} / 5 · ${page.count} ${t('Reviews')}` : t('No verified reviews yet.') }}</p><ul><li v-for="review in page.items" :key="review.id"><strong>{{ review.rating }} / 5</strong><p>{{ review.comment }}</p></li></ul><button v-if="page.nextCursor" type="button" :disabled="busy" @click="more">{{ t('Load more') }}</button></template></section></template>
