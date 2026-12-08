import { apiGet, apiPost } from './scripts/lib/devApi.mjs'

for (const [u, p] of [
  ['rule_admin', 'Password@123'],
  ['admin', 'Admin@123456']
]) {
  process.env.DEV_USER = u
  process.env.DEV_PWD = p
  try {
    const r = await apiPost('/api/auth/login', { userCode: u, password: p })
    console.log(u, 'login ok =', !!r?.accessToken)
  } catch (e) {
    console.log(u, 'login FAIL', e.message)
    continue
  }
  try {
    const combos = await apiGet('/api/procurement-manual-eta/supply-combos?poNo=BE12453&take=500')
    const list = Array.isArray(combos) ? combos : combos?.items ?? []
    console.log('  combos BE12453 =', list.length, JSON.stringify(list.slice(0, 2)))
  } catch (e) {
    console.log('  combos FAIL:', e.message)
  }
}
