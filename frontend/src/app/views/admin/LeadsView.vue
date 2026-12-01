<script setup>
// Landing contact requests (server table `leads`), read only. Platform administrator only: the rows
// are real visitors' personal data, so they never come from or go into the demo state.
import { ref, computed, onMounted } from 'vue'
import Icon from '@/components/Icon.vue'
import PageHeader from '@/app/components/PageHeader.vue'
import Card from '@/app/components/Card.vue'
import DataTable from '@/app/components/DataTable.vue'
import FilterBar from '@/app/components/FilterBar.vue'
import KpiCard from '@/app/components/KpiCard.vue'
import DateTime from '@/app/components/DateTime.vue'
import Drawer from '@/app/components/Drawer.vue'
import CopyButton from '@/app/components/CopyButton.vue'
import { toast } from '@/app/components/toast.js'
import { useI18n } from '@/app/i18n/index.js'
import { listLeads } from '@/app/api/leads.js'
import { errorText } from '@/app/components/settings/util.js'

const { t, fmt } = useI18n()
const loading = ref(true)
const rows = ref([])
const search = ref('')
const filters = ref({ topic: [] })
const selected = ref(null)
const drawerOpen = ref(false)

async function load(manual = false) {
  loading.value = true
  try {
    rows.value = await listLeads()
    if (manual) toast.success(t('admin.leads.refreshed'))
  } catch (e) { toast.error(errorText(e, 'admin')) } finally { loading.value = false }
}
onMounted(() => load())

const TOPICS = ['early_access', 'demo', 'pricing', 'integration', 'partnership']
const topicLabel = k => (k && TOPICS.includes(k) ? t('admin.leads.topics.' + k) : (k || t('admin.leads.topics.none')))
const chips = computed(() => {
  const keys = [...new Set(rows.value.map(r => r.topic ?? ''))].sort((a, b) => (TOPICS.indexOf(a) + 1 || 99) - (TOPICS.indexOf(b) + 1 || 99))
  return [{ key: 'topic', label: t('admin.leads.topic'), options: keys.map(k => ({ value: k, label: topicLabel(k), count: rows.value.filter(r => (r.topic ?? '') === k).length })) }]
})
const filtered = computed(() => {
  const q = search.value.trim().toLowerCase()
  return rows.value.filter(r => {
    if (filters.value.topic?.length && !filters.value.topic.includes(r.topic ?? '')) return false
    if (q && ![r.id, r.name, r.email, r.company, r.phone, r.message].join(' ').toLowerCase().includes(q)) return false
    return true
  })
})
const hasFilters = computed(() => !!search.value || !!filters.value.topic?.length)
function clear() { search.value = ''; filters.value = { topic: [] } }

const columns = computed(() => [
  { key: 'createdAt', label: t('admin.leads.date'), sortable: true },
  { key: 'name', label: t('admin.leads.person'), sortable: true },
  { key: 'email', label: t('admin.leads.email'), sortable: true, hideBelow: 'md' },
  { key: 'topic', label: t('admin.leads.topic'), sortable: true, sortValue: r => topicLabel(r.topic) },
  { key: 'message', label: t('admin.leads.message'), hideBelow: 'lg' },
])
const DAY = 864e5
const kpis = computed(() => {
  const now = Date.now()
  const within = d => rows.value.filter(r => now - new Date(r.createdAt).getTime() <= d * DAY).length
  return { total: rows.value.length, last7: within(7), last30: within(30), early: rows.value.filter(r => r.topic === 'early_access').length }
})

function open(r) { selected.value = r; drawerOpen.value = true }
const mailto = r => `mailto:${r.email}?subject=${encodeURIComponent(t('admin.leads.replySubject', { id: r.id }))}`
</script>

