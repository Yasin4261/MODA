import type { Product } from './catalog'

export type CatalogFilterState = {
  size: string
  inStock: boolean
  minPrice: string
  maxPrice: string
}

export const emptyCatalogFilters: CatalogFilterState = {
  size: '',
  inStock: false,
  minPrice: '',
  maxPrice: '',
}

const catalogFilterParams = ['size', 'inStock', 'minPrice', 'maxPrice'] as const

export function readCatalogFilters(search: string): CatalogFilterState {
  const params = new URLSearchParams(search)
  const size = params.get('size')?.trim() ?? ''
  const inStock = params.get('inStock') === '1'
  const minimum = params.get('minPrice') ?? ''
  const maximum = params.get('maxPrice') ?? ''
  return {
    size,
    inStock,
    minPrice: parseTryPrice(minimum).error ? '' : minimum,
    maxPrice: parseTryPrice(maximum).error ? '' : maximum,
  }
}

export function writeCatalogFilters(search: string, filters: CatalogFilterState): string {
  const params = new URLSearchParams(search)
  for (const key of catalogFilterParams) params.delete(key)
  if (filters.size.trim()) params.set('size', filters.size.trim())
  if (filters.inStock) params.set('inStock', '1')
  if (filters.minPrice.trim()) params.set('minPrice', filters.minPrice.trim().replace(',', '.'))
  if (filters.maxPrice.trim()) params.set('maxPrice', filters.maxPrice.trim().replace(',', '.'))
  return params.toString()
}

export type PriceBound = { minor: number | null; error: string | null }

export function parseTryPrice(value: string): PriceBound {
  const normalized = value.trim().replace(',', '.')
  if (!normalized) return { minor: null, error: null }
  if (!/^(?:0|[1-9]\d{0,7})(?:\.\d{1,2})?$/.test(normalized))
    return { minor: null, error: 'Enter a price with up to two decimal places.' }
  const minor = Math.round(Number(normalized) * 100)
  if (!Number.isSafeInteger(minor) || minor <= 0 || minor > 2_147_483_647)
    return { minor: null, error: 'Enter a positive price in the supported range.' }
  return { minor, error: null }
}

export function catalogFilterError(filters: CatalogFilterState): string | null {
  const min = parseTryPrice(filters.minPrice)
  const max = parseTryPrice(filters.maxPrice)
  if (min.error) return min.error
  if (max.error) return max.error
  if (min.minor !== null && max.minor !== null && min.minor > max.minor)
    return 'Minimum price must not exceed maximum price.'
  return null
}

export function catalogSizeOptions(products: Product[], language: 'tr' | 'en'): string[] {
  const labels = new Set(products.flatMap(product => product.variants.map(variant => variant.label.trim()).filter(Boolean)))
  return [...labels].sort(new Intl.Collator(language === 'tr' ? 'tr-TR' : 'en-US', { numeric: true, sensitivity: 'base' }).compare)
}

export function filterCatalogProducts(products: Product[], filters: CatalogFilterState): Product[] {
  if (!filters.size && !filters.inStock && !filters.minPrice.trim() && !filters.maxPrice.trim()) return products
  const minimum = parseTryPrice(filters.minPrice).minor
  const maximum = parseTryPrice(filters.maxPrice).minor
  const selectedSize = filters.size.trim()
  return products.flatMap(product => {
    const variants = product.variants.flatMap(variant => {
      if (selectedSize && variant.label.trim() !== selectedSize) return []
      const offers = variant.offers.filter(offer =>
        (!filters.inStock || offer.stock > 0) &&
        (minimum === null || offer.priceMinor >= minimum) &&
        (maximum === null || offer.priceMinor <= maximum))
      return offers.length ? [{ ...variant, offers }] : []
    })
    return variants.length ? [{ ...product, variants }] : []
  })
}
