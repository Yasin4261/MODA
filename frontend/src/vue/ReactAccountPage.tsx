import { useEffect, useRef } from 'react'
import { createApp, h, reactive, type App } from 'vue'
import { useText } from '../language'
import AccountPage from './AccountPage.vue'
import type { AccountPath } from '../ManagedAccounts'

// Temporary adapter while the rest of the storefront is migrated to Vue.
export function VueAccountPage({ path }: { path: AccountPath }) {
  const host = useRef<HTMLDivElement>(null)
  const app = useRef<App | null>(null)
  const t = useText()
  const props = useRef(reactive({ path, t })).current

  useEffect(() => {
    props.path = path
    props.t = t
  }, [path, t, props])

  useEffect(() => {
    if (!host.current) return
    app.current = createApp({ render: () => h(AccountPage, props) })
    app.current.mount(host.current)
    return () => {
      app.current?.unmount()
      app.current = null
    }
  }, [props])

  return <div ref={host} style={{ display: 'contents' }} />
}