<template>
  <div class="page">
    <PageHeader :title="t('nav.adminLeads')" :subtitle="t('admin.leads.subtitle')">
      <template #actions>
        <button class="btn btn-ghost" :disabled="loading" data-testid="leads-refresh" @click="load(true)"><Icon name="refresh" :size="14" />{{ t('admin.leads.refresh') }}</button>
      </template>
    </PageHeader>

    <div class="grid-kpi">
      <KpiCard :label="t('admin.leads.kpiTotal')" :value="loading ? '' : fmt.number(kpis.total)" :loading="loading" icon="mail" />
      <KpiCard :label="t('admin.leads.kpi7')" :value="loading ? '' : fmt.number(kpis.last7)" :loading="loading" icon="clock" />
      <KpiCard :label="t('admin.leads.kpi30')" :value="loading ? '' : fmt.number(kpis.last30)" :loading="loading" icon="calendar" />
      <KpiCard :label="t('admin.leads.kpiEarly')" :value="loading ? '' : fmt.number(kpis.early)" :loading="loading" icon="star" />
    </div>

    <div class="callout neutral mt"><Icon name="lock" :size="14" />{{ t('admin.leads.privacy') }}</div>

    <Card padding="none" class="mt">
      <div class="fb"><FilterBar v-model:search="search" v-model:filters="filters" :chips="chips" :search-placeholder="t('admin.leads.searchPh')" @clear="clear" /></div>
      <DataTable :columns="columns" :rows="filtered" :loading="loading" :filtered="hasFilters" storage-key="admin-leads"
        :default-sort="{ key: 'createdAt', dir: 'desc' }" :empty-title="t('admin.leads.empty')" :empty-desc="t('admin.leads.emptyDesc')" empty-icon="mail"
        :aria-label="t('nav.adminLeads')" @clear-filters="clear" @row-click="open">
        <template #cell-createdAt="{ value }"><DateTime :value="value" mode="absolute" /></template>
        <template #cell-name="{ row }">
          <div class="nm"><strong>{{ row.name }}</strong><span v-if="row.company" class="sub">{{ row.company }}</span></div>
        </template>
        <template #cell-email="{ value }"><span class="mono xs">{{ value }}</span></template>
        <template #cell-topic="{ row }"><span class="tag" :class="{ 'tag-accent': row.topic === 'early_access' }">{{ topicLabel(row.topic) }}</span></template>
        <template #cell-message="{ value }"><span class="msg muted">{{ value || '-' }}</span></template>
      </DataTable>
    </Card>

    <Drawer v-model:open="drawerOpen" :title="selected?.name ?? ''" :subtitle="selected ? `#${selected.id} · ${topicLabel(selected.topic)}` : ''" width="560px">
      <div v-if="selected" class="stack-lg">
        <dl class="kv">
          <dt>{{ t('admin.leads.date') }}</dt><dd><DateTime :value="selected.createdAt" mode="absolute" /></dd>
          <dt>{{ t('admin.leads.email') }}</dt><dd class="row"><a :href="mailto(selected)" class="mono">{{ selected.email }}</a><CopyButton :text="selected.email" size="xs" /></dd>
          <dt>{{ t('admin.leads.company') }}</dt><dd>{{ selected.company || '-' }}</dd>
          <dt>{{ t('admin.leads.phone') }}</dt><dd class="row"><span class="mono">{{ selected.phone || '-' }}</span><CopyButton v-if="selected.phone" :text="selected.phone" size="xs" /></dd>
          <dt>{{ t('admin.leads.topic') }}</dt><dd>{{ topicLabel(selected.topic) }}</dd>
          <dt>{{ t('admin.leads.lang') }}</dt><dd>{{ (selected.lang || '-').toUpperCase() }}</dd>
          <dt>{{ t('admin.leads.source') }}</dt><dd>{{ selected.source || '-' }}</dd>
        </dl>
        <div>
          <div class="lbl">{{ t('admin.leads.message') }}</div>
          <p class="full-msg">{{ selected.message || t('admin.leads.noMessage') }}</p>
        </div>
      </div>
      <template #footer>
        <a v-if="selected" class="btn btn-ghost" :href="mailto(selected)"><Icon name="mail" :size="14" />{{ t('admin.leads.reply') }}</a>
        <span class="grow" />
        <button class="btn btn-primary" @click="drawerOpen = false">{{ t('common.close') }}</button>
      </template>
    </Drawer>
  </div>
</template>

<style scoped>
.mt { margin-top: 16px; }
.fb { padding: 14px 16px; border-bottom: 1px solid var(--line-1); }
.nm { display: flex; flex-direction: column; min-width: 0; }
.sub { font-size: 11.5px; color: var(--ink-3); }
.msg { display: block; max-width: 360px; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.row { display: flex; align-items: center; gap: 6px; }
.lbl { font-size: 12px; color: var(--ink-3); margin-bottom: 6px; }
.full-msg { white-space: pre-wrap; word-break: break-word; margin: 0; padding: 12px; border: 1px solid var(--line-1); border-radius: 10px; background: var(--bg-2, transparent); }
.grow { flex: 1; }
</style>
