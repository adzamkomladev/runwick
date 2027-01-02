// Run against a built docs host with Playwright available on NODE_PATH.
const assert = require('node:assert/strict')
const { readFileSync } = require('node:fs')
const { chromium } = require('playwright')

async function articles(browser) {
  const manifest = JSON.parse(readFileSync('wwwroot/build/.vite/manifest.json', 'utf8'))
  const script = slug => '/build/' + manifest['content/docs/' + slug + '.mdx'].file
  const urls = new Set()
  const errors = []
  const page = await browser.newPage()
  page.on('request', request => urls.add(new URL(request.url()).pathname))
  page.on('pageerror', error => errors.push(error.message))
  const r = await page.goto(new URL('/docs/quick-start', process.argv[2]).href)
  if (process.env.INERTIA_SSR !== '0') {
    assert((await r.text()).includes('This page builds one small console app'), 'missing SSR article body')
  }
  await page.locator('header kbd:not(.opacity-0)').first().waitFor({ state: 'attached' })
  await page.waitForLoadState('networkidle')
  assert(urls.has(script('quick-start')), 'missing Quick start chunk')
  assert(!urls.has(script('introduction')), 'an unrelated article was downloaded')
  assert(!urls.has('/build/' + manifest['ClientApp/lib/generated-search.json'].file), 'search loaded before opening it')
  await page.evaluate(() => { window.__docVisit = true })
  await page.locator('article nav[aria-label="Breadcrumb"] a').click()
  await page.locator('article[data-page="introduction"] #how-it-works').waitFor()
  assert(urls.has(script('introduction')), 'missing Introduction chunk on navigation')
  await page.goBack()
  await page.locator('article[data-page="quick-start"]').getByText(/This page builds one small console app/).waitFor()
  assert(await page.evaluate(() => window.__docVisit), 'article navigation replaced the document')
  assert.deepEqual(errors, [])
  await page.close()
  console.log('On-demand article loading and history passed')
}

