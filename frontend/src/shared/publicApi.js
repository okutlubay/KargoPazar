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
 *   emailLead(lead) -> e-mails the contact request to LEAD_EMAIL via FormSubmit (no server setup;
 *     the very first request sends an activation link to that address, which must be clicked once)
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

/** Where landing contact requests are e-mailed (FormSubmit). */
export const LEAD_EMAIL = 'onur@youparcel.com'

export async function emailLead(lead) {
  const ctrl = new AbortController()
  const timer = setTimeout(() => ctrl.abort(), 10000)
  try {
    const res = await fetch(`https://formsubmit.co/ajax/${LEAD_EMAIL}`, {
      method: 'POST',
      headers: { Accept: 'application/json', 'Content-Type': 'application/json' },
      body: JSON.stringify({
        _subject: `[KargoPazar] Yeni talep: ${lead.topic || 'iletişim'} – ${lead.name}`,
        _template: 'table',
        _captcha: 'false',
        name: lead.name,
        email: lead.email,
        company: lead.company || '-',
        topic: lead.topic || '-',
        lang: lead.lang || '-',
        message: lead.message || '',
      }),
      signal: ctrl.signal,
    })
    const data = await res.json().catch(() => null)
    if (!res.ok || String(data?.success) !== 'true') throw new Error(data?.message || `HTTP ${res.status}`)
    return data
  } finally {
    clearTimeout(timer)
  }
}
