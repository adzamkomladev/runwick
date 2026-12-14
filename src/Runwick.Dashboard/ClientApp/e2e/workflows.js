// Chromium, the operator drill of 24 §18 on the sample host's demo.order workflow (RUNWICK_DASH_WORKFLOWS=1): start, watch it wait,
// the waterfall, graph and table, an audited reveal, pause and resume, a signal to finish it, the business-ID lookup, and a user
// without Workflows.Read. Run by browser.sh through `playwright-cli run-code`; browser.sh replaces the port.
async page => {
  const base = 'http://127.0.0.1:5791'
  const results = [], dialogs = [], errors = []
  const step = async (name, fn) => {
    try { await fn(); results.push(`pass  ${page.context().browser().browserType().name()}: ${name}`) } catch (e) { results.push(`FAIL  ${page.context().browser().browserType().name()}: ${name}: ${e.message.split('\n').filter((l) => l.trim()).slice(0, 1).concat(e.message.split('\n').filter((l) => l.trim()).slice(1).slice(-4)).join(' | ')}`) }
  }
  const check = (ok, what) => { if (!ok) throw new Error(what) }
  const text = (id) => page.getByTestId(id).first().textContent()
  // At narrow widths (including browser zoom) the navigation lives
  // in a sheet. Wait for it before checking which grants expose links.
  const openNav = async () => {
    const trigger = page.getByRole('button', { name: 'Open navigation', exact: true })
    const nav = page.getByTestId('nav')
    await nav.or(trigger).first().waitFor()
    if (!await nav.isVisible()) await trigger.click()
    await nav.waitFor()
  }
  const navigate = async name => {
    await openNav()
    await page.getByTestId(`nav-${name}`).click()
    await page.getByRole('dialog').filter({ has: page.getByTestId('nav') }).waitFor({ state: 'hidden' })
  }
  const state = (s) => page.waitForFunction((want) => document.querySelector('[data-testid="run-state"]')?.textContent === want, s, { timeout: 60_000 })
  // The previous flow's page is still open and polling a host that browser.sh restarts between flows; its failed polls are not this flow's.
  await page.goto('about:blank')
  page.on('dialog', (d) => { dialogs.push(d.message()); d.dismiss() })
  page.on('pageerror', (e) => errors.push(e.message))
  await page.context().addInitScript(() => {
    window.__csp = []
    document.addEventListener('securitypolicyviolation', (e) => window.__csp.push(`${e.violatedDirective} ${e.blockedURI} at ${location.pathname} on <${e.target?.tagName?.toLowerCase?.() ?? '?'} ${e.target?.getAttribute?.('data-slot') ?? ''} ${e.target?.getAttribute?.('data-testid') ?? ''} class="${String(e.target?.getAttribute?.('class') ?? '').slice(0, 60)}"> line ${e.lineNumber}:${e.columnNumber} ${e.sourceFile ?? ''} sample=${e.sample ?? ''} html=${e.target?.outerHTML?.slice(0, 200) ?? `(${e.target?.nodeName ?? 'no target'}: the element was not connected)`} script=${document.currentScript?.src ?? 'none'} stack=${new Error().stack?.split('\n').slice(1, 6).join(' | ') ?? ''}`))
  })
  let run = ''

  await step('admin: the Workflows nav, the list and its start action', async () => {
    await page.goto(`${base}/ops/login/admin?returnUrl=/ops/runwick/workflows`)
    await page.getByTestId('start').waitFor()
    await openNav()
    for (const nav of ['workflows', 'workflowDefinitions', 'workflowCompare']) check(await page.getByTestId(`nav-${nav}`).count() === 1, `nav-${nav}`)
    if (await page.getByRole('dialog').filter({ has: page.getByTestId('nav') }).isVisible()) {
      await page.keyboard.press('Escape')
      await page.getByTestId('nav').waitFor({ state: 'hidden' })
    }
  })
  await step('start a demo.order: the page goes to the new run and it waits for approval', async () => {
    await page.getByTestId('start').click()
    await page.getByTestId('start-name').selectOption('demo.order') // the host registers demo.refund too (drill.js)
    await page.getByTestId('start-input').fill('{"orderId":"o-1","amount":42}')
    await page.getByTestId('start-business').fill('e2e-order-1')
    await page.getByTestId('submit').click()
    await page.waitForURL(/\/ops\/runwick\/workflows\/[0-9a-f-]{36}$/)
    run = page.url()
    check(await text('run-name') === 'demo.order', 'name')
    await state('waiting')
    check(/approval/.test(await text('next')), `next: ${await text('next')}`)
    check(await page.getByTestId('wait').count() === 1, 'open wait card')
  })
  await step('steps: waterfall bars, the graph and the keyboard table alternative', async () => {
    await page.getByRole('tab', { name: 'Waterfall' }).click()
    await page.getByTestId('waterfall').waitFor()
    await page.getByTestId('view-graph').click()
    await page.getByTestId('step-graph').waitFor()
    check(await page.getByTestId('step-graph').getAttribute('data-recorded') === 'true', 'graph drawn from recorded dependencies')
    await page.getByTestId('view-table').click()
    await page.getByTestId('step-row').first().waitFor()
    check(await page.getByTestId('step-row').count() >= 1, 'step rows')
    await page.getByRole('tab', { name: 'Bottlenecks' }).click()
    await page.getByTestId('bottlenecks').waitFor()
    // Analysis deliberately excludes intended waits from its ranked delays.
    await page.getByRole('tab', { name: 'Waterfall' }).click()
    await page.getByTestId('view-bars').click()
    await page.getByTestId('waterfall').waitFor()
    const approval = page.getByRole('img', { name: /^wait: approval: waiting, / })
    check(await approval.count() === 1, 'open approval missing or duplicated after analysis')
  })
  await step('a three-day approval has a duration label without a trace backend (synthetic elapsed time)', async () => {
    await navigate('workflows')
    await page.getByTestId('workflow-link').first().waitFor()
    const synthetic = async (route) => {
      const request = route.request()
      if (new URL(request.url()).origin !== base) return route.abort()
      if (request.url() !== run || !request.headers()['x-inertia']) return route.continue()
      const response = await route.fetch()
      const data = await response.json()
      const detail = data.props.run
      if (detail) {
        const age = 3 * 86400_000
        detail.observedAt = new Date(Date.parse(detail.observedAt) + age).toISOString()
        detail.elapsedMs += age
      }
      await route.fulfill({ response, json: data })
    }
    await page.route('**/*', synthetic)
    try {
      await page.getByTestId('workflow-link').first().click()
      await page.waitForURL(run)
      await page.getByRole('tab', { name: 'Bottlenecks' }).click()
      await page.getByTestId('bottlenecks').waitFor()
      await page.getByRole('tab', { name: 'Waterfall' }).click()
      await page.getByTestId('waterfall').waitFor()
      check(await page.getByRole('img', { name: 'wait: approval: waiting, 3 d', exact: true }).count() === 1, 'missing three-day wait label')
    } finally {
      await page.unroute('**/*', synthetic)
      await page.goto(run)
    }
  })
  await step('reveal the input: a reason is required, the value shows only in the dialog and is gone after it closes', async () => {
    await page.getByTestId('reveal-input').click()
    await page.getByTestId('reveal-dialog').waitFor()
    check(await page.getByTestId('reveal-go').isDisabled(), 'go is enabled without a reason')
    await page.getByTestId('reveal-reason').fill('support case 12')
    await page.getByTestId('reveal-go').click()
    await page.getByTestId('revealed').waitFor()
    check((await text('revealed')).includes('o-1'), 'value')
    await page.keyboard.press('Escape')
    await page.getByTestId('reveal-dialog').waitFor({ state: 'detached' })
    check(!(await page.content()).includes('"orderId"'), 'input left in the page')
    check(!JSON.stringify(await page.evaluate(() => window.history.state ?? null)).includes('o-1'), 'input in history state')
  })
  await step('pause with a preview, then resume', async () => {
    await page.getByTestId('action-pause').click()
    await page.getByTestId('dialog-pause').waitFor()
    await page.getByTestId('submit').click()
    await page.getByTestId('done').waitFor()
    await page.getByTestId('action-resume').waitFor()
    check(/paused/.test(await text('next')), `next while paused: ${await text('next')}`)
    await page.getByTestId('action-resume').click()
    await page.getByTestId('submit').click()
    await page.getByTestId('action-pause').waitFor()
  })
  await step('send the approval signal: the run sleeps, then completes; the history lists both commands', async () => {
    await page.getByTestId('send-signal').click()
    await page.getByTestId('json').fill('"approved"')
    await page.getByTestId('submit').click()
    await state('completed')
    await page.getByRole('tab', { name: 'Waterfall' }).click()
    await page.getByTestId('view-bars').click()
    await page.getByTestId('waterfall').waitFor()
    check(await page.getByRole('img', { name: /^wait: approval: waiting, / }).count() === 0, 'completed approval still waiting')
    await page.getByTestId('view-graph').click()
    // The two parcels ran as one fan-out after the charge (the approval wait between them is followed through to it).
    await page.waitForFunction(() => [...document.querySelectorAll('[data-testid="graph-node"]')]
      .some((n) => n.dataset.after === 'charge' && n.textContent.includes('ship #') && n.querySelectorAll('a').length === 2))
    await page.getByRole('tab', { name: 'History' }).click()
    await page.waitForFunction(() => document.querySelectorAll('[data-testid="history-row"]').length >= 2)
  })
  await step('keyboard and screen-reader labels identify the same two shipments in every view', async () => {
    await page.getByRole('tab', { name: 'Waterfall' }).click()
    await page.getByTestId('view-bars').click()
    const bars = page.getByTestId('waterfall')
    const toggle = bars.getByRole('button', { name: 'Collapse ship', expanded: true, exact: true })
    await toggle.focus()
    await page.keyboard.press('Space')
    const expand = bars.getByRole('button', { name: 'Expand ship', expanded: false, exact: true })
    await expand.waitFor()
    const ships = bars.getByRole('link', { name: /^ship #\d+$/ })
    check(await ships.count() === 0, 'collapsed shipment links still accessible')
    await page.keyboard.press('Enter')
    await toggle.waitFor()
    const labels = await ships.allTextContents()
    check(new Set(labels).size === 2 && labels.length === 2, 'shipment labels not distinct')
    const targets = new Map()
    for (const label of labels) {
      const bar = bars.getByRole('img', { name: new RegExp(`^${label}: succeeded, \\d`) })
      check(await bar.count() === 1, `${label}: missing state or duration`)
      targets.set(label, await bars.getByRole('link', { name: label, exact: true }).getAttribute('href'))
    }
    check(new Set(targets.values()).size === 2, 'shipments share a step link')
    await page.getByTestId('view-graph').click()
    const graph = page.getByRole('list', { name: 'Steps by their recorded dependencies' })
    for (const [label, href] of targets) {
      const node = graph.getByRole('link', { name: `${label} succeeded`, exact: true })
      check(await node.getAttribute('href') === href, `${label}: graph link differs`)
    }
    await page.getByTestId('view-table').click()
    const table = page.getByRole('table').filter({ has: page.getByRole('columnheader', { name: 'Generation' }) })
    for (const [label, href] of targets) {
      const row = table.getByRole('row').filter({ has: page.getByRole('link', { name: label, exact: true }) })
      check(await row.getByRole('cell', { name: 'succeeded', exact: true }).count() === 1, `${label}: state missing`)
      const open = row.getByRole('link', { name: `Open step ${label}`, exact: true })
      check(await open.getAttribute('href') === href, `${label}: table action differs`)
    }
  })
  await step('a stale run link recovers the first page, removes only the cursor and can load more', async () => {
    await page.goto(`${run}?limit=1&cursor=AAAAAAAAAAAAAAAA`)
    await page.waitForURL(`${run}?limit=1`, { timeout: 15_000 })
    const rows = page.getByTestId('step-row')
    await rows.first().waitFor()
    check(await rows.count() === 1 && (await rows.first().textContent()).includes('charge'), 'wrong first page')
    await page.getByTestId('load-more').click()
    await rows.nth(1).waitFor()
    check(await rows.count() === 2, 'wrong merged step count')
  })
  await step('step attempts show measured process usage and explain overlapping work', async () => {
    await page.getByTestId('step-row').first().getByRole('link', { name: 'charge', exact: true }).click()
    const usage = page.getByTestId('attempt-usage').first()
    await usage.waitFor()
    const reading = await usage.innerText()
    check(/^CPU .+ · alloc .+ · peak .+/.test(reading) && !/NaN|undefined/.test(reading), `process usage: ${reading}`)
    check((await page.locator('main').innerText()).includes('other work overlapping it counts too'), 'missing process-wide attribution')
  })
  for (const view of ['Steps', 'Waterfall']) await step(`${view}: a first-page poll cannot reset a later page during Load more`, async () => {
    const url = `${run}?limit=1`
    await page.goto(url)
    await page.getByRole('tab', { name: view, exact: true }).click()
    const rows = view === 'Steps' ? page.getByTestId('step-row') : page.getByTestId('wf-row').getByRole('link')
    await rows.first().waitFor()
    let release
    const blocked = new Promise(resolve => { release = resolve })
    const isPoll = r => r.url() === url && r.headers()['x-inertia-partial-data']?.split(',').includes('steps')
    const hold = async route => {
      if (isPoll(route.request())) await blocked
      await route.continue()
    }
    await page.route(url, hold)
    try {
      const poll = page.waitForRequest(isPoll, { timeout: 15_000 })
      await page.evaluate(() => document.dispatchEvent(new Event('visibilitychange')))
      await poll
      const button = page.getByRole('button', { name: view === 'Steps' ? 'Load more steps' : 'Load more', exact: true })
      await button.and(page.locator(':disabled')).waitFor({ timeout: 5000 })
      release()
      await button.click()
      await rows.nth(1).waitFor()
      await button.click()
      await rows.nth(2).waitFor({ timeout: 10_000 })
      check(await rows.count() === 3, 'expected three merged steps after a concurrent poll')
    } finally {
      release()
      await page.unrouteAll({ behavior: 'wait' })
    }
  })
  await step('long step labels and text states at 390 and 640 CSS pixels (synthetic label)', async () => {
    const size = page.viewportSize()
    const label = 'charge-' + 'reference'.repeat(12)
    const rename = async route => {
      if (!route.request().headers()['x-inertia']) return route.continue()
      const response = await route.fetch()
      const data = await response.json()
      for (const s of data.props.steps?.items ?? []) if (s.name === 'charge') s.name = label
      await route.fulfill({ response, json: data })
    }
    await page.goto(`${base}/ops/runwick/workflows`)
    await page.route(run, rename)
    try {
      await page.getByTestId('workflow-link').first().press('Enter')
      await page.waitForURL(run)
      await page.getByRole('tab', { name: 'Waterfall' }).click()
      for (const width of [390, 640]) {
        await page.setViewportSize({ width, height: 800 })
        for (const view of ['bars', 'graph', 'table']) {
          await page.getByTestId(`view-${view}`).click()
          const row = page.getByTestId({ bars: 'wf-row', graph: 'graph-node', table: 'step-row' }[view]).filter({ hasText: label }).first()
          const link = row.getByRole('link', { name: new RegExp(`^${label}`) })
          await link.waitFor({ timeout: 5000 })
          check((await row.textContent()).includes('succeeded'), `${width} ${view}: state missing`)
          if (view === 'bars') {
            const bar = row.getByRole('img', { name: new RegExp(`^${label}: succeeded, `) })
            check((await bar.boundingBox())?.width > 48, `${width}: bar collapsed`)
          }
          const overflow = await page.evaluate(() => document.documentElement.scrollWidth - innerWidth)
          check(overflow <= 1, `${width} ${view}: ${overflow}px page overflow`)
        }
      }
    } finally {
      await page.unroute(run, rename)
      await page.setViewportSize(size ?? { width: 1280, height: 800 })
    }
  })
  await step('list: the lookup finds the run by business ID, the state chips filter, and the run opens from the row', async () => {
    await page.goto(`${base}/ops/runwick/workflows`)
    await page.getByTestId('lookup-business').fill('e2e-order-1')
    await page.getByTestId('lookup-go').click()
    await page.getByTestId('lookup-link').first().waitFor()
    check(await page.getByTestId('lookup-link').count() === 1, 'lookup result')
    check(!page.url().includes('e2e-order-1'), 'business ID in the URL')
    await page.getByTestId('state-completed').click()
    await page.waitForURL(/state=completed/)
    await page.getByTestId('workflow-row').first().waitFor()
    await page.getByTestId('workflow-link').first().click()
    await page.waitForURL(run)
  })
  await step('rerun from charge: preview repeated work and require fresh approval', async () => {
    await page.getByTestId('step-row').first().getByRole('link', { name: 'charge', exact: true }).click()
    await page.getByTestId('action-rerun').click()
    const dialog = page.getByTestId('dialog-rerun')
    await dialog.getByText(/^Run again \(3\)$/).waitFor()
    await dialog.getByText(/^Wait for fresh input/).waitFor()
    check((await dialog.innerText()).includes('may repeat effects'), 'missing repeated-effect warning')
    await dialog.getByTestId('reason').fill('verify order recovery')
    check(await dialog.getByTestId('submit').isDisabled(), 'rerun enabled without acknowledgment')
    await dialog.getByTestId('acknowledge').click()
    await dialog.getByTestId('submit').click()
    await page.waitForURL(run)
    await state('waiting')
    check(await text('generation') === '2' && /approval/.test(await text('next')), 'expected fresh generation 2 approval')
    check(await page.getByTestId('step-row').count() === 1, 'earlier shipments shown before fresh approval')
    await page.getByTestId('step-row').getByRole('link', { name: 'charge', exact: true }).click()
    await page.getByTestId('superseded').waitFor()
    check(await page.getByTestId('attempt-row').count() === 1, 'earlier try counted in generation 2')
    check(await page.getByTestId('superseded').locator('tbody tr').count() === 1, 'expected one replaced charge')
    await page.getByTestId('back-to-run').click()
    await page.waitForURL(run)
  })
  await step('cancel the replacement generation and verify both operator decisions in history', async () => {
    await page.getByTestId('action-cancel').click()
    const dialog = page.getByTestId('dialog-cancel')
    await dialog.getByTestId('reason').fill('stop replacement order')
    await dialog.getByTestId('acknowledge').click()
    await dialog.getByTestId('submit').click()
    await state('cancelled')
    await page.getByRole('tab', { name: 'History' }).click()
    for (const action of ['Rerun', 'Cancel']) {
      const rows = page.getByTestId('history-row').filter({ has: page.getByRole('cell', { name: action, exact: true }) })
      await rows.first().waitFor()
      check(await rows.count() === 1, `${action} recorded more than once`)
    }
  })
  await step('retention clears loaded history and timings and ends deferred loading (synthetic expiry)', async () => {
    await page.getByRole('tab', { name: 'Bottlenecks' }).click()
    await page.getByTestId('bottlenecks').waitFor()
    await page.getByTestId('action-edit-and-rerun').click()
    const editor = page.getByTestId('dialog-edit-and-rerun')
    await editor.getByTestId('load-input').click()
    await page.waitForFunction(() => document.querySelector('[data-testid="json"]')?.value.includes('o-1'))
    const expire = async route => {
      if (!route.request().headers()['x-inertia']) return route.continue()
      const response = await route.fetch()
      const data = await response.json()
      const detail = data.props.run
      if (detail) {
        detail.run.detailExpired = true
        detail.detailExpiredAt = detail.observedAt
        detail.hasResult = detail.hasError = false
        detail.steps = detail.failedSteps = 0
        data.props.steps = { expired: true }
      }
      await route.fulfill({ response, json: data })
    }
    await page.route(run, expire)
    try {
      for (const visit of ['poll', 'fresh']) {
        if (visit === 'fresh') {
          await navigate('workflows')
          await page.getByTestId('workflow-link').first().click()
        }
        await page.getByTestId('detail-expired').waitFor({ timeout: 30_000 })
        if (visit === 'poll') {
          check(await editor.getByTestId('json').inputValue() === '', 'expired input retained in replacement editor')
          check(await editor.getByTestId('load-input').count() === 0, 'expired input can be reloaded')
          await page.keyboard.press('Escape')
        }
        await page.getByRole('tab', { name: 'Bottlenecks' }).click()
        check(await page.getByTestId('analysis-expired').count() === 1, `${visit}: expired analysis still loaded or loading`)
        await page.getByRole('tab', { name: 'History' }).click()
        check(await page.getByTestId('history-row').count() === 0, `${visit}: retained expired history`)
        check(await page.getByText('Operator history is no longer kept for this run.').count() === 1, `${visit}: missing history expiry notice`)
        await page.getByRole('tab', { name: 'Steps', exact: true }).click()
        check(await page.getByTestId('step-row').count() === 0 && await page.getByTestId('reveal-input').count() === 0, 'retained expired steps or reveal')
      }
    } finally {
      await page.unroute(run, expire)
    }
  })
  const branches = []
  for (const action of ['fork', 'edit-and-rerun']) {
    await step(`${action}: verify the new input and follow the source link back to generation 2`, async () => {
      await page.goto(run)
      await state('cancelled')
      const fork = action === 'fork'
      if (fork) await page.getByTestId('step-row').getByRole('link', { name: 'charge', exact: true }).click()
      await page.getByTestId(`action-${action}`).click()
      const dialog = page.getByTestId(`dialog-${action}`)
      await dialog.getByTestId('preview').getByText(fork ? /^Run again \(1\)$/ : /replacement input below/).waitFor()
      if (!fork) {
        check(await dialog.getByTestId('json').inputValue() === '', 'source input loaded without a reveal')
        await dialog.getByTestId('json').fill('{"orderId":"replacement-only","amount":7}')
      }
      await dialog.getByTestId('business-id').fill(`e2e-${action}`)
      check(await dialog.getByTestId('submit').isDisabled(), 'missing acknowledgment gate')
      await dialog.getByTestId('acknowledge').click()
      await dialog.getByTestId('submit').click()
      await page.waitForURL(url => url.href !== run && /\/workflows\/[0-9a-f-]{36}$/.test(url.pathname))
      branches.push(page.url())
      await state('waiting')
      check(await text('generation') === '1' && /approval/.test(await text('next')), 'missing independent approval')
      check(!(await page.content()).includes('replacement-only'), 'input in run page')
      await page.getByTestId('reveal-input').click()
      await page.getByTestId('reveal-reason').fill('check branch input')
      await page.getByTestId('reveal-go').click()
      await page.getByTestId('revealed').waitFor()
      check((await text('revealed')).includes(fork ? 'o-1' : 'replacement-only'), 'wrong branch input')
      await page.keyboard.press('Escape')
      const lineage = page.getByTestId('lineage')
      check((await lineage.innerText()).includes(fork ? 'Source (fork)' : 'Source (edit)'), 'source kind')
      await lineage.getByRole('link', { name: 'open' }).click()
      await page.waitForURL(run)
      await state('cancelled')
      check(await text('generation') === '2', 'source generation changed')
    })
  }
  await step('bulk cancellation previews both branches and leaves one decision on each', async () => {
    check(new Set(branches).size === 2, 'missing a branch')
    await page.goto(`${base}/ops/runwick/workflows`)
    for (const branch of branches) {
      const link = page.locator(`a[href="${new URL(branch).pathname}"]`)
      const row = page.getByTestId('workflow-row').filter({ has: link })
      await row.getByRole('checkbox', { name: 'select', exact: true }).click()
    }
    await page.getByTestId('bulk-cancel').click()
    const dialog = page.getByTestId('dialog-bulk')
    check(await dialog.getByTestId('submit').isDisabled(), 'bulk enabled before preview')
    await dialog.getByTestId('bulk-preview').click()
    await dialog.getByTestId('bulk-items').waitFor()
    check(await dialog.getByText('ready', { exact: true }).count() === 2, 'both branches must be ready')
    await dialog.getByTestId('submit').click()
    await dialog.waitFor({ state: 'detached' })
    for (const branch of branches) {
      await page.goto(branch)
      await state('cancelled')
      await page.getByRole('tab', { name: 'History' }).click()
      const rows = page.getByTestId('history-row')
      await rows.first().waitFor()
      check(await rows.count() === 1 && (await rows.first().innerText()).includes('Cancel'), 'branch history')
    }
  })
  await step('compensation requires a selected effect and checkpoints one refund without reopening the order', async () => {
    await page.goto(run)
    await page.getByTestId('action-compensate').click()
    const dialog = page.getByTestId('dialog-compensate')
    const target = dialog.getByRole('checkbox', { name: /^Include / })
    await target.waitFor()
    await dialog.getByTestId('reason').fill('return the cancelled charge')
    await dialog.getByTestId('acknowledge').click()
    await target.click()
    check(await dialog.getByTestId('submit').isDisabled(), 'empty compensation enabled')
    await target.click()
    await dialog.getByTestId('submit').click()
    await dialog.waitFor({ state: 'detached' })
    const refund = page.getByTestId('step-row').filter({ has: page.getByRole('link', { name: 'refund', exact: true }) })
    await refund.first().waitFor({ timeout: 60_000 })
    check(await refund.count() === 1 && (await refund.innerText()).includes('succeeded'), 'expected one successful refund')
    await state('cancelled')
    await page.reload()
    await page.getByRole('tab', { name: 'History' }).click()
    const rows = page.getByTestId('history-row').filter({ has: page.getByRole('cell', { name: 'Compensate', exact: true }) })
    await rows.first().waitFor()
    check(await rows.count() === 1, 'compensation history')
  })
  await step('definitions and compare pages load with the sample worker listed', async () => {
    await navigate('workflowDefinitions')
    await page.getByTestId('definition-row').first().waitFor()
    await navigate('workflowCompare')
    await page.getByTestId('compare-go').waitFor()
  })
  await step('viewer: no Workflows nav and the page is a 403 in the shell', async () => {
    await page.context().clearCookies()
    await page.goto(`${base}/ops/login/viewer?returnUrl=/ops/runwick/queues`)
    await openNav()
    await page.getByTestId('nav-queues').waitFor()
    check(await page.getByTestId('nav-workflows').count() === 0, 'viewer sees nav-workflows')
    const visit = await page.goto(`${base}/ops/runwick/workflows`)
    check(visit.status() === 403, `status ${visit.status()}`)
    check(await page.getByTestId('status-page').getAttribute('data-status') === '403', 'status page')
  })
  await step('no CSP violations, dialogs or page errors', async () => {
    const csp = await page.evaluate(() => window.__csp)
    check(csp.length === 0, `CSP ${csp.join(' ;; ')}`)
    check(dialogs.length === 0 && errors.length === 0, `dialogs=${dialogs} errors=${errors}`)
  })
  return results
}
