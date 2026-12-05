// Two-business isolation test against a RUNNING API with a real database.
//   node backend/AiReceptionist.SecurityTests/tenant-isolation.mjs [http://localhost:5200]
// Registers two throwaway businesses ("isolation-test-*") and leaves them in that database,
// so it only runs against localhost. Exits non-zero if one business can reach the other's data.
const base = (process.argv[2] ?? 'http://localhost:5200').replace(/\/$/, '')
if (!['localhost', '127.0.0.1', '[::1]'].includes(new URL(base).hostname)) {
  console.error('Refusing to run against anything but localhost.')
  process.exit(2)
}

const run = Date.now().toString(36)
let failures = 0
const check = (ok, name) => {
  console.log(`${ok ? 'PASS' : 'FAIL'}  ${name}`)
  if (!ok) failures++
}

async function call(token, method, path, body) {
  const response = await fetch(`${base}/api/v1${path}`, {
    method,
    headers: {
      'Content-Type': 'application/json',
      ...(token && { Authorization: `Bearer ${token}` }),
    },
    body: body && JSON.stringify(body),
  })
  const text = await response.text()
  let json
  try { json = JSON.parse(text) } catch { json = undefined }
  return { status: response.status, data: json?.data, text }
}

function must(result, step) {
  if (result.status !== 200) {
    console.error(`Setup failed at "${step}": HTTP ${result.status} ${result.text.slice(0, 300)}`)
    process.exit(2)
  }
  return result.data
}

const register = async (name) =>
  must(await call(null, 'POST', '/auth/register', {
    businessName: `isolation-test-${name}-${run}`,
    adminName: 'Isolation Test',
    email: `isolation-${name}-${run}@example.test`,
    password: `Test-${run}-${name}!9`,
  }), `register ${name}`).accessToken

const a = await register('a')
const b = await register('b')

const marker = `Private-${run}`
const customer = must(await call(a, 'POST', '/customers', { name: marker, phone: '+15550100001' }), 'customer')
const service = must(await call(a, 'POST', '/services',
  { name: `${marker}-service`, description: '', durationMinutes: 30, minPrice: 1, maxPrice: 2 }), 'service')
const start = new Date(Date.now() + 7 * 86400000)
start.setUTCHours(15, 0, 0, 0)
const slot = { startAt: start.toISOString(), endAt: new Date(start.getTime() + 1800000).toISOString() }
const appointment = must(await call(a, 'POST', '/appointments',
  { customerId: customer.id, serviceId: service.id, ...slot }), 'appointment')

// Business B tries to reach business A's records.
const leaked = (r) => r.text.includes(marker)

let r = await call(b, 'GET', `/customers/${customer.id}`)
check(r.status === 404 && !leaked(r), "cannot read the other business's customer")
r = await call(b, 'GET', `/customers/${customer.id}/timeline`)
check(!leaked(r) && !(r.data?.length > 0), 'cannot read its timeline')
r = await call(b, 'GET', `/appointments/${appointment.id}`)
check(r.status === 404 && !leaked(r), "cannot read the other business's appointment")
for (const path of ['/customers', '/appointments', '/services']) {
  r = await call(b, 'GET', path)
  check(r.status === 200 && !leaked(r), `list ${path} shows nothing of theirs`)
}

r = await call(b, 'POST', '/appointments', { customerId: customer.id, serviceId: service.id, ...slot })
check(r.status === 404 && !leaked(r), "cannot book using the other business's ids")

// Writes: whatever the status code, A's records must be unchanged afterwards.
await call(b, 'PUT', `/customers/${customer.id}`, { name: 'changed', phone: '+15550100002' })
await call(b, 'DELETE', `/customers/${customer.id}`)
r = await call(a, 'GET', `/customers/${customer.id}`)
check(r.status === 200 && r.data?.name === marker, 'cannot change or delete their customer')

await call(b, 'PUT', `/services/${service.id}`,
  { name: 'changed', description: '', durationMinutes: 30, minPrice: 1, maxPrice: 2 })
await call(b, 'DELETE', `/services/${service.id}`)
r = await call(a, 'GET', '/services')
check(r.text.includes(`${marker}-service`), 'cannot change or delete their service')

for (const action of ['confirm', 'mark-paid', 'complete', 'cancel'])
  await call(b, 'POST', `/appointments/${appointment.id}/${action}`)
r = await call(a, 'GET', `/appointments/${appointment.id}`)
check(r.data?.status === 'Scheduled' && r.data?.paymentStatus === 'Unpaid', 'cannot act on their appointment')

console.log(failures ? `${failures} check(s) FAILED.` : 'Tenant isolation checks passed.')
process.exit(failures ? 1 : 0)
