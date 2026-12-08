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
  return { status: r.status, body: t.slice(0, 200) }
}

for (const [u, p] of [
  ['rule_admin', 'Password@123'],
  ['admin', 'Admin@123456']
]) {
  const t = await login(u, p)
  console.log(u, 'token?', !!t)
  if (!t) continue
  const c = await get(t, '/api/procurement-manual-eta/supply-combos?poNo=BE12453&take=500')
  console.log('  combos status=', c.status, c.body)
}
