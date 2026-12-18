export type PaymentException = {
  attemptId: string
  orderId: string
  provider: string
  status: 'reconciliation_required'
  amountMinor: number
  currency: string
  capturedAt: string
  updatedAt: string
  eventId: string | null
  rejectionCode: string | null
}

export type PaymentExceptionPage = { items: PaymentException[]; nextCursor: string | null; limit: number }

export const copy = {
  tr: {
    title: 'Ödeme inceleme kuyruğu',
    lead: 'Yalnızca yerel simülatörde uzlaştırma bekleyen kayıtları inceleyin.',
    badge: 'YEREL SİMÜLATÖR · SALT OKUNUR',
    warning: 'Bu liste para hareketi başlatmaz. Tahsilat, iade, serbest bırakma veya hakediş işlemi yapamaz.',
    caseReference: 'Destek vaka referansı', reason: 'İnceleme nedeni', load: 'Kayıtları getir', more: 'Daha eski kayıtları getir',
    casePrivacy: 'Opak bir vaka kimliği kullanın; müşteri veya ödeme verisi yazmayın. Ayraçlarla yazılsa bile 12 veya daha fazla rakam kabul edilmez.',
    lateCaptureReview: 'Geç tahsilat incelemesi',
    loading: 'Ödeme kayıtları yükleniyor…', empty: 'İnceleme bekleyen ödeme kaydı yok.',
    failure: 'Kayıtlar yüklenemedi. Yetkiyi ve vaka bilgilerini kontrol edip yeniden deneyin.',
    attempt: 'Ödeme denemesi', order: 'Sipariş', provider: 'Sağlayıcı', providerValue: 'Yerel simülatör',
    status: 'Durum', statusValue: 'Uzlaştırma bekliyor', amount: 'Tutar',
    capturedAt: 'Tahsilat bildirimi', updatedAt: 'Son güncelleme', event: 'Olay kimliği', reasonCode: 'İnceleme nedeni',
    required: '3–64 karakterli, ayraçlarla ayrılmış olsa bile 12 veya daha fazla rakam içermeyen bir vaka referansı seçin.',
  },
  en: {
    title: 'Payment review queue',
    lead: 'Review only local simulator records that need reconciliation.',
    badge: 'LOCAL SIMULATOR · READ ONLY',
    warning: 'This list cannot move money. It cannot capture, refund, release, or pay out funds.',
    caseReference: 'Support case reference', reason: 'Review reason code', load: 'Load records', more: 'Load older records',
    casePrivacy: 'Use an opaque case reference; do not include customer or payment data. Sequences of 12 or more digits are rejected, even with separators.',
    lateCaptureReview: 'Late capture review',
    loading: 'Loading payment records…', empty: 'No payment records need review.',
    failure: 'Could not load records. Check the grant and case details, then try again.',
    attempt: 'Payment attempt', order: 'Order', provider: 'Provider', providerValue: 'Local simulator',
    status: 'Status', statusValue: 'Reconciliation required', amount: 'Amount',
    capturedAt: 'Capture reported', updatedAt: 'Last updated', event: 'Event ID', reasonCode: 'Review reason code',
    required: 'Enter a 3–64 character case reference without sequences of 12 or more digits, even with separators.',
  },
} as const
