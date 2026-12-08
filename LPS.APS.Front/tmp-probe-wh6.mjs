process.env.NODE_TLS_REJECT_UNAUTHORIZED = '0'
const API = 'https://localhost:7044'

async function login(u, p) {
  const r = await fetch(API + '/api/auth/login', {
    method: 'POST',
    headers: { 'content-type': 'application/json' },
    body: JSON.stringify({ userCode: u, password: p })
  })
  const j = await r.json().catch(() => null)
  return j?.data?.accessToken || ''
}
async function get(token, path) {
  const r = await fetch(API + path, { headers: { authorization: 'Bearer ' + token } })
  const t = await r.text()
  let j = null
  try { j = JSON.parse(t) } catch {}
  return { status: r.status, data: j?.data, msg: j?.message, head: t.slice(0, 200) }
}

const token = await login('admin', 'Admin@123456')
const PV = 999692

for (const q of [
  '/api/supply-fact-trace?planVersionId=' + PV + '&sourceType=SUPPLY_PIPELINE&take=3',
  '/api/supply-fact-trace?planVersionId=' + PV + '&sourceType=SUPPLY_PIPELINE&poNo=BE12453&take=3',
  '/api/supply-fact-trace?planVersionId=' + PV + '&sourceType=SUPPLY_PIPELINE&supplyDocumentNo=BE12453&take=3'
]) {
  const r = await get(token, q)
  const list = Array.isArray(r.data) ? r.data : r.data?.items ?? []
  console.log('\n>>', q, 'status=', r.status, 'rows=', list.length)
  if (list.length) {
    console.log('   keys:', Object.keys(list[0]).join(','))
    console.log('   row0:', JSON.stringify(list[0]).slice(0, 400))
  } else {
    console.log('   head:', r.head)
  }
}
