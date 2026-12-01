// Landing contact requests for the platform administrator (server table `leads`, not demo state).
//
//   listLeads() -> [{ id, name, email, company, phone, message, createdAt (ISO UTC), topic, lang, source }]
//     GET /api/admin/leads, newest first; FORBIDDEN (403) for any account other than the platform admin.
import { http } from './http.js'

export async function listLeads(limit = 500) {
  const rows = await http.get(`/admin/leads?limit=${encodeURIComponent(limit)}`)
  return Array.isArray(rows) ? rows : []
}
