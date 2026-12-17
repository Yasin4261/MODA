export function readCatalogSearch(search: string): string {
  return new URLSearchParams(search).get('q')?.trim() ?? ''
}

export function writeCatalogSearch(search: string, query: string): string {
  const params = new URLSearchParams(search)
  const value = query.trim()
  if (value) params.set('q', value)
  else params.delete('q')
  return params.toString()
}
