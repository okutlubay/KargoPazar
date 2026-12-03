/**
 * Public (no session) backend endpoints used by the landing page (docs/BACKEND.md).
 *
 *   getPricingConfig() -> { carriers (no cost fields), countries, zipCity }
 *   getQuote({ mode: 'domestic'|'firstMile', hubs?, origin?, zip, state, pkg, plan }) -> sell price quotes
 *     domestic: { quotes: { NJ01: Quote[], LA01: Quote[] } }
 *     firstMile: { direct: FirstMile, packages: { NJ01: { firstMile: FirstMile, quotes: Quote[] }, LA01: {...} } }
 *     (prices are computed on the server; tariffs, markups and agreements never reach the browser)
 *   createLead({ name, email, company, phone, message, ... }) -> { id }
 *   getPublicFx() -> { base: 'USD', rates: { TRY, EUR, GBP }, asOf: 'YYYY-MM-DD', source: 'TCMB' }
 *   emailLead(lead) -> e-mails the contact request through Web3Forms (VITE_WEB3FORMS_KEY). The key only
 *     points at the recipient registered on web3forms.com; the address itself never reaches the browser.
 *     Without a key it resolves to null and does nothing.
 *
 * All reject on network errors, timeouts and non 2xx responses.
 * Plain JS (no Vue) so it stays tiny in the landing bundle.
 */
export const API_BASE = String(import.meta.env.VITE_API_BASE_URL || '/api').replace(/\/+$/, '')

async function call(method, path, body, timeout = 6000) {
  const ctrl = new AbortController()
  const timer = setTimeout(() => ctrl.abort(), timeout)
  try {
    const res = await fetch(API_BASE + path, {
      method,
      headers: body === undefined ? { Accept: 'application/json' } : { Accept: 'application/json', 'Content-Type': 'application/json' },
      body: body === undefined ? undefined : JSON.stringify(body),
      signal: ctrl.signal,
    })
    const text = await res.text().catch(() => '')
    let data = null
    if (text) { try { data = JSON.parse(text) } catch { data = null } }
    if (!res.ok) {
      const err = new Error(data?.message || `HTTP ${res.status}`)
      err.code = data?.code || `HTTP_${res.status}`
      err.status = res.status
      throw err
    }
    return data
  } finally {
    clearTimeout(timer)
  }
}

export const getPricingConfig = () => call('GET', '/public/pricing-config')
export const getPublicFx = () => call('GET', '/public/fx', undefined, 4000)
export const createLead = (lead) => call('POST', '/public/leads', lead, 10000)
export const getQuote = (req) => call('POST', '/public/quote', req, 8000)

const WEB3FORMS_KEY = String(import.meta.env.VITE_WEB3FORMS_KEY || '').trim()

export async function emailLead(lead) {
  if (!WEB3FORMS_KEY) return null
  const ctrl = new AbortController()
  const timer = setTimeout(() => ctrl.abort(), 10000)
  try {
    const res = await fetch('https://api.web3forms.com/submit', {
      method: 'POST',
      headers: { Accept: 'application/json', 'Content-Type': 'application/json' },
      body: JSON.stringify({
        access_key: WEB3FORMS_KEY,
        subject: `[KargoPazar] Yeni talep: ${lead.topic || 'iletişim'} – ${lead.name}`,
        from_name: 'KargoPazar',
        replyto: lead.email,
        Ad: lead.name,
        'E-posta': lead.email,
        'Şirket': lead.company || '-',
        Konu: lead.topic || '-',
        Dil: lead.lang || '-',
        Mesaj: lead.message || '',
      }),
      signal: ctrl.signal,
    })
    const data = await res.json().catch(() => null)
    if (!res.ok || !data?.success) throw new Error(data?.message || `HTTP ${res.status}`)
    return data
  } finally {
    clearTimeout(timer)
  }
}
