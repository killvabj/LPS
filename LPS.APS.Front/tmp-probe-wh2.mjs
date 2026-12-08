import { apiData } from './scripts/lib/devApi.mjs'

const PV = 999692

const groups = await apiData(
  `/api/pegging-trace/supplies?planVersionId=${PV}&supplyType=PIPELINE&take=8`
)
const rows = Array.isArray(groups) ? groups : groups?.items ?? []
console.log('PIPELINE 组行数 =', rows.length)
for (const g of rows.slice(0, 8)) {
  console.log(
    ' -',
    JSON.stringify({
      key: g.supplySourceKey,
      type: g.supplyType,
      doc: g.supplyDocumentNo,
      factory: g.supplyFactoryCode,
      wh: g.supplyWarehouseCode,
      whName: g.supplyWarehouseName,
      mats: g.materialCodes,
      alloc: g.allocationCount
    })
  )
}

for (const g of rows.slice(0, 4)) {
  const po = g.supplyDocumentNo
  if (!po) continue
  const combos = await apiData(
    `/api/procurement-manual-eta/supply-combos?poNo=${encodeURIComponent(po)}&take=500`
  )
  const list = Array.isArray(combos) ? combos : combos?.items ?? []
  console.log(`combos ${po}: ${list.length} 行`)
  for (const c of list.slice(0, 6)) {
    console.log('    ', JSON.stringify({ mat: c.materialCode, mid: c.materialId, sc: c.storageCode, sn: c.storageName }))
  }
}