async function check(browser, width) {
  const page = await browser.newPage({
    viewport: { width, height: 820 },
    reducedMotion: width === 390 ? 'reduce' : 'no-preference',
  })
  const errors = []
  page.on('pageerror', e => errors.push(e.message))
  page.on('requestfailed', r => {
    if (r.resourceType() === 'script') errors.push(r.url() + ' ' + r.failure()?.errorText)
  })
  const button = name => page.getByRole('button', { name, exact: true })
  async function open(slug) {
    const response = await page.goto(new URL('/docs/' + slug, process.argv[2]).href)
    assert(response?.ok(), page.url() + ' returned ' + response?.status())
    // The SSR buttons exist before React handles keyboard events. The header
    // resolves its shortcut in a mount effect, including on narrow screens.
    try {
      await page.locator('header kbd:not(.opacity-0)').first().waitFor({ state: 'attached' })
    } catch (cause) {
      throw new Error(`Failed to mount ${slug} at ${width}px. ${errors.join(' ')}`, { cause })
    }
  }
  async function layout() {
    assert(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), page.url())
    if (width === 390) {
      assert(!await page.locator('.flow').evaluateAll(nodes =>
        nodes.some(n => n.getAnimations({ subtree: true }).some(a => a.effect.getTiming().duration > 1))), page.url())
    }
    assert.deepEqual(errors, [])
  }

  await open('schedules')
  for (const [policy, note] of [['CatchUp', 'queues three jobs'], ['Skip', 'next job is due at noon'], ['RunOnce', 'One job covers']]) {
    await button(policy).press('Enter')
    await page.locator('figcaption').filter({ hasText: note }).waitFor()
    await layout()
  }

  await open('workflows')
  const payment = page.locator('section.flow').filter({ has: button('Before checkpoint') })
  await payment.getByRole('button', { name: 'Before checkpoint' }).press('Enter')
  const key = payment.getByRole('checkbox', { name: 'Provider honors the key' })
  await key.press('Space')
  await payment.getByText('2 calls · 2 charges', { exact: true }).waitFor()
  await key.press('Space')
  await payment.getByText('2 calls · 1 charge', { exact: true }).waitFor()
  await layout()

  const approval = page.locator('section.flow').filter({ has: button('Timed out') })
  if (width === 390) {
    // Wait for the intersection observer to make its autoplay decision.
    await approval.scrollIntoViewIfNeeded()
    await approval.locator('.flow-trace[data-visible="true"]').waitFor()
    assert(await approval.getByRole('button', { name: 'Play', exact: true }).isVisible(),
      'Reduced motion should leave the walkthrough paused')
  }
  await button('Timed out').press('Enter')
  await approval.getByRole('button', { name: /^Park, step 2/ }).waitFor()
  for (let i = 0; i < 4; i++) await approval.getByRole('button', { name: 'Next step' }).press('Space')
  await page.locator('.flow-copy').getByText('Refund the original payment').waitFor()
  await layout()

  await open('dashboard')
  const screenshot = page.locator('picture img[alt^="The demo.order"]')
  await screenshot.scrollIntoViewIfNeeded()
  await screenshot.evaluate(img => img.decode())
  const expected = width <= 640 ? '/images/dashboard-run-phone.png' : '/images/dashboard-run.png'
  assert.equal(await screenshot.evaluate(img => new URL(img.currentSrc).pathname), expected)
  for (const name of ['Approve sample order', 'See shipping outcome', 'Inspect parcel 2', 'Retry parcel 2', 'Start over']) {
    await button(name).press('Enter')
    await layout()
  }
  await button('Approve sample order').waitFor()

  const stop = page.locator('figure').filter({ has: button('During shipping') })
  for (const [when, held] of [['During shipping', 'Stopped before notify.'], ['Before shipping', 'Stopped before ship.']]) {
    await button(when).press('Space')
    await stop.getByText(held, { exact: true }).waitFor()
    await layout()
    await stop.getByRole('button', { name: 'Resume sample order' }).press('Enter')
    await stop.getByText('Sent', { exact: true }).waitFor()
    await layout()
  }

  await button('Store pickup').press('Enter')
  await stop.getByText('Skipped', { exact: true }).waitFor()
  await stop.getByText('Sent', { exact: true }).waitFor()
  await stop.getByText('Completed.', { exact: true }).waitFor()
  assert.equal(await stop.getByRole('button', { name: /Resume sample order|Replay stop/ }).count(), 0)
  await layout()
  await button('Before shipping').press('Enter')
  await stop.getByText('Stopped before ship.', { exact: true }).waitFor()

  await open('workers')
  const time = page.getByRole('slider', { name: 'Time since claim' })
  const lease = page.locator('figure').filter({ has: time })
  async function deadlines(worker, store, note) {
    await lease.locator('figcaption').filter({ hasText: note }).waitFor()
    const text = await lease.innerText()
    assert.match(text, new RegExp('Worker stops\\s+' + worker + ' s'))
    assert.match(text, new RegExp('Lease expires\\s+' + store + ' s'))
    await layout()
  }
  await deadlines(50, 75, 'holds the lease for 20 s')
  await button('Confirmed').press('Enter')
  await deadlines(65, 75, 'can use the extended lease')
  await time.press('ArrowRight')
  await time.press('ArrowRight')
  await deadlines(65, 75, 'holds the lease for 10 s')
  await button('No renewal').press('Space')
  await deadlines(50, 60, 'lease has expired')
  await time.press('Home')
  await deadlines(50, 60, 'original lease')
  await button('Reply lost').press('Enter')
  await time.press('ArrowRight')
  await time.press('ArrowRight')
  await time.press('ArrowRight')
  await deadlines(50, 75, 'original deadline')
  await time.press('End')
  await deadlines(50, 75, 'lease has expired')

  await open('observability')
  const elapsed = page.getByRole('slider', { name: 'Elapsed time' })
  const offers = page.locator('figure').filter({ has: elapsed })
  async function snapshot(counts, summary) {
    await offers.getByText(summary, { exact: true }).waitFor()
    assert.deepEqual(await offers.locator('figcaption span').allTextContents(), counts)
    await layout()
  }
  await snapshot(['2 at producer', '0 due', '1 running', '0 completed'], '3 outstanding. Oldest offer is 300 ms old.')
  await elapsed.press('ArrowRight')
  await snapshot(['1 at producer', '1 due', '0 running', '1 completed'], '2 outstanding. Oldest offer is 300 ms old.')
  await elapsed.press('End')
  await snapshot(['0 at producer', '0 due', '0 running', '3 completed'], 'All three jobs completed.')
  await elapsed.press('Home')
  await snapshot(['1 at producer', '0 due', '0 running', '0 completed'], '1 outstanding. Oldest offer is 0 ms old.')

  await open('rate-limits-and-concurrency')
  const timeline = page.locator('figure').filter({ hasText: '2 at once' })
  async function starts(expected) {
    await timeline.getByText('All six finish in ' + (expected.at(-1) + 2) + ' seconds.').waitFor()
    const rows = await timeline.locator('span').allTextContents()
    assert.deepEqual(rows.filter(text => text.includes('–')), expected.map(t => t + '–' + (t + 2) + ' s'))
    await layout()
  }
  await starts([0, 0, 2, 5, 5, 7])
  await button('3 starts per 5 seconds').press('Space')
  await starts([0, 0, 2, 2, 4, 4])
  await button('2 at once').press('Enter')
  await starts([0, 0, 0, 0, 0, 0])
  await button('3 starts per 5 seconds').press('Space')
  await starts([0, 0, 0, 5, 5, 5])
  await page.close()
  console.log('Documentation diagrams passed at ' + width + 'px')
}

async function main() {
  const browser = await chromium.launch({ channel: 'chromium' })
  try {
    await articles(browser)
    for (const width of [1280, 390]) await check(browser, width)
  } finally {
    await browser.close()
  }
}

main().catch(e => { console.error(e); process.exitCode = 1 })
