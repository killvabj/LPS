import { apiData } from './scripts/lib/devApi.mjs'

// 1) 全档案前 200 行：sourceType 分布 + 仓码填充率
const all = await apiData('/api/supply-fact-trace?take=200')
const list = Array.isArray(all) ? all : all?.items ?? []
const byType = {}
for (const r of list) {
  const k = r.sourceType + '/' + (r.supplyType ?? '-')
  byType[k] = byType[k] || { n: 0, wh: 0, sample: null }
  byType[k].n++
  if (r.warehouseCode) {
    byType[k].wh++
    if (!byType[k].sample) byType[k].sample = r.warehouseCode
  }
}
console.log('前 200 行按 sourceType/supplyType：')
for (const [k, v] of Object.entries(byType))
  console.log(' ', k, 'n=' + v.n, '有仓码=' + v.wh, '例=' + v.sample)

const whTotal = list.filter((r) => r.warehouseCode).length
console.log('仓码填充：', whTotal, '/', list.length)

// 2) 各 sourceType 单查：库存类有没有库位
for (const st of ['SUPPLY_INVENTORY', 'SUPPLY_WIP', 'SUPPLY_PIPELINE', 'SUPPLY_INTER_FACTORY']) {
  const r = await apiData(`/api/supply-fact-trace?sourceType=${st}&take=100`)
  const l = Array.isArray(r) ? r : r?.items ?? []
  const wh = l.filter((x) => x.warehouseCode).length
  console.log(st, 'rows=' + l.length, '有仓码=' + wh, l[0] ? JSON.stringify(l[0]).slice(0, 200) : '')
}

// 3) BE12453 不带 sourceType 看来源类型
const po = await apiData('/api/supply-fact-trace?sourceDocumentNo=BE12453&take=100')
const pl = Array.isArray(po) ? po : po?.items ?? []
console.log('BE12453 全来源类型：', JSON.stringify([...new Set(pl.map((r) => r.sourceType + '/' + r.supplyType))]))
console.log('BE12453 仓码：', JSON.stringify([...new Set(pl.map((r) => r.warehouseCode))]))
