export type Offer = { id: string; sellerId: string; seller: string; priceMinor: number; stock: number; version: number; onHand?: number }
export type ProductMeasurement = { key: string; labelTr: string; labelEn: string; value: number; unit: string }
export type Variant = { id: string; label: string; offers: Offer[]; measurements?: ProductMeasurement[] }
export type ProductImage = { id: string; url: string; altText: string; sortOrder: number }
export type Product = {
  id: string; slug: string; name: string; category: string; variants: Variant[]; images: ProductImage[]
  color?: string | null; material?: string | null; description?: string | null; measurementMethod?: string | null
}
export type ProductText = {
  name: string; category: string; color?: string | null; material?: string | null
  description?: string | null; measurementMethod?: string | null
}
export type DraftVariant = { id: string; label: string; active: boolean; measurements?: ProductMeasurement[] | null }
export type ProductDraftContent = {
  slug: string
  translations: Record<'tr' | 'en', ProductText>
  variants: DraftVariant[]
  images: ProductImage[]
}
export type AdminProduct = {
  id: string
  status: 'draft' | 'published' | 'archived'
  published: ProductDraftContent | null
  draft: ProductDraftContent | null
}
export type Session = {
  id: string | null
  role: 'Admin' | 'Seller' | 'Customer' | 'SellerApplicant' | null
  name: string | null
  sellerId?: string | null
  sellerStatus?: 'Pending' | 'Approved' | 'Rejected' | 'Suspended' | null
  adminGrants?: Array<{ capability: string; scopeType: string; scopeId: string }>
}

export function hasAdminCapability(session: Session, capability: string) {
  return session.adminGrants?.some(grant => grant.capability === capability) ?? false
}

export function hasAdminGrant(session: Session, capability: string, scopeType: string, scopeId: string) {
  return session.adminGrants?.some(grant => grant.capability === capability &&
    (grant.scopeType === 'global' && grant.scopeId === '*' ||
      grant.scopeType === scopeType && grant.scopeId === scopeId)) ?? false
}

export function hasGlobalAdminGrant(session: Session, capability: string) {
  return session.adminGrants?.some(grant => grant.capability === capability &&
    grant.scopeType === 'global' && grant.scopeId === '*') ?? false
}
export const visitor: Session = { id: null, role: null, name: null }
export const money = new Intl.NumberFormat('tr-TR', { style: 'currency', currency: 'TRY' })

export class ApiError extends Error {
  constructor(message: string, readonly code?: string) { super(message) }
}

export async function request(path: string, method: string, body?: unknown,
  options: { headers?: Record<string, string>; signal?: AbortSignal } = {}) {
  const response = await fetch('/api/v1/' + path, {
    method,
    headers: { 'Content-Type': 'application/json', 'X-Moda-Request': '1', ...options.headers },
    signal: options.signal,
    body: body === undefined ? undefined : JSON.stringify(body),
  })
  if (!response.ok) {
    const messages: Record<number, string> = {
      400: 'Check the values and try again.',
      401: 'Check your sign-in details and verify your email.',
      403: 'Your account cannot perform this action.',
      404: 'The requested record could not be found.',
      409: 'This record changed or already exists. Refresh the catalog before retrying.',
    }
    const detail = await response.json().catch(() => null)
    throw new ApiError(messages[response.status] ?? 'The service is unavailable. Please try again.', detail?.code)
  }
  return response
}
