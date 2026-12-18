export const caseReferencePattern = '(?!.*[0-9](?:[._\\x2d]?[0-9]){11})[A-Za-z0-9][A-Za-z0-9._\\x2d]{1,62}[A-Za-z0-9]'

export const copy = {
  tr: {
    title: 'Müşteri desteği', lead: 'Yalnızca vaka kaydı bulunan hesaplarda gerekli bilgiyi açın ve erişim değişikliklerini gerekçelendirin.',
    search: 'Müşteri ara', query: 'Ad, e-posta, telefon veya hesap kimliği', status: 'Durum', any: 'Tüm durumlar', active: 'Aktif', suspended: 'Askıda',
    caseRef: 'Destek vaka referansı', reason: 'Erişim gerekçesi', limit: 'Sonuç sayısı', submit: 'Ara', direct: 'Müşteri kimliğiyle aç',
    loading: 'Müşteri bilgileri yükleniyor…', results: 'Arama sonuçları', empty: 'Eşleşen müşteri bulunamadı.', details: 'Müşteri bilgileri',
    email: 'E-posta', phone: 'Telefon', emailConfirmed: 'E-posta doğrulandı', phoneConfirmed: 'Telefon doğrulandı',
    statusLabel: 'Hesap durumu', suspend: 'Hesabı askıya al', restore: 'Hesabı yeniden etkinleştir', view: 'Vaka kapsamında aç',
    saved: 'Hesap durumu güncellendi.', denied: 'Bu müşteri için gerekli kapsamlı yetkiniz yok.', required: 'Arama için en az 3 karakter; vaka referansı ve en az 5 karakter gerekçe girin.',
    failure: 'İşlem tamamlanamadı. Vaka bilgilerini ve yetki kapsamını kontrol edin.', noSearch: 'Arama yetkiniz yok. Yetkiliyseniz müşteri kimliğini doğrudan deneyin.',
  },
  en: {
    title: 'Customer support', lead: 'Open only the details needed for a case and give a reason for account access changes.',
    search: 'Find a customer', query: 'Name, email, phone, or account ID', status: 'Status', any: 'Any status', active: 'Active', suspended: 'Suspended',
    caseRef: 'Support case reference', reason: 'Access reason', limit: 'Result limit', submit: 'Search', direct: 'Open by customer ID',
    loading: 'Loading customer details…', results: 'Search results', empty: 'No customers matched this search.', details: 'Customer details',
    email: 'Email', phone: 'Phone', emailConfirmed: 'Email confirmed', phoneConfirmed: 'Phone confirmed',
    statusLabel: 'Account status', suspend: 'Suspend account', restore: 'Reactivate account', view: 'Open for this case',
    saved: 'Account status updated.', denied: 'You do not have the required scope for this customer.', required: 'Enter at least 3 search characters, a case reference, and a reason with at least 5 characters.',
    failure: 'Could not complete the action. Check the case details and permission scope.', noSearch: 'You cannot search customers. If authorized, try a customer ID directly.',
  },
} as const
