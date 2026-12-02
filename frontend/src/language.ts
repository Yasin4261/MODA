import { createContext, useContext } from 'react'

export type Language = 'tr' | 'en'
export const LanguageContext = createContext<Language>('tr')
const turkish: Record<string, string> = {
  "Edit offer for": "Teklifi düzenle ·",
  "Catalog": "Katalog",
  "Main navigation": "Ana menü",
  "Admin": "Yönetici",
  "Seller": "Satıcı",
  "Staff sign in": "Personel girişi",
  "Seller offers": "Satıcı teklifleri",
  "Product": "Ürün",
  "Product catalog": "Ürün kataloğu",
  "Compare prices and availability by size across boutiques.": "Seçtiğiniz bedende hangi butikte stok olduğunu görün, fiyatları karşılaştırın.",
  "Sign in with your boutique or admin account.": "Butik veya yönetici hesabınızla giriş yapın.",
  "Search products": "Ürün ara",
  "Sign in as an admin": "Yönetici olarak giriş yap",
  "Sign in as a seller": "Satıcı olarak giriş yap",
  "My offers": "Tekliflerim",
  "Find products": "Ürün bul",
  "Loading products…": "Ürünler yükleniyor…",
  "Catalog unavailable.": "Kataloğa şu anda ulaşılamıyor.",
  "Try again": "Tekrar dene",
  "No matching products.": "Eşleşen ürün bulunamadı.",
  "Photo unavailable": "Fotoğraf yok",
  "Size": "Beden",
  "No offers yet.": "Henüz teklif yok.",
  "No offers yet": "Henüz teklif yok",
  "Out of stock": "Tükendi",
  "From": "Başlangıç fiyatı",
  "boutique": "butik",
  "boutiques": "butik",
  "available": "adet stokta",
  "Sign out": "Çıkış yap",
  "Account": "Hesap",
  "Password": "Şifre",
  "Sign in": "Giriş yap",
  "Publish a product": "Ürün yayımla",
  "Product name": "Ürün adı",
  "URL slug": "URL kısa adı",
  "Category": "Kategori",
  "Sizes, separated by commas": "Bedenler (virgülle ayırın)",
  "Publish": "Yayımla",
  "Price (TRY)": "Fiyat (TL)",
  "Stock": "Stok",
  "Update offer": "Teklifi güncelle",
  "Add offer": "Teklif ekle",
  "Request failed.": "İstek başarısız oldu.",
  "Product published.": "Ürün yayımlandı.",
  "Offer saved.": "Teklif kaydedildi.",
  "Check the values and try again.": "Değerleri kontrol edip tekrar deneyin.",
  "Sign in with a valid boutique or admin account.": "Geçerli bir butik veya yönetici hesabıyla giriş yapın.",
  "Your account cannot perform this action.": "Bu işlem için yetkiniz yok.",
  "This record changed or already exists. Refresh the catalog before retrying.": "Kayıt değişmiş veya zaten mevcut. Kataloğu yenileyip tekrar deneyin.",
  "The service is unavailable. Please try again.": "Hizmete ulaşılamıyor. Lütfen tekrar deneyin."
}

export function useText() {
  const language = useContext(LanguageContext)
  return (text: string) => language === 'tr' && Object.prototype.hasOwnProperty.call(turkish, text) ? turkish[text] : text
}
