// Platform provider (legal entity behind KargoPazar). Single source for the landing page,
// legal texts, the panel About section and the service provider block of PDF invoices.
export const PLATFORM_COMPANY = Object.freeze({
  brand: 'KargoPazar',
  legalName: 'FENECE YAZILIM DANIŞMANLIK VE TİCARET LİMİTED ŞİRKETİ',
  address: {
    line1: '18 Mart Cad. Tekke Mah. Çardak Beldesi',
    district: 'Lapseki',
    city: 'Çanakkale',
    country: { tr: 'Türkiye', en: 'Türkiye' },
  },
  /** One line address: "18 Mart Cad. Tekke Mah. Çardak Beldesi, Lapseki / Çanakkale / Türkiye" */
  addressLine: '18 Mart Cad. Tekke Mah. Çardak Beldesi, Lapseki / Çanakkale / Türkiye',
  /** Office (R&D) address; the address above is the registered one (tax, invoices, legal texts). */
  office: {
    name: 'Çanakkale Teknopark',
    line1: 'Teknopark Yerleşkesi, Sarıcaeli',
    zip: '17100',
    district: 'Çanakkale Merkez',
    city: 'Çanakkale',
  },
  officeLine: 'Çanakkale Teknopark, Teknopark Yerleşkesi, Sarıcaeli, 17100 Çanakkale Merkez / Çanakkale / Türkiye',
  phone: '+90 532 557 74 64',
  email: 'info@fenece.com',
  taxOffice: 'Lapseki Malmüdürlüğü',
  taxId: '3852045917',
  web: 'kargopazar.com',
})

/**
 * There is no self-serve signup: visitors request early access on the landing contact form
 * and the team opens the account. Used by the landing CTAs and the panel /signup redirect.
 */
export const EARLY_ACCESS_URL = '/?topic=early_access#contact'

/** "Vergi Dairesi: Lapseki Malmüdürlüğü · VKN: 3852045917" (TR) / "Tax office: ... · Tax ID (VKN): ..." (EN) */
export function taxLine(lang = 'tr', c = PLATFORM_COMPANY) {
  return lang === 'en'
    ? `Tax office: ${c.taxOffice} · Tax ID (VKN): ${c.taxId}`
    : `Vergi Dairesi: ${c.taxOffice} · VKN: ${c.taxId}`
}

/** Single line postal address of a company record { line1, district, city, zip, country }. */
export function formatAddress(a) {
  if (!a) return ''
  if (typeof a === 'string') return a
  const cityPart = [a.district, a.city].filter(Boolean).join(' / ')
  const zipCity = [a.zip, cityPart].filter(Boolean).join(' ')
  const country = a.country === 'TR' ? 'Türkiye' : a.country
  return [a.line1, a.line2, zipCity, country].filter(Boolean).join(', ')
}
