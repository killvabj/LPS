import { apiData } from './scripts/lib/devApi.mjs'

const PV = 999692
const groups = await apiData(
  `/api/pegging-trace/supplies?planVersionId=${PV}&supplyType=PIPELINE&take=50`
)
const rows = Array.isArray(groups) ? groups : groups?.items ?? []
console.log('PIPELINE 组行数 =', rows.length)

let multi = 0
let none = 0
for (const g of rows) {
  const po = g.supplyDocumentNo
  if (!po) continue
  const combos = await apiData(
    `/api/procurement-manual-eta/supply-combos?poNo=${encodeURIComponent(po)}&take=500`
  )
  const list = Array.isArray(combos) ? combos : combos?.items ?? []
  const hit = list.filter((c) => (g.materialCodes ?? []).includes(c.materialCode))
  const sc = [...new Set(hit.map((c) => c.storageCode))]
  if (sc.length === 0) none++
  if (sc.length > 1) multi++
  console.log(
    po,
    '组物料数=',
    (g.materialCodes ?? []).length,
    '命中=',
    hit.length,
    '仓=',
    JSON.stringify(sc.map((s) => list.find((c) => c.storageCode === s)?.storageName + '/' + s))
  )
}
console.log('--- 多个仓的组 =', multi, '；一个都没命中的组 =', none, '；总组数 =', rows.length)
