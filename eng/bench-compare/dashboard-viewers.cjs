// Run via dashboard-viewers.sh on an isolated sample host. The server and
// Chromium share this host, so compare against the same machine and browser.
const { chromium } = require('playwright')
const { setTimeout: delay } = require('node:timers/promises')
const os = require('node:os')
const fs = require('node:fs')
const { createHash } = require('node:crypto')
const path = require('node:path')

const [store, port, bin, output] = process.argv.slice(2)
const base = 'http://127.0.0.1:' + port
const viewers = 20
const intervalMs = 5000
const rounds = 6

// Run entirely in the page clock, from activation to the frame after the
// destination's content has had a chance to paint. A skeleton is insufficient.
async function visit(detail) {
  const selector = detail ? '[data-testid="workflow-link"]' : '[data-testid="tab-workflows"]'
  const anchor = document.querySelector(selector)
  if (!anchor || !anchor.getClientRects().length || document.hidden) throw new Error('Missing visible navigation target')
  const target = new URL(anchor.href).pathname
  const ready = detail ? ['run-name', 'run-state', 'next'] : ['workflow-link']
  performance.clearResourceTimings()
  const start = performance.now()
  anchor.click()
  return new Promise((resolve, reject) => {
    const timeout = setTimeout(() => reject(new Error('Dashboard visit timed out')), 15000)
    function check() {
      if (location.pathname === target && ready.every(id => {
        const node = document.querySelector('[data-testid="' + id + '"]')
        return node?.getClientRects().length && node.textContent.trim()
      })) {
        requestAnimationFrame(() => {
          clearTimeout(timeout)
          const end = performance.now()
          // Deferred props and polls reuse the route. Take the earliest request
          // after activation. A cache hit can render without any network entry.
          const resource = performance.getEntriesByType('resource')
            .filter(r => ['fetch', 'xmlhttprequest'].includes(r.initiatorType) &&
              r.startTime >= start && r.responseEnd <= end && new URL(r.name).pathname === target)
            .sort((a, b) => a.startTime - b.startTime)[0]
          resolve({
            durationMs: end - start,
            ...(resource && {
              beforeRequestMs: resource.startTime - start,
              requestMs: resource.responseEnd - resource.startTime,
              afterResponseMs: end - resource.responseEnd,
            }),
          })
        })
      } else requestAnimationFrame(check)
    }
    requestAnimationFrame(check)
  })
}

function distribution(values) {
  const sorted = [...values].sort((a, b) => a - b)
  const percentile = n => sorted[Math.ceil(n * sorted.length / 100) - 1]
  const p95 = percentile(95), p99 = percentile(99)
  return { count: values.length, p50: percentile(50), p95, p99, max: sorted.at(-1),
    withinLimits: values.length === viewers * rounds && p95 <= 250 && p99 <= 1000 }
}

async function main() {
  const browser = await chromium.launch({ channel: 'chromium' })
  const errors = []
  const problems = new Set()
  const loadBefore = os.loadavg()
  try {
    const pages = []
    for (let i = 0; i < viewers; i++) {
      const page = await browser.newPage({ viewport: { width: 1280, height: 800 } })
      page.on('pageerror', e => problems.add(e.name))
      page.on('response', r => { if (r.status() >= 400) problems.add('HTTP ' + r.status()) })
      await page.goto(base + '/ops/login/wfviewer?returnUrl=/ops/runwick/workflows')
      await page.getByTestId('workflow-link').first().waitFor()
      pages.push(page)
    }
    const start = performance.now()
    const samples = await Promise.all(pages.map(async (page, viewer) => {
      const visits = []
      for (let i = 0; i < rounds * 2; i++) {
        const due = start + (i + viewer / viewers) * intervalMs
        await delay(Math.max(0, due - performance.now()))
        const lagMs = performance.now() - due
        try {
          const timing = await page.evaluate(visit, i % 2 === 0)
          visits.push({ page: i % 2 === 0 ? 'detail' : 'list', ...timing, lagMs })
        } catch (e) {
          errors.push({ viewer, i, message: e.message.split('\n')[0] })
          break
        }
      }
      return visits
    }))
    const all = samples.flat()
    const times = page => distribution(all.filter(v => v.page === page).map(v => v.durationMs))
    const timingsMs = { detail: times('detail'), list: times('list') }
    const complete = !errors.length && !problems.size && samples.every(s => s.length === rounds * 2)
      && all.every(s => s.lagMs < intervalMs && Number.isFinite(s.durationMs) && s.durationMs > 0)
    const sha256 = Object.fromEntries(fs.readdirSync(bin).filter(n => /^(Runwick.*|Inertia.Net)\.dll$/.test(n))
      .map(n => [n, createHash('sha256').update(fs.readFileSync(path.join(bin, n))).digest('hex')]))
    const result = { store, commit: process.env.BENCH_COMMIT, sha256, chromium: browser.version(), loadBefore,
      loadAfter: os.loadavg(), viewers, rounds, intervalMs, complete, errors, problems: [...problems], timingsMs, samples }
    fs.writeFileSync(output, JSON.stringify(result) + '\n', { flag: 'wx' })
    console.log(JSON.stringify({ complete, timingsMs, errors: errors.slice(0, 1), problems: [...problems] }))
    if (!complete || !Object.values(timingsMs).every(v => v.withinLimits)) process.exitCode = 1
  } finally {
    await browser.close()
  }
}

main().catch(e => { console.error(e); process.exitCode = 2 })
