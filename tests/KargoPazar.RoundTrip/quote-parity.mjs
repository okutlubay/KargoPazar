// Browser rate engine reference for the server quote port (backend RateEngine.cs).
// Usage: node quote-parity.mjs --in=<file.json>
//   file = { carriers, rateCards, cases: [{ mode, hubs?, origin?, zip, state, pkg, plan }] }
// Prints one result per case, computed exactly like the landing did before prices moved to
// the server (App.vue quoteDomestic / quoteFirstMile, calcCompare.js landingPackages):
//   domestic  -> { quotes: { HUB: [{ key, total, sellPrice, etaDays, billableLb, zone, onTimePct }] } }
//   firstMile -> { direct: { total, etaDays, destHub }, packages: { HUB: { firstMile, customsFee, quotes } } }
import { readFileSync } from 'node:fs'
import { rateShop, firstMileQuote, zoneFor, round2 } from '../../frontend/src/shared/rateEngine.js'

const arg = process.argv.find((a) => a.startsWith('--in='))
const input = JSON.parse(readFileSync(arg.slice(5), 'utf8'))
// Landing visitors: no customer card, no dynamic override (pricing-config never sent them).
const rateCards = { ...input.rateCards, customerCards: [], dynamicOverrides: [] }
const carriers = input.carriers
const now = new Date()
const pick = (q) => ({ key: q.key, total: q.total, sellPrice: q.sellPrice, etaDays: q.etaDays, billableLb: q.billableLb, zone: q.zone, onTimePct: q.onTimePct })
const shop = (hub, c) => rateShop({ carriers, hub, toZip: c.zip, toState: c.state, pkg: c.pkg, residential: true, declaredValue: 0, insured: false, plan: c.plan, rateCards, now })

const out = input.cases.map((c) => {
  if (c.mode === 'firstMile') {
    const { pkg } = c
    const weightKg = round2(pkg.weightLb / 2.20462)
    const cm3 = pkg.lengthIn * pkg.widthIn * pkg.heightIn * 16.387064
    const hub = zoneFor('LA01', c.zip) < zoneFor('NJ01', c.zip) ? 'LA01' : 'NJ01'
    const d = firstMileQuote({ origin: c.origin, weightKg, parcels: 1, volumetricKg: round2(cm3 / 5000), destHub: hub, handover: 'dropoff', lastMile: 'direct', toZip: c.zip, toState: c.state, pkg, carriers, rateCards, plan: c.plan, now })
    const packages = {}
    for (const h of ['NJ01', 'LA01']) {
      const fm = firstMileQuote({ origin: c.origin, weightKg, parcels: 1, volumetricKg: round2(cm3 / 6000), destHub: h, handover: 'dropoff', lastMile: 'store', rateCards, plan: c.plan, now })
      packages[h] = { firstMile: round2(fm.pickup + fm.consolidation + fm.airFreight), customsFee: fm.customsFee, quotes: shop(h, c).map(pick) }
    }
    return { direct: { total: d.total, etaDays: d.etaDays, destHub: hub }, packages }
  }
  const quotes = {}
  for (const h of c.hubs) quotes[h] = shop(h, c).map(pick)
  return { quotes }
})
process.stdout.write(JSON.stringify(out))
