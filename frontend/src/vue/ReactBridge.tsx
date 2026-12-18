import { useLayoutEffect, useRef } from 'react'
import { createApp, h, shallowReactive, type Component } from 'vue'
import { useText } from '../language'
import type { Language } from '../language'
import type { Session } from '../catalog'
import Account from './Account.vue'
import FavoriteButton from './FavoriteButton.vue'
import FavoritesPage from './FavoritesPage.vue'
import RelatedProducts from './RelatedProducts.vue'

// The adapter is removed once the remaining React shell has moved to Vue.
function VueBridge({ component, values }: { component: Component; values: Record<string, unknown> }) {
  const host = useRef<HTMLDivElement>(null)
  const t = useText()
  const props = useRef(shallowReactive({ ...values, t })).current

  useLayoutEffect(() => { Object.assign(props, values, { t }) })
  useLayoutEffect(() => {
    if (!host.current) return
    const app = createApp({ render: () => h(component, props) })
    app.mount(host.current)
    return () => app.unmount()
  }, [component, props])
  return <div ref={host} style={{ display: 'contents' }} />
}

export function VueAccount({ session, change, expanded }: { session: Session; change: (value: Session) => void; expanded?: boolean }) {
  return <VueBridge component={Account} values={{ session, expanded, onChange: change }} />
}
export function VueFavoriteButton({ productId }: { productId: string }) {
  return <VueBridge component={FavoriteButton} values={{ productId }} />
}
export function VueFavoritesPage({ language }: { language: Language }) {
  return <VueBridge component={FavoritesPage} values={{ language }} />
}
export function VueRelatedProducts({ productId, language }: { productId: string; language: Language }) {
  return <VueBridge component={RelatedProducts} values={{ productId, language }} />
}
