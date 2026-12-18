import { useEffect, useState, type FormEvent, type SyntheticEvent } from 'react'
import { emptyCatalogFilters, parseTryPrice, type CatalogFilterState } from './catalogFilters'
import './catalog-filters.css'

export function CatalogFilters({
  language,
  sizeOptions,
  filters,
  resultCount,
  onApply,
}: {
  language: 'tr' | 'en'
  sizeOptions: string[]
  filters: CatalogFilterState
  resultCount: number
  onApply: (filters: CatalogFilterState) => void
}) {
  const [draft, setDraft] = useState<CatalogFilterState>(filters)
  const [error, setError] = useState<string | null>(null)
  const [expanded, setExpanded] = useState(() =>
    typeof window === 'undefined' || window.matchMedia('(min-width: 721px)').matches)
  const text = language === 'tr'
    ? {
      title: 'Filtreler', size: 'Beden', allSizes: 'Tüm bedenler', inStock: 'Stokta olanlar',
      minPrice: 'En düşük fiyat (TRY)', maxPrice: 'En yüksek fiyat (TRY)', apply: 'Filtreleri uygula',
      clear: 'Filtreleri temizle', results: (count: number) => `${count} butik ilanı bulundu`,
      invalid: 'Fiyatı kuruş hassasiyetinde girin.', range: 'En düşük fiyat en yüksek fiyattan büyük olamaz.',
    }
    : {
      title: 'Filters', size: 'Size', allSizes: 'All sizes', inStock: 'In stock',
      minPrice: 'Minimum price (TRY)', maxPrice: 'Maximum price (TRY)', apply: 'Apply filters',
      clear: 'Clear filters', results: (count: number) => `${count} boutique ${count === 1 ? 'listing' : 'listings'} found`,
      invalid: 'Enter a price with up to two decimal places.', range: 'Minimum price must not exceed maximum price.',
    }

  useEffect(() => {
    setDraft(filters)
    setError(null)
  }, [filters.size, filters.inStock, filters.minPrice, filters.maxPrice])

  function update(field: keyof CatalogFilterState, value: string | boolean) {
    setDraft(current => ({ ...current, [field]: value }))
    setError(null)
  }

  function apply(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    const min = parseTryPrice(draft.minPrice)
    const max = parseTryPrice(draft.maxPrice)
    const message = min.error || max.error ||
      (min.minor !== null && max.minor !== null && min.minor > max.minor ? text.range : null)
    if (message) {
      setError(min.error || max.error ? text.invalid : text.range)
      return
    }
    setError(null)
    onApply(draft)
  }

  function clear() {
    setDraft(emptyCatalogFilters)
    setError(null)
    onApply(emptyCatalogFilters)
  }

  return <form className="catalog-filter-form" aria-label={text.title} onSubmit={apply}>
    <details className="catalog-filter-panel" open={expanded}
      onToggle={(event: SyntheticEvent<HTMLDetailsElement>) => setExpanded(event.currentTarget.open)}>
      <summary>{text.title}</summary>
      <div className="catalog-filter-fields">
        <label>
          <span>{text.size}</span>
          <select aria-label={text.size} value={draft.size} onChange={event => update('size', event.target.value)}>
            <option value="">{text.allSizes}</option>
            {sizeOptions.map(size => <option key={size} value={size}>{size}</option>)}
          </select>
        </label>
        <label className="catalog-filter-stock">
          <input type="checkbox" checked={draft.inStock} onChange={event => update('inStock', event.target.checked)} />
          <span>{text.inStock}</span>
        </label>
        <label>
          <span>{text.minPrice}</span>
          <input aria-label={text.minPrice} type="text" inputMode="decimal" autoComplete="off"
            value={draft.minPrice} onChange={event => update('minPrice', event.target.value)} />
        </label>
        <label>
          <span>{text.maxPrice}</span>
          <input aria-label={text.maxPrice} type="text" inputMode="decimal" autoComplete="off"
            value={draft.maxPrice} onChange={event => update('maxPrice', event.target.value)} />
        </label>
        <div className="catalog-filter-actions">
          <button type="submit">{text.apply}</button>
          <button type="button" onClick={clear}>{text.clear}</button>
        </div>
        <p className="catalog-filter-count" role="status" aria-live="polite">{text.results(resultCount)}</p>
        {error && <p className="catalog-filter-error" role="alert">{error}</p>}
      </div>
    </details>
  </form>
}
