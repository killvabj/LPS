import { apiData } from './scripts/lib/devApi.mjs'

for (const po of ['BE12453', 'POC-26092356', 'BH03553', 'CC46070']) {
  const r = await apiData(
    `/api/supply-fact-trace?sourceType=SUPPLY_PIPELINE&sourceDocumentNo=${po}&take=200`
  )
  const list = Array.isArray(r) ? r : r?.items ?? []
  const wh = {}
  for (const x of list) if (x.warehouseCode) wh[x.warehouseCode] = (wh[x.warehouseCode] || 0) + 1
  console.log(po, 'rows=' + list.length, 'warehouses=', JSON.stringify(wh))
  if (list[0]) console.log('   sample=', JSON.stringify(list[0]).slice(0, 300))
}

const d = await apiData('/api/governance-query/warehouses')
const wd = Array.isArray(d) ? d : d?.items ?? []
console.log('仓库字典条数=', wd.length, '样例=', JSON.stringify(wd.slice(0, 3)))
const hit = wd.filter((w) => ['990102', '990109', '980105', '980107'].includes(w.code))
console.log('字典里命中的仓=', JSON.stringify(hit))
