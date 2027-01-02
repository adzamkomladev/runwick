// Chromium, admin then operator: every page, each control the sample data allows, reveals, polling and the hidden-tab pause,
// login redirects and the CSP check. Run by browser.sh through `playwright-cli run-code`; browser.sh replaces the port.
async page => {
  const base = 'http://127.0.0.1:5791'
  const hostile = `</script><script>alert(1)</script>"'&<img src=x onerror=alert(2)> end`
  const results = [], dialogs = [], errors = []
  const step = async (name, fn) => {
    try { await fn(); results.push(`pass  chromium: ${name}`) } catch (e) { results.push(`FAIL  chromium: ${name}: ${e.message.split('\n').filter((l) => l.trim()).slice(0, 1).concat(e.message.split('\n').filter((l) => l.trim()).slice(1).slice(-4)).join(' | ')}`) }
  }
  const check = (ok, what) => { if (!ok) throw new Error(what) }
  const text = (id) => page.getByTestId(id).first().textContent()
  const sameDocument = () => page.evaluate(() => window.__sameDocument === true)
  const expandSystem = async () => {
    const system = page.getByTestId('system')
    if (await system.getAttribute('aria-expanded') === 'false') await system.click()
  }
  const navigate = async (nav) => {
    if (nav === 'runs') {
      if (!await page.getByTestId('tab-runs').count()) await page.getByTestId('nav-jobs').click()
      await page.getByTestId('tab-runs').click()
    } else {
      if (['store', 'pools', 'scaling', 'audit', 'retention', 'settings'].includes(nav)) await expandSystem()
      await page.getByTestId(`nav-${nav}`).click()
    }
  }
  const polls = []
  page.on('dialog', (d) => { dialogs.push(d.message()); d.dismiss() })
  page.on('pageerror', (e) => errors.push(e.message))
  // Inertia adds a reload's reset props to the partial data ("jobs,jobs" for a poll that resets jobs); count each name once.
  page.on('request', (r) => { const d = r.headers()['x-inertia-partial-data']; if (d) polls.push({ at: Date.now(), only: [...new Set(d.split(','))].join(',') }) })
  await page.context().addInitScript(() => {
    window.__csp = []
    document.addEventListener('securitypolicyviolation', (e) => window.__csp.push(`${e.violatedDirective} ${e.blockedURI} at ${location.pathname} on <${e.target?.tagName?.toLowerCase?.() ?? '?'} ${e.target?.getAttribute?.('data-slot') ?? ''} ${e.target?.getAttribute?.('data-testid') ?? ''} class="${String(e.target?.getAttribute?.('class') ?? '').slice(0, 60)}"> line ${e.lineNumber}:${e.columnNumber} ${e.sourceFile ?? ''} sample=${e.sample ?? ''}`))
  })

  await step('logged out: the mount redirects to the host login page', async () => {
    await page.goto(`${base}/ops/runwick/queues`)
    check(page.url().startsWith(`${base}/ops/login`), `landed on ${page.url()}`)
    await page.getByTestId('login-admin').click()
    await page.waitForURL(`${base}/ops/runwick/queues`)
    check(await text('title') === 'Runwick', 'title')
  })
  await step('sidebar keeps its element and scroll position across visits', async () => {
    const size = page.viewportSize()
    try {
      await page.setViewportSize({ width: 1100, height: 480 })
      await expandSystem()
      const menu = page.getByTestId('nav-scroll')
      await page.getByTestId('nav-retention').scrollIntoViewIfNeeded()
      const before = await menu.evaluate(el => { window.__menu = el; return el.scrollTop })
      check(before > 0, 'sidebar did not scroll')
      await navigate('retention')
      await page.waitForURL('**/runwick/retention')
      await page.getByTestId('live').waitFor()
      check(await menu.evaluate((el, y) => el === window.__menu && el.scrollTop === y, before), 'sidebar moved')
      await page.getByTestId('nav-queues').click()
      await page.waitForURL('**/runwick/queues')
    } finally { if (size) await page.setViewportSize(size) }
  })
  await step('Overview drills into the counted window and only reads the outcome chart while expanded', async () => {
    const from = Date.now() - 3_600_000, to = Date.now()
    const summary = page.getByText('More charts, failures and capacity', { exact: true })
    const status = page.getByTestId('overview-status').getByRole('link', { name: /failed job/ })
    const outcomes = page.getByTestId('chart-wf-outcomes')
    polls.length = 0
    await page.goto(`${base}/ops/runwick/overview?from=${new Date(from).toISOString()}&to=${new Date(to).toISOString()}`)
    await status.waitFor()
    await page.waitForFunction(() => !document.querySelector('main [data-skeleton]'))
    check(!polls.some(p => p.only.includes('workflowOutcomes')), 'collapsed outcomes were requested')
    const refresh = async (expanded) => {
      const request = page.waitForRequest(r => r.headers()['x-inertia-partial-component'] === 'Overview' &&
        r.headers()['x-inertia-partial-data']?.split(',').includes('stats'))
      await page.evaluate(() => document.dispatchEvent(new Event('visibilitychange')))
      const poll = await request
      check(poll.headers()['x-inertia-partial-data'].split(',').includes('workflowOutcomes') === expanded, 'wrong outcome poll')
      check((await poll.response())?.ok(), 'overview refresh failed')
    }
    await summary.click()
    await outcomes.waitFor()
    check(polls.some(p => p.only === 'workflowOutcomes'), 'expansion did not load just the chart')
    await refresh(true)
    await summary.click()
    await outcomes.waitFor({ state: 'detached' })
    await refresh(false)
    check(await status.getAttribute('href') === await page.getByTestId('kpi-failed').getAttribute('href'), 'inconsistent failure links')
    await status.click()
    await page.waitForURL(/\/ops\/runwick\/runs\?/)
    const query = new URL(page.url()).searchParams
    check(Date.parse(query.get('from')) === from && Date.parse(query.get('to')) === to, 'lost the counted range')
    check(query.get('activations') === 'show' && query.get('state') === 'failed', 'wrong failure filters')
    await page.getByTestId('run-link').filter({ hasText: 'sample.flaky' }).waitFor()
  })
  await step('Store status links, scoped states and mobile width', async () => {
    const path = '**/ops/runwick/store'
    const synthetic = async (route) => {
      const response = await route.fetch()
      const data = await response.json()
      data.props.snapshot.identity.status = 'Stale'
      data.props.snapshot.topology.status = 'PermissionDenied'
      await route.fulfill({ response, json: data })
    }
    await page.getByTestId('nav-overview').click()
    await page.route(path, synthetic)
    try {
      await page.getByRole('link', { name: 'Store status' }).click()
      const snapshot = page.getByTestId('store-snapshot')
      await snapshot.getByText('Showing the last known observation from this host.').waitFor()
      // Other facts (lock waits, replication) can be denied on the test server too: look in the topology row only.
      await snapshot.getByTestId('fact-topology').getByText('Permission denied', { exact: true }).waitFor()
      const viewport = page.viewportSize()
      await page.setViewportSize({ width: 375, height: 812 })
      try {
        check(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), 'store page overflows on mobile')
      } finally {
        await page.setViewportSize(viewport ?? { width: 1280, height: 800 })
      }
    } finally {
      await page.unrouteAll({ behavior: 'wait' })
    }
    await navigate('settings')
    await page.getByRole('link', { name: 'Store status' }).click()
    await page.getByTestId('store-snapshot').waitFor()
  })
  await step('Runs page: hostile payload owner, rows, nav filtered by can', async () => {
    await navigate('runs')
    await page.getByTestId('run-row').first().waitFor()
    check(await page.getByTestId('run-row').count() >= 5, 'rows')
    for (const nav of ['overview', 'store', 'jobs', 'queues', 'workers', 'schedules', 'scaling', 'settings', 'retention', 'audit']) {
      check(await page.getByTestId(`nav-${nav}`).count() === 1, `nav-${nav}`)
    }
  })
  await step('Inertia link navigates without a document load; history state is encrypted', async () => {
    await page.evaluate(() => { window.__sameDocument = true })
    await page.getByTestId('run-link').filter({ hasText: 'sample.flaky' }).click()
    await page.waitForURL(/\/ops\/runwick\/runs\/[0-9a-f-]{36}$/)
    check(await text('run-name') === 'sample.flaky', 'job name')
    check(await sameDocument(), 'document reloaded')
    check(await page.evaluate(() => Object.prototype.toString.call(window.history.state?.page)) === '[object ArrayBuffer]', 'history.state.page is not encrypted')
  })
  await step('hostile error code renders as text, no <img>, no dialog', async () => {
    check((await text('error-code')).startsWith('</script><img src=x onerror=alert(4)>'), `error code ${await text('error-code')}`)
    check(await page.locator('main img').count() === 0, 'an <img> was created')
    check(dialogs.length === 0, `dialog: ${dialogs}`)
  })
  await step('reveal error: separate request, shown, never in history', async () => {
    await page.getByTestId('reveal-error').click()
    await page.getByTestId('error').waitFor()
    check((await text('error')).includes('error-text-secret'), 'error text')
    check(!(await page.evaluate(() => JSON.stringify(window.history.state))).includes('error-text-secret'), 'error text in history')
  })
  await step('retry: confirm, CSRF + command ID, 303, done', async () => {
    await page.getByTestId('retry').click()
    await page.getByTestId('confirm').click()
    await page.getByTestId('done').waitFor()
    await page.waitForFunction(() => document.querySelector('[data-testid="generation"]')?.textContent === '2')
  })
  await step('job page: status timeline shows each step, the retry and its actor', async () => {
    await page.waitForFunction(() => document.querySelectorAll('[data-testid="timeline"] > li').length >= 5)
    const t = await text('timeline')
    check(t.includes('Created') && t.includes('Attempt 1') && t.includes('admin'), `timeline: ${t.slice(0, 200)}`)
  })
  await step('job page: resources used shows recorded process figures per attempt', async () => {
    await page.getByTestId('usage-cpu').waitFor()
    const cpu = await text('usage-cpu')
    check(/\d+(\.\d+)? (µs|ms|s)$/.test(cpu), `cpu: ${cpu}`)
    check(/\d+(\.\d+)? (B|KiB|MiB|GiB)$/.test(await text('usage-peak')), 'peak working set missing')
    check(await page.locator('[data-testid="usage-rows"] tbody tr').count() >= 1, 'no usage rows')
  })
  await step('sidebar collapses with Ctrl+B, stays collapsed after reload, and expands again', async () => {
    const width = () => page.locator('aside').first().evaluate((el) => el.getBoundingClientRect().width)
    await page.keyboard.press('Control+b')
    await page.waitForFunction(() => document.querySelector('aside').getBoundingClientRect().width < 80)
    await page.reload()
    await page.getByTestId('run-name').waitFor()
    check(await width() < 80, 'not remembered')
    check(await page.getByTestId('nav-jobs').count() === 1, 'nav lost when collapsed')
    await page.keyboard.press('Control+b')
    await page.waitForFunction(() => document.querySelector('aside').getBoundingClientRect().width > 200)
    await page.evaluate(() => { window.__sameDocument = true })
  })
  await step('partial reload: audit loads on demand', async () => {
    await page.getByTestId('load-audit').click()
    await page.getByTestId('audit').waitFor()
    check((await text('audit')).includes('ManualRetry'), 'audit row')
    check(await sameDocument(), 'document reloaded')
  })
  await step('cancel a pending job with a hostile payload, then reveal the payload as text', async () => {
    await navigate('runs')
    await page.getByTestId('run-row').first().waitFor()
    const links = page.getByTestId('run-link').filter({ hasText: 'sample.report' })
    let found = false
    for (let i = 0; i < await links.count() && !found; i++) {
      await links.nth(i).click()
      await page.getByTestId('reveal').waitFor()
      await page.getByTestId('reveal').click()
      await page.getByTestId('payload').waitFor()
      found = (await text('payload')).includes('</script><script>alert(1)')
      if (!found) { await page.goBack(); await page.getByTestId('run-row').first().waitFor() }
    }
    check(found, 'no job with the hostile payload')
    check(await page.locator('main img').count() === 0 && dialogs.length === 0, 'payload executed')
    // A poll of the job page must not close the revealed payload (it used to, at the first poll after the reveal).
    const revealedAt = Date.now(), polled = () => polls.some((p) => p.at > revealedAt && p.only.split(',').includes('job'))
    while (!polled() && Date.now() - revealedAt < 15_000) await page.waitForTimeout(250)
    check(polled(), 'no poll of the job page after the reveal')
    await page.waitForTimeout(500)
    check(await page.getByTestId('payload').isVisible(), 'a poll closed the revealed payload')
    await page.getByTestId('cancel').click()
    await page.getByTestId('confirm').click()
    await page.getByTestId('done').waitFor()
    await page.waitForFunction(() => document.querySelector('[data-testid="run-state"]')?.textContent.startsWith('cancelled'))
    await page.getByTestId('payload').waitFor({ state: 'detached', timeout: 5_000 }).catch(() => {}) // the 'navigate' event clears it just after the new props render
    check(await page.getByTestId('payload').count() === 0, 'revealed payload kept after navigation')
  })
  await step('Runs page polls at 5 s or more, one request at a time', async () => {
    await navigate('runs')
    await page.getByTestId('run-row').first().waitFor()
    polls.length = 0
    await page.waitForTimeout(12_500)
    const jobs = polls.filter((p) => p.only.split(',').includes('jobs'))
    check(jobs.length >= 1 && jobs.length <= 2, `${jobs.length} polls in 12.5 s`)
    for (let i = 1; i < jobs.length; i++) check(jobs[i].at - jobs[i - 1].at >= 4_900, 'polls closer than 5 s')
  })
  await step('a hidden tab sends no polls; becoming visible sends one at once', async () => {
    await page.evaluate(() => {
      Object.defineProperty(document, 'hidden', { configurable: true, get: () => true })
      document.dispatchEvent(new Event('visibilitychange'))
    })
    polls.length = 0
    await page.waitForTimeout(11_000)
    check(polls.length === 0, `${polls.length} polls while hidden`)
    await page.evaluate(() => {
      Object.defineProperty(document, 'hidden', { configurable: true, get: () => false })
      document.dispatchEvent(new Event('visibilitychange'))
    })
    await page.waitForTimeout(1_000)
    check(polls.length === 1, `${polls.length} polls on becoming visible`)
  })
  await step('every other page renders', async () => {
    for (const [nav, id] of [['overview', 'kpi-created'], ['queues', 'queues'], ['workers', 'workers'], ['schedules', 'schedules'], ['scaling', 'events'], ['settings', 'settings'],
      ['retention', 'policy'], ['audit', 'audit'], ['pools', 'pools'], ['jobs', 'job-types']]) {
      await navigate(nav)
      await page.getByTestId(id).waitFor()
    }
  })
  await step('no page scrolls sideways at 1440 px or 390 px, and no scrollbar is drawn', async () => {
    const size = page.viewportSize(), problems = []
    try {
      for (const width of [1440, 390]) {
        await page.setViewportSize({ width, height: 900 })
        for (const path of ['', '/runs', '/overview', '/jobs', '/queues', '/workers', '/pools', '/schedules', '/scaling', '/audit', '/retention', '/settings']) {
          await page.goto(`${base}/ops/runwick${path}`)
          await page.locator('main h1').first().waitFor()
          await page.waitForFunction(() => !document.querySelector('main [data-skeleton]'), null, { timeout: 15_000 })
          const [scroll, client, bar] = await page.evaluate(() => [document.documentElement.scrollWidth, document.documentElement.clientWidth,
            getComputedStyle(document.documentElement).scrollbarWidth])
          if (scroll > client + 1) problems.push(`${path || '/'} at ${width}: ${scroll} > ${client}`)
          if (bar !== 'none') problems.push(`${path || '/'}: scrollbar-width ${bar}`)
        }
      }
    } finally { await page.setViewportSize(size) }
    check(problems.length === 0, problems.join('; '))
  })
  await step('detail pages: queue, worker, pool and schedule open from their row links and show their stats', async () => {
    await page.getByTestId('nav-queues').click()
    await page.waitForURL(`${base}/ops/runwick/queues`) // the visit has answered, and then the skeleton (placeholder names) is gone
    await page.waitForFunction(() => !document.querySelector('main [data-skeleton]'))
    const queue = (await text('queue-link')).trim()
    await page.getByTestId('queue-open').first().click()
    await page.getByTestId('stat-pending').waitFor()
    await page.getByTestId('queue-jobs').waitFor()
    check((await text('queue-name')).trim() === queue, `queue page for ${await text('queue-name')}, not ${queue}`)
    await page.getByTestId('nav-workers').click()
    await page.getByTestId('worker-link').first().click()
    await page.getByTestId('worker-pools').waitFor()
    check(/%/.test(await text('stat-cpu')), `worker CPU ${await text('stat-cpu')}`)
    check(await page.getByTestId('worker-settings').count() === 1, 'no worker settings')
    await navigate('pools')
    await page.getByTestId('pool-link').first().click()
    await page.getByTestId('pool-workers').waitFor()
    await page.getByTestId('pool-queues').waitFor()
    await page.getByTestId('nav-schedules').click()
    await page.getByTestId('schedule-link').first().click()
    await page.getByTestId('definition').waitFor()
    await page.getByTestId('occurrences').waitFor()
    await navigate('runs')
    await page.getByTestId('run-row').first().waitFor()
    check(await page.locator('[data-testid="run-open"][aria-label^="Open run"]').count() > 0, 'run rows have no labelled open button')
    await page.getByTestId('run-open').first().click()
    await page.getByTestId('run-name').waitFor()
  })
  await step('Jobs: job types list with exact figures, a job page with charts, definition and runs; the trigger sheet checks JSON', async () => {
    await page.getByTestId('nav-jobs').click()
    await page.getByTestId('job-types').waitFor()
    check(await page.getByTestId('job-link').filter({ hasText: 'sample.flaky' }).count() === 1, 'sample.flaky not listed')
    await page.getByTestId('job-link').filter({ hasText: 'sample.flaky' }).click()
    await page.getByTestId('job-runs').waitFor()
    await page.getByTestId('job-definition').waitFor()
    check(/^\d/.test((await text('kpi-runs')).trim()), `runs ${await text('kpi-runs')}`)
    check(await page.getByTestId('job-runs').getByTestId('run-row').count() > 0, 'no runs listed for sample.flaky')
    await page.getByTestId('trigger').click()
    await page.getByTestId('trigger-sheet').waitFor()
    await page.getByTestId('trigger-payload').fill('{ not json')
    check(await page.getByTestId('trigger-send').isDisabled(), 'invalid JSON can be sent')
    await page.getByTestId('trigger-payload').fill('{}')
    check(!(await page.getByTestId('trigger-send').isDisabled()), 'valid JSON cannot be sent')
    await page.keyboard.press('Escape')
    check(await page.getByTestId('retry-failed').count() === 1 && await page.getByTestId('cancel-pending').count() === 1, 'bulk actions missing')
  })
  await step('old run links: /jobs/{id} redirects to /runs/{id}', async () => {
    await navigate('runs')
    const href = await page.getByTestId('run-link').first().getAttribute('href')
    await page.goto(base + href.replace('/runs/', '/jobs/'))
    await page.waitForURL(/\/ops\/runwick\/runs\/[0-9a-f-]{36}$/)
    await page.getByTestId('run-name').waitFor()
  })
  await step('every list page opens with its stats header', async () => {
    for (const nav of ['runs', 'jobs', 'queues', 'workers', 'pools', 'schedules', 'audit', 'retention']) {
      await navigate(nav)
      await page.getByTestId('kpis').waitFor()
      const cards = await page.getByTestId('kpis').locator('[data-slot=card]').count()
      check(cards >= 4, `${nav}: ${cards} cards`)
      check(!/200\+|newest 200/.test(await page.locator('main').innerText()), `${nav}: a sample-capped figure`)
    }
  })
  await step('skeletons: each page draws its own skeleton, and the loaded page replaces it within 2 px and under 0.02 layout shift', async () => {
    // Drop earlier hover prefetches, then visit each target twice using the
    // keyboard. A cached visit never reaches the network gate below.
    await page.mouse.move(0, 0)
    await page.reload()
    await expandSystem()
    await page.getByTestId('nav-settings').waitFor()
    const visit = (link) => link.press('Enter')
    // A skeleton renders the same test IDs as the loaded page. Its links
    // are inert, so pressing Enter on one cannot start the next visit.
    const loaded = id => page.locator('main:not(:has([data-skeleton]))').getByTestId(id).first()
    const openFrom = async (from, ready) => {
      if (await loaded(ready).isVisible()) return
      if (from === 'runs') await navigate('runs')
      else await visit(page.getByTestId(`nav-${from}`))
      await loaded(ready).waitFor()
    }
    let pending
    await page.route('**/*', async (route) => {
      if (pending && route.request().headers()['x-inertia']) await pending
      await route.continue()
    })
    await page.evaluate(() => {
      window.__cls = 0
      new PerformanceObserver((list) => { for (const e of list.getEntries()) window.__cls += e.value }).observe({ type: 'layout-shift' })
    })
    const boxes = () => page.evaluate(() => [...document.querySelectorAll('main h1, main [data-slot=card]')]
      .map((e) => { const r = e.getBoundingClientRect(); return [r.x, r.y, r.width, r.height].map((v) => Math.round(v)) }))
    const problems = []
    const pages = [['overview', 'kpi-created'], ['runs', 'run-row'], ['run', 'run-name'], ['queues', 'queues'], ['workers', 'workers'], ['schedules', 'schedules'],
      ['scaling', 'events'], ['audit', 'audit'], ['retention', 'policy'], ['settings', 'settings'], ['pools', 'pools'],
      ['queue', 'stat-pending'], ['worker', 'worker-pools'], ['pool', 'pool-workers'], ['schedule', 'definition'], ['jobs', 'job-types'], ['job', 'job-runs']]
    // Use the seeded job and run. The first job type can have no runs,
    // in which case its empty state replaces the job-runs table.
    const details = { run: ['runs', 'run-row', 'run-link'], queue: ['queues', 'queues', 'queue-link'], worker: ['workers', 'workers', 'worker-link'],
      pool: ['pools', 'pools', 'pool-link'], schedule: ['schedules', 'schedules', 'schedule-link'], job: ['jobs', 'job-types', 'job-link'] }
    try {
      for (const [name, ready] of pages) {
        const detail = details[name]
        const [from, fromReady] = detail ?? (name === 'runs' ? ['jobs', 'job-types'] : name === 'settings' ? ['audit', 'audit'] : ['settings', 'settings'])
        const go = () => visit(name === 'run' || name === 'job' ? page.getByTestId(detail[2]).filter({ hasText: 'sample.flaky' }).first()
          : detail ? page.getByTestId(detail[2]).first() : page.getByTestId(name === 'runs' ? 'tab-runs' : `nav-${name}`))
        if (detail || name === 'runs') await openFrom(from, fromReady)
        await go() // a fresh visit first, so the skeleton compares layout rather than data that changed since the page was last seen
        await loaded(ready).waitFor()
        await openFrom(from, fromReady)
        await page.waitForTimeout(300)
        let release, before
        pending = new Promise((resolve) => { release = resolve })
        try {
          await go()
          await page.locator('main [data-skeleton]').first().waitFor({ timeout: 5000 })
          // A concurrent partial reload finishing must not dismiss the pending navigation.
          await page.evaluate(() => {
            document.dispatchEvent(new CustomEvent('inertia:finish', { detail: { visit: { method: 'get', async: true, only: ['jobs'] } } }))
            return new Promise((resolve) => requestAnimationFrame(() => requestAnimationFrame(() => resolve())))
          })
          check(await page.locator('main [data-skeleton]').first().isVisible(), `${name}: partial finish dismissed the skeleton`)
          before = await boxes()
          await page.evaluate(() => { window.__cls = 0 })
        } catch (e) {
          throw new Error(`${name}: ${e.message}`)
        } finally {
          pending = null
          release()
        }
        await page.waitForFunction(() => !document.querySelector('main [data-skeleton]'), null, { timeout: 15_000 })
        await loaded(ready).waitFor()
        await page.waitForTimeout(400) // past the 150 ms fade
        const after = await boxes()
        const cls = await page.evaluate(() => window.__cls)
        if (cls >= 0.02) problems.push(`${name}: layout shift ${cls.toFixed(3)}`)
        if (before.length !== after.length) problems.push(`${name}: ${before.length} sections in the skeleton, ${after.length} loaded`)
        else before.forEach((b, i) => { if (b.some((v, k) => Math.abs(v - after[i][k]) > 2)) problems.push(`${name}: section ${i} ${b} -> ${after[i]}`) })
      }
    } finally {
      await page.unrouteAll({ behavior: 'wait' })
    }
    check(problems.length === 0, problems.join('; '))
  })
  await step('date range preset and the filter sheet keep each other in the URL query', async () => {
    await navigate('runs')
    await page.getByTestId('range').click()
    await page.getByTestId('range-15m').click()
    await page.waitForURL(/range=15m/)
    await page.getByTestId('filters').click()
    await page.getByTestId('filter-sheet').waitFor()
    await page.getByTestId('filter-jobName').fill('sample.flaky')
    await page.getByTestId('apply-filters').click()
    await page.waitForURL((u) => u.searchParams.get('jobName') === 'sample.flaky' && u.searchParams.get('range') === '15m')
    await page.getByTestId('clear-filters').click()
    await page.waitForURL((u) => !u.searchParams.has('jobName') && u.searchParams.get('range') === '15m')
  })
  await step('account menu theme switch goes to dark and back to the system setting, keeping the menu open', async () => {
    await page.getByTestId('account').click()
    await page.getByTestId('theme-dark').click()
    check(await page.evaluate(() => document.documentElement.classList.contains('dark')), 'dark not applied')
    await page.getByTestId('theme-system').click()
    check(await page.getByTestId('account-menu').isVisible(), 'menu closed on theme change')
    await page.keyboard.press('Escape')
  })
  await step('notifications open from the account menu and clear the unread count', async () => {
    // The previous step closed the same menu with Escape; a click during its exit animation reopens it and the still-mounted
    // closing layer dismisses it again as an outside click, so wait until it is gone, then until the reopened menu is shown.
    await page.getByTestId('account-menu').waitFor({ state: 'detached' })
    await page.getByTestId('account').click()
    await page.getByTestId('account-menu').waitFor()
    await page.getByTestId('notifications').click()
    await page.getByTestId('notifications-panel').waitFor()
    await page.keyboard.press('Escape')
    await page.waitForFunction(() => !document.querySelector('[data-testid="unread"]'))
  })
  await step('opening any menu, popover, select or sheet moves nothing on the page and keeps a stable scrollbar gutter', async () => {
    const problems = []
    const boxes = () => page.evaluate(() => [...document.querySelectorAll('main, main h1, main [data-slot=card], header')]
      .map((e) => { const r = e.getBoundingClientRect(); return [r.x, r.y, r.width, r.height].map((v) => Math.round(v)) }))
    const overlays = [
      ['runs', 'run-row', 'account', 'account-menu'], ['runs', 'run-row', 'range', 'range-popover'], ['runs', 'run-row', 'filters', 'filter-sheet'],
      ['runs', 'run-row', 'poll-interval', 'poll-5'], ['schedules', 'schedules', 'resume-policy', null], ['retention', 'policy', 'edit-policy', 'policy-sheet'],
      ['runs', 'run-row', null, 'notifications-panel'],
    ]
    for (const [nav, ready, open, shown] of overlays) {
      await navigate(nav)
      await page.getByTestId(ready).first().waitFor()
      await page.waitForTimeout(300)
      const before = await boxes()
      await page.evaluate(() => {
        window.__cls = 0
        new PerformanceObserver((list) => { for (const e of list.getEntries()) window.__cls += e.value }).observe({ type: 'layout-shift' })
      })
      if (open) await page.getByTestId(open).first().click()
      else { await page.getByTestId('account').click(); await page.getByTestId('notifications').click() }
      if (shown) await page.getByTestId(shown).first().waitFor()
      else await page.locator('[role=menu]').waitFor()
      await page.waitForTimeout(400)
      const after = await boxes()
      const what = open ?? 'notifications'
      const gutter = await page.evaluate(() => getComputedStyle(document.documentElement).scrollbarGutter)
      if (gutter !== 'stable') problems.push(`${what}: scrollbar-gutter ${gutter}`)
      const cls = await page.evaluate(() => window.__cls)
      if (cls >= 0.02) problems.push(`${what}: layout shift ${cls.toFixed(3)}`)
      if (before.length !== after.length) problems.push(`${what}: ${before.length} boxes, then ${after.length}`)
      else before.forEach((b, i) => { if (b.some((v, k) => Math.abs(v - after[i][k]) > 2)) problems.push(`${what}: box ${i} ${b} -> ${after[i]}`) })
      await page.keyboard.press('Escape')
      await page.waitForTimeout(300)
    }
    check(problems.length === 0, problems.join('; '))
  })
  await step('polling interval: 30 s shows on the Live pill, is remembered after reload, and Off stops polls', async () => {
    await navigate('runs')
    await page.getByTestId('run-row').first().waitFor()
    check(/5 s/.test(await text('live')), `live pill ${await text('live')}`)
    await page.getByTestId('poll-interval').click()
    await page.getByTestId('poll-30').click()
    await page.waitForFunction(() => /30 s/.test(document.querySelector('[data-testid="live"]')?.textContent ?? ''))
    polls.length = 0
    await page.waitForTimeout(11_000)
    check(polls.filter((p) => p.only.split(',').includes('jobs')).length === 0, `${polls.length} polls within 11 s at 30 s`)
    check(await page.evaluate(() => localStorage.getItem('runwick-dashboard-poll')) === '30', 'choice not stored')
    await page.reload()
    await page.getByTestId('run-row').first().waitFor()
    check(/30 s/.test(await text('live')), `after reload ${await text('live')}`)
    await page.getByTestId('poll-interval').click()
    await page.getByTestId('poll-0').click()
    await page.waitForFunction(() => /Off/.test(document.querySelector('[data-testid="live"]')?.textContent ?? ''))
    polls.length = 0
    await page.waitForTimeout(6_000)
    check(polls.length === 0, `${polls.length} polls while off`)
    await page.getByTestId('poll-interval').click()
    await page.getByTestId('poll-5').click()
    await page.waitForFunction(() => /5 s/.test(document.querySelector('[data-testid="live"]')?.textContent ?? ''))
  })
  await step('queue pause and resume', async () => {
    await page.getByTestId('nav-queues').click()
    await page.getByTestId('queue-pause').first().click()
    await page.getByTestId('confirm').click()
    await page.getByTestId('done').waitFor()
    await page.getByTestId('queue-resume').first().waitFor()
    await page.getByTestId('queue-resume').first().click()
    await page.getByTestId('confirm').click()
    await page.getByTestId('done').waitFor()
    await page.getByTestId('queue-pause').first().waitFor()
  })
  await step('retention page: saving the same policy from the sheet shows a rejection toast (no_change), not an error', async () => {
    await navigate('retention')
    await page.getByTestId('edit-policy').click()
    await page.getByTestId('policy-sheet').waitFor()
    await page.getByTestId('save-policy').click()
    await page.getByTestId('rejected').waitFor()
  })
  await step('status pages: a missing run and an unknown path render in the shell with 404', async () => {
    for (const path of ['/ops/runwick/runs/00000000-0000-4000-8000-000000000001', '/ops/runwick/nowhere']) {
      const visit = await page.goto(`${base}${path}`)
      check(visit.status() === 404, `${path} answered ${visit.status()}`)
      check(await page.getByTestId('status-page').getAttribute('data-status') === '404', `${path} status page`)
      check(await page.getByTestId('nav-jobs').count() === 1, `${path} keeps the shell`)
    }
    await page.getByTestId('status-home').click()
    await page.getByTestId('kpi-created').waitFor() // an unknown path has no section, so the way back is Overview
  })
  await step('sign out: the sign-in page confirms it and lists the three accounts', async () => {
    await page.evaluate(async () => { await fetch('/ops/logout', { method: 'POST' }) })
    await page.goto(`${base}/ops/login?signedOut=1`)
    check(await page.getByRole('status').textContent() === 'You are signed out.', 'signed-out notice')
    for (const user of ['admin', 'operator', 'viewer']) check(await page.getByTestId(`login-${user}`).count() === 1, `${user} account`)
    check(await page.evaluate(() => getComputedStyle(document.body).fontFamily.includes('Space Grotesk')), 'dashboard font')
  })
  await step('operator: hostile display name renders as text in the header and the audit page', async () => {
    await page.goto(`${base}/ops/login/operator?returnUrl=/ops/runwick/audit`)
    await page.getByTestId('audit').waitFor()
    check(await text('user') === hostile, `user ${await text('user')}`)
    await expandSystem()
    check(await page.getByTestId('nav-retention').count() === 1, 'operator retention nav')
    check(await page.locator('header img, main img').count() === 0 && dialogs.length === 0, 'display name executed')
  })
  await step('reduced motion: presses do not scale and nothing animates or transitions', async () => {
    const press = async () => { // hold the press, read the scale, then slide off so it never clicks
      const box = await page.getByTestId('nav-jobs').boundingBox()
      await page.mouse.move(box.x + box.width / 2, box.y + box.height / 2)
      await page.mouse.down()
      await page.waitForTimeout(250)
      const scale = await page.getByTestId('nav-jobs').evaluate((el) => getComputedStyle(el).scale)
      await page.mouse.move(box.x + box.width / 2, box.y + 400)
      await page.mouse.up()
      return scale
    }
    await page.goto(`${base}/ops/runwick/queues`)
    await page.getByTestId('queue-row').first().waitFor()
    const normal = await press()
    check(normal === '0.97', `press scale with motion: ${normal}`)
    await page.emulateMedia({ reducedMotion: 'reduce' })
    try {
      await page.goto(`${base}/ops/runwick/queues`)
      await page.getByTestId('queue-row').first().waitFor()
      const reduced = await press()
      check(reduced === 'none', `press scale under reduced motion: ${reduced}`)
      const moving = await page.evaluate(() => [...document.querySelectorAll('body *')].filter((el) => {
        const cs = getComputedStyle(el), most = (v) => Math.max(...v.split(',').map(parseFloat))
        return most(cs.transitionDuration) > 0.001 || (cs.animationName !== 'none' && most(cs.animationDuration) > 0.001)
      }).map((el) => el.dataset.testid ?? el.tagName).slice(0, 5))
      check(moving.length === 0, `still moving: ${moving}`)
    } finally { await page.emulateMedia({ reducedMotion: null }) }
  })
  await step('no CSP violations or page errors', async () => {
    const csp = await page.evaluate(() => window.__csp)
    check(csp.length === 0, `CSP: ${csp}`)
    check(errors.length === 0, `errors: ${errors}`)
  })
  await step('host Inertia page is unchanged beside the mount', async () => {
    const host = await (await page.context().request.get(`${base}/ops/`)).text()
    check(host.includes('host-secret-user') && host.includes('<title>Host app</title>'), 'host page')
  })
  // Leave the tab on the Runs page for upgrade.js.
  await page.goto(`${base}/ops/runwick`)
  await page.getByTestId('run-row').first().waitFor()
  await page.evaluate(() => { window.__sameDocument = true })
  return results
}
