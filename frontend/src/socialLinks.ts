const campaignCodePattern = /^[A-Za-z0-9_-]{43}$/
const variantIdPattern = /^[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}$/i
const sellerIdPattern = /^[a-z0-9][a-z0-9-]{0,127}$/i
const slugPattern = /^[a-z0-9]+(?:-[a-z0-9]+)*$/

export function safeProductReturnPath(value: string | null | undefined): string | null {
  if (!value || value.length > 600 || !value.startsWith('/products/') || value.startsWith('//') ||
    value.includes('\\') || /[\u0000-\u001f\u007f]/.test(value)) return null
  const hashIndex = value.indexOf('#')
  if (hashIndex !== value.lastIndexOf('#')) return null
  const withoutHash = hashIndex < 0 ? value : value.slice(0, hashIndex)
  const fragment = hashIndex < 0 ? '' : value.slice(hashIndex + 1)
  const queryIndex = withoutHash.indexOf('?')
  if (queryIndex < 0 || queryIndex !== withoutHash.lastIndexOf('?')) return null
  const pathname = withoutHash.slice(0, queryIndex)
  const query = withoutHash.slice(queryIndex + 1)
  const slug = pathname.slice('/products/'.length)
  if (!slugPattern.test(slug)) return null
  const parameters = new URLSearchParams(query)
  const variants = parameters.getAll('variant')
  const campaignVariants = parameters.getAll('campaignVariant')
  const sellers = parameters.getAll('seller')
  const keys = [...parameters.keys()]
  if (keys.some(key => key !== 'variant' && key !== 'campaignVariant' && key !== 'seller') ||
    variants.length !== 1 || !variantIdPattern.test(variants[0]) ||
    campaignVariants.length > 1 || sellers.length > 1 ||
    (sellers.length > 0 && !sellerIdPattern.test(sellers[0])) ||
    (campaignVariants.length > 0 && (!variantIdPattern.test(campaignVariants[0]) || !fragment))) return null
  if (fragment && !/^campaign=[A-Za-z0-9_-]{43}$/.test(fragment)) return null
  const safe = `/products/${slug}?variant=${variants[0].toLowerCase()}` +
    (sellers.length ? `&seller=${sellers[0]}` : '') +
    (campaignVariants.length ? `&campaignVariant=${campaignVariants[0].toLowerCase()}` : '')
  return fragment ? `${safe}#${fragment}` : safe
}

export function readSafeReturnTo(hash = ''): string | null {
  const fragment = new URLSearchParams(hash.startsWith('#') ? hash.slice(1) : hash)
  return safeProductReturnPath(fragment.get('returnTo'))
}

export function productSharePath(slug: string, variantId: string, campaignCode: string): string | null {
  if (!slugPattern.test(slug) || !variantIdPattern.test(variantId) || !campaignCodePattern.test(campaignCode)) return null
  return `/products/${slug}?variant=${variantId.toLowerCase()}#campaign=${campaignCode}`
}

export function readCampaignCode(hash: string): string | null {
  const match = /^#campaign=([A-Za-z0-9_-]{43})$/.exec(hash)
  return match?.[1] ?? null
}
