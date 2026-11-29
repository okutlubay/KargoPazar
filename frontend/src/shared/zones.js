/**
 * US zone tables (no tariff data), shared by the rate engine and the landing page.
 * The landing imports this file instead of rateEngine.js so no cost or markup data
 * reaches its bundle: landing prices come from POST /api/public/quote.
 * Plain JS (no Vue) so Node can import it too.
 */

/** zoneTable[hub][first digit of destination ZIP] -> zone 2..8 */
export const ZONE_TABLE = {
  NJ01: [2, 2, 3, 4, 5, 6, 6, 7, 8, 8],
  LA01: [8, 8, 8, 7, 7, 6, 5, 5, 4, 2],
}

/**
 * Refinements on top of the first digit table (ZIP3 ranges, inclusive).
 * Alaska and Hawaii are always zone 8; Oregon / Washington are zone 4 from LA01.
 */
export const ZONE_OVERRIDES = [
  { from: 967, to: 968, zone: 8 },
  { from: 995, to: 999, zone: 8 },
  { hub: 'LA01', from: 970, to: 994, zone: 4 },
]

export function zoneFor(hub, toZip, zoneTable = ZONE_TABLE) {
  const digits = String(toZip || '').replace(/\D/g, '')
  if (!digits) return 5
  const table = zoneTable[hub] || ZONE_TABLE[hub]
  if (!table) return 5
  const zip3 = digits.length >= 3 ? parseInt(digits.slice(0, 3), 10) : null
  if (zip3 != null) {
    for (const o of ZONE_OVERRIDES) {
      if ((!o.hub || o.hub === hub) && zip3 >= o.from && zip3 <= o.to) return o.zone
    }
  }
  const z = table[parseInt(digits[0], 10)]
  return z == null ? 5 : z
}

export function zoneGroup(zone) {
  if (typeof zone === 'string') return zone
  if (zone <= 4) return 'near'
  if (zone <= 6) return 'mid'
  return 'far'
}

export function round2(n) {
  return Math.round((Number(n) + Number.EPSILON) * 100) / 100
}
