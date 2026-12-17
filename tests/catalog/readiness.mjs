import assert from 'node:assert/strict'

const serviceUrls = {
  api: 'http://api:8080',
  checkout: 'http://checkout:8080',
  identity: 'http://identity:8080',
  inventory: 'http://inventory:8080',
  payments: 'http://payments:8080',
  fulfillment: 'http://fulfillment:8080',
  promotions: 'http://promotions:8080',
  engagement: 'http://engagement:8080',
}

const [service, phase, ...extraArguments] = process.argv.slice(2)
const allowedPhases = new Set(['healthy', 'down', 'recovered'])
if (!serviceUrls[service] || !allowedPhases.has(phase) || extraArguments.length > 0) {
  throw new Error('Usage: node readiness.mjs <api|checkout|identity|inventory|payments|fulfillment|promotions|engagement> <healthy|down|recovered>')
}

async function readStatus(path) {
  const url = serviceUrls[service] + path
  const response = await fetch(url, { signal: AbortSignal.timeout(5000) })
  await response.arrayBuffer()
  return response.status
}

async function waitForStatus(path, isExpected, description, timeoutMs = 15000) {
  const deadline = Date.now() + timeoutMs
  let status
  do {
    status = await readStatus(path)
    if (isExpected(status)) return status
    if (Date.now() >= deadline) break
    await new Promise(resolve => setTimeout(resolve, 250))
  } while (Date.now() < deadline)
  throw new Error(`${service} ${path} did not reach ${description} within ${timeoutMs}ms; last status was ${status}`)
}

const healthStatus = await readStatus('/health')
assert.equal(healthStatus, 200,
  `${service} /health should remain 200 during the ${phase} database phase; got ${healthStatus}`)

const readinessStatus = phase === 'down'
  ? await waitForStatus('/ready', status => status !== 200, 'not ready')
  : phase === 'recovered'
    ? await waitForStatus('/ready', status => status === 200, 'ready')
    : await readStatus('/ready')
if (phase === 'down') {
  assert.notEqual(readinessStatus, 200,
    `${service} /ready should fail while its PostgreSQL database is down`)
} else {
  assert.equal(readinessStatus, 200,
    `${service} /ready should return 200 during the ${phase} database phase; got ${readinessStatus}`)
}

console.log(`Verified ${service} liveness and database readiness for phase ${phase}: /health=200, /ready=${readinessStatus}`)
