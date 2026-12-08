import { apiData } from './scripts/lib/devApi.mjs'

for (const po of ['BE12453', 'POC-26092356', 'BH03553', 'CC46070', 'BE14326']) {
  const a = await apiData(`/api/supply-fact-trace?sourceDocumentNo=${po}&take=500`)
  const al = Array.isArray(a) ? a : a?.items ?? []
  const b = await apiData(`/api/supply-fact-trace?sourceDocumentNo=${po}&activeOnly=true&take=500`)
  const bl = Array.isArray(b) ? b : b?.items ?? []
  const act = {}
  for (const r of al) act[r.isActive] = (act[r.isActive] || 0) + 1
  const whs = [...new Set(al.map((r) => r.warehouseCode))]
  console.log(
    po,
    'all=' + al.length,
    'activeOnly=' + bl.length,
    'isActive分布=' + JSON.stringify(act),
    '仓=' + JSON.stringify(whs),
    '料数=' + new Set(al.map((r) => r.materialCode)).size
  )
}
