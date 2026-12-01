export type Offer = { id: string; sellerId: string; seller: string; priceMinor: number; stock: number; version: number }
export type Variant = { id: string; label: string; offers: Offer[] }
export type Product = { id: string; slug: string; name: string; category: string; variants: Variant[] }
export type Session = { id: string | null; role: 'Admin' | 'Seller' | null; name: string | null }
export const visitor: Session = { id: null, role: null, name: null }
export const money = new Intl.NumberFormat('tr-TR', { style: 'currency', currency: 'TRY' })

export async function request(path: string, method: string, body?: unknown) {
  const response = await fetch('/api/v1/' + path, {
    method,
    headers: { 'Content-Type': 'application/json', 'X-Moda-Request': '1' },
    body: body === undefined ? undefined : JSON.stringify(body),
  })
  if (!response.ok) {
    const messages: Record<number, string> = {
      400: 'Check the values and try again.',
      401: 'Sign in with a valid boutique or admin account.',
      403: 'Your account cannot perform this action.',
      409: 'This record changed or already exists. Refresh the catalog before retrying.',
    }
    throw new Error(messages[response.status] ?? 'The service is unavailable. Please try again.')
  }
  return response
}
