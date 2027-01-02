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
    if (name === 'workflowDefinitions' || name === 'workflowCompare') return page.getByTestId(`tab-${name}`).click()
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
  const startOrder = async (orderId, businessId) => {
    await page.getByTestId('start').click()
    await page.getByTestId('start-name').click()
    const option = page.getByRole('menuitemradio', { name: 'demo.order', exact: true })
    await option.click()
    // Radix returns focus to the trigger after unmount. An earlier fill can leave the initial {} in place.
    await option.waitFor({ state: 'detached' })
    await page.waitForFunction(() => document.activeElement?.dataset.testid === 'start-name' &&
      document.activeElement.textContent.trim() === 'demo.order')
    const input = JSON.stringify({ orderId, amount: 42 })
    await page.getByTestId('start-input').fill(input)
    await page.getByTestId('start-business').fill(businessId)
    check(await page.getByTestId('start-input').inputValue() === input, 'order input changed before submit')
    const [response] = await Promise.all([
      page.waitForResponse(r => r.request().method() === 'POST' && r.url().endsWith('/workflows:start')),
      page.getByTestId('dialog-start').getByTestId('submit').click(),
    ])
    const sent = response.request().postDataJSON()
    check(sent.name === 'demo.order' && sent.businessId === businessId &&
      sent.input?.orderId === orderId && sent.input?.amount === 42, 'start submitted a different order')
    check(response.status() < 400, `start workflow returned HTTP ${response.status()}`)
    await page.waitForFunction(() => /\/ops\/runwick\/workflows\/[0-9a-f-]{36}$/.test(location.pathname) ||
      document.querySelector('[data-testid="rejected"], [data-testid="failed"], [data-testid="unknown"]'))
    const error = page.locator('[data-testid="rejected"], [data-testid="failed"], [data-testid="unknown"]').first()
    if (await error.isVisible()) throw new Error(await error.innerText())
    await page.waitForURL(/\/ops\/runwick\/workflows\/[0-9a-f-]{36}$/)
  }
  let run = ''

  await step('admin: the Workflows nav, the list and its start action', async () => {
    await page.goto(`${base}/ops/login/admin?returnUrl=/ops/runwick/workflows`)
    await page.getByTestId('start').waitFor()
    await openNav()
    for (const id of ['nav-workflows', 'tab-workflows', 'tab-workflowDefinitions', 'tab-workflowCompare']) check(await page.getByTestId(id).count() === 1, id)
    check(await page.getByTestId('bulk-cancel').count() === 0, 'bulk actions without selection')
    if (await page.getByRole('dialog').filter({ has: page.getByTestId('nav') }).isVisible()) {
      await page.keyboard.press('Escape')
      await page.getByTestId('nav').waitFor({ state: 'hidden' })
    }
  })
  await step('start a demo.order: the page goes to the new run and it waits for approval', async () => {
    await startOrder('o-1', 'e2e-order-1')
    run = page.url()
    check(await text('run-name') === 'demo.order', 'name')
    await state('waiting')
    check(/approval/.test(await text('next')), `next: ${await text('next')}`)
    await page.getByTestId('map-wait').waitFor()
    check(await page.getByTestId('map-lines').locator('path').count() > 0, 'missing edge into wait')
  })
  await step('run headings and step links separate the name and status for screen readers', async () => {
    // Orca may read the raw text with no pause between adjacent flex or grid children,
    // even when a browser's computed accessible name inserts spaces.
    const heading = page.getByRole('heading', { level: 1 })
    check((await heading.textContent()).includes('demo.order, waiting'), 'run name joined to state')
    const link = page.getByTestId('map-step').filter({ hasText: 'charge' }).first()
    check((await link.textContent()).startsWith('charge, succeeded, step'), 'step name joined to state or kind')
    await link.press('Enter')
    const detail = page.getByTestId('step-panel').getByRole('heading', { level: 2 }).first()
    await detail.waitFor()
    check((await detail.textContent()).includes('charge, succeeded'), 'panel name joined to state')
    await page.keyboard.press('Escape')
    await page.waitForURL(run)
    await page.getByTestId('step-panel').waitFor({ state: 'hidden' })
  })
  const poll = async prop => {
    const response = page.waitForResponse(r => r.request().headers()['x-inertia-partial-data']?.split(',').includes(prop), { timeout: 15_000 })
    await page.evaluate(prop => {
      window.__pollDone = false
      const finish = event => {
        if (!event.detail.visit.only.includes(prop)) return
        document.removeEventListener('inertia:finish', finish)
        requestAnimationFrame(() => requestAnimationFrame(() => { window.__pollDone = true }))
      }
      document.addEventListener('inertia:finish', finish)
      document.dispatchEvent(new Event('visibilitychange'))
    }, prop)
    const data = await (await response).json()
    await page.waitForFunction(() => window.__pollDone, null, { timeout: 15_000 })
    return data.props
  }
  const revoke = (ability, prop = 'runClock') => async route => {
    const headers = route.request().headers()
    if (!headers['x-inertia-partial-data']?.split(',').includes(prop)) return route.continue()
    // Ask for complete props, then drop the fingerprints of the original
    // payload. A later poll must not reuse a synthetic grant.
    const response = await route.fetch({ headers: { ...headers, 'x-inertia-held-props': 'none' } })
    const data = await response.json()
    if (data.props.can) data.props.can[ability] = false
    await route.fulfill({ response, headers: { ...response.headers(), 'x-inertia-prop-tags': '' }, json: data })
  }
  await step('a clock-only poll reuses the process map without measuring its nodes', async () => {
    await poll('runClock') // establish both held-prop fingerprints
    await page.evaluate(async () => {
      await document.fonts.ready
      const board = document.querySelector('[data-testid="process-map"]')
      const nodes = [...board.querySelectorAll('[data-node]')]
      let reads = 0
      for (const node of nodes) {
        const measure = node.getBoundingClientRect.bind(node)
        node.getBoundingClientRect = () => { reads++; return measure() }
      }
      window.__mapCheck = () => {
        for (const node of nodes) delete node.getBoundingClientRect
        return { reads, mounted: board.isConnected && nodes.length > 0 && nodes.every(n => n.isConnected) }
      }
    })
    let result
    try {
      const props = await poll('runClock')
      check(props.runClock && !('run' in props) && !('steps' in props) && !('pattern' in props), 'expected a clock-only update')
    } finally {
      result = await page.evaluate(() => window.__mapCheck())
    }
    check(result.mounted && !result.reads, 'map replaced or measured ' + result.reads + ' times')
  })
  await step('a narrower set of visible runs replaces the predictions on the next poll', async () => {
    await page.getByTestId('expected-steps').waitFor()
    await page.route(run, async route => {
      const headers = route.request().headers()
      if (!headers['x-inertia-partial-data']?.split(',').includes('runClock')) return route.continue()
      const response = await route.fetch({ headers: { ...headers, 'x-inertia-held-props': 'none' } })
      const data = await response.json()
      if (data.props.pattern) data.props.pattern = { ...data.props.pattern, steps: [], runs: 0 }
      await route.fulfill({ response, headers: { ...response.headers(), 'x-inertia-prop-tags': '' }, json: data })
    })
    try {
      const props = await poll('runClock')
      check(props.pattern?.runs === 0, 'run refresh omitted the visible pattern')
      check((await text('expected-steps')).includes('No complete step history'), 'stale example steps after a grant change')
    } finally {
      await page.unrouteAll({ behavior: 'wait' })
    }
    await poll('runClock')
  })
  await step('step visits refresh steps and queue-scoped predictions with polling off', async () => {
    const previous = await page.evaluate(() => {
      const interval = localStorage.getItem('runwick-dashboard-poll')
      localStorage.setItem('runwick-dashboard-poll', '0')
      return interval
    })
    // Simulate another save and a narrower grant between viewing the map and opening charge.
    await page.route(url => url.href === run || url.href.startsWith(run + '/steps/'), async route => {
      const headers = route.request().headers()
      if (!headers['x-inertia-partial-data']) return route.continue()
      const response = await route.fetch({ headers: { ...headers, 'x-inertia-held-props': 'none' } })
      const data = await response.json()
      const { run: head, steps, pattern } = data.props
      const panel = route.request().url() !== run
      if (panel && head) {
        head.run.revision++
        head.steps++
        head.readScope = 'current-queue'
      }
      if (panel && steps) {
        const [charge] = steps.items
        steps.items.push({ ...charge, name: 'receipt', ordinal: charge.ordinal + 1, stepId: 'receipt', dependsOn: [charge.stepId] })
      }
      if (pattern) {
        pattern.runs = panel ? 0 : 1
        pattern.steps = panel ? [] : [{ kind: 'step', name: 'restricted-example', seen: 1, usualMs: 200, after: [] }]
      }
      await route.fulfill({ response, headers: { ...response.headers(), 'x-inertia-prop-tags': '' }, json: data })
    })
    try {
      await page.goto(run)
      const map = page.getByTestId('map-step')
      const receipt = map.filter({ hasText: 'receipt' })
      await page.getByText('restricted-example', { exact: true }).waitFor()
      check(await text('live') === 'Off', 'polling still active')
      await map.filter({ hasText: 'charge' }).first().click()
      await page.getByTestId('step-panel').waitFor()
      check(await receipt.count() === 1, 'step visit kept the old step page')
      check((await text('expected-steps')).includes('No complete step history'), 'step visit kept the old queue examples')
      await page.getByRole('tab', { name: 'Steps', exact: true }).click()
      check(await page.getByTestId('step-row').filter({ hasText: 'receipt' }).count() === 1, 'step list disagrees with map')
    } finally {
      await page.unrouteAll({ behavior: 'wait' })
      await page.evaluate(interval => interval == null
        ? localStorage.removeItem('runwick-dashboard-poll') : localStorage.setItem('runwick-dashboard-poll', interval), previous)
      await page.goto(run)
    }
  })
  await step('an unavailable history read offers an inline retry', async () => {
    let calls = 0
    await page.route(run, route => {
      if (route.request().headers()['x-inertia-partial-data'] === 'history' && ++calls === 1) {
        return route.fulfill({ status: 503, json: { code: 'temporarily_unavailable' } })
      }
      return route.continue()
    })
    try {
      await page.getByRole('tab', { name: 'History' }).click()
      const retry = page.getByRole('alert').filter({ hasText: 'Could not load history' }).getByRole('button', { name: 'Try again' })
      await retry.click({ timeout: 5000 })
      await retry.waitFor({ state: 'detached' })
      await page.getByText('No operator commands on this run.').or(page.getByTestId('history')).first().waitFor()
      check(calls === 2, 'expected one failed read and one retry')
    } finally {
      await page.unrouteAll({ behavior: 'wait' })
      await page.goto(run)
    }
  })
  await step('history follows queue access, analysis follows revisions, and clock polls read neither again', async () => {
    let restricted = false, advanced = false, historyReads = 0, analysisReads = 0
    // Simulate another operator changing the run without navigating this tab.
    await page.route(run, async route => {
      const headers = route.request().headers()
      if (!headers['x-inertia-partial-data']) return route.continue()
      const response = await route.fetch({ headers: { ...headers, 'x-inertia-held-props': 'none' } })
      const data = await response.json()
      const { run: head, history, analysis } = data.props
      if (head) {
        if (restricted) head.readScope = 'current-queue'
        if (advanced) head.run.revision++
      }
      if (history) {
        historyReads++
        history.items = [{ commandId: 'fork', operation: 'WorkflowFork', actorSubject: 'operator',
          occurredAt: '2026-01-01T10:00:00Z', expectedRevision: 1, resultingRevision: 2,
          newRunId: restricted ? null : '00000000-0000-0000-0000-000000000001' }]
      }
      if (analysis) {
        analysisReads++
        analysis.gaps = advanced ? [] : ['activation_latency_not_recorded']
      }
      await route.fulfill({ response, headers: { ...response.headers(), 'x-inertia-prop-tags': '' }, json: data })
    })
    try {
      await page.getByRole('tab', { name: 'History' }).click()
      const row = page.getByTestId('history-row')
      await row.getByRole('link').waitFor()
      restricted = true
      await poll('runClock')
      await row.getByRole('link').waitFor({ state: 'detached', timeout: 5000 })
      await row.waitFor()
      check(await row.getByRole('link').count() === 0, 'old fork link returned')
      await page.getByRole('tab', { name: 'Bottlenecks' }).click()
      await page.getByTestId('gaps').waitFor()
      advanced = true
      await poll('runClock')
      await page.getByTestId('gaps').waitFor({ state: 'detached', timeout: 5000 })
      await page.getByTestId('bottlenecks').waitFor()
      await poll('runClock')
      check(historyReads === 2 && analysisReads === 2, `unexpected reads for history (${historyReads}) or analysis (${analysisReads})`)
    } finally {
      await page.unrouteAll({ behavior: 'wait' })
      await page.goto(run)
    }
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
  await step('opening a step resumes pending history, analysis and predicted steps at the new URL', async () => {
    const pending = new Set(['history', 'analysis', 'pattern'])
    let release
    const blocked = new Promise(resolve => { release = resolve })
    const reads = request => request.headers()['x-inertia-partial-data']?.split(',') ?? []
    await page.route(run, async route => {
      if (reads(route.request()).some(name => pending.has(name))) {
        await blocked
        return route.abort()
      }
      return route.continue()
    })
    try {
      const start = (name, action) => Promise.all([
        page.waitForRequest(request => request.url() === run && reads(request).includes(name), { timeout: 10_000 }),
        action(),
      ])
      await start('pattern', () => page.goto(run))
      await start('history', () => page.getByTestId('run-details').click())
      await start('analysis', () => page.getByRole('tab', { name: 'Waterfall' }).click())
      const charge = page.getByTestId('wf-row').filter({ hasText: 'charge' }).getByRole('link').first()
      const panel = await charge.evaluate(link => link.href)
      await Promise.all([
        ...[...pending].map(name => page.waitForResponse(response => response.url() === panel &&
          response.ok() && reads(response.request()).includes(name), { timeout: 10_000 })),
        charge.click(),
      ])
      await page.getByTestId('step-panel').waitFor()
      await page.getByRole('tab', { name: 'Map', exact: true }).click()
      await page.getByTestId('expected-steps').waitFor()
    } finally {
      release()
      await page.unrouteAll({ behavior: 'wait' })
      await page.goto(run)
    }
  })
  await step('workflow list polls keep visible rows while only the paging metadata and stats refresh', async () => {
    await navigate('workflows')
    const links = page.getByTestId('workflow-link')
    await links.first().waitFor()
    const ids = () => links.evaluateAll(rows => rows.map(row => row.href))
    const before = await ids()
    await poll('workflowRows')
    const props = await poll('workflowRows')
    check(props.workflows.observedAt && !('items' in props.workflows) && !('workflowRows' in props), 'unchanged workflow rows were repeated')
    check(JSON.stringify(before) === JSON.stringify(await ids()), 'workflows changed after a partial refresh')
  })
  await step('list polls close Start and Bulk dialogs when grants change and clear the selection', async () => {
    const list = page.url()
    const id = name => page.getByTestId(name)
    for (const [ability, trigger, dialog] of [
      ['wfStart', 'start', 'dialog-start'],
      ['wfBulk', 'bulk-pause', 'dialog-bulk'],
    ]) {
      try {
        if (ability === 'wfBulk') await id('workflow-row').first().getByRole('checkbox').click()
        await id(trigger).click()
        await id(dialog).waitFor()
        await page.route(list, revoke(ability, 'workflowRows'))
        const props = await poll('workflowRows')
        check(props.can?.[ability] === false, 'list poll omitted ' + ability)
        await id(dialog).waitFor({ state: 'detached', timeout: 5000 })
        check(await id(trigger).count() === 0, trigger + ' remained available after loss of grant')
      } finally {
        await page.unrouteAll({ behavior: 'wait' })
      }
      await poll('workflowRows')
      await id('start').waitFor()
      check(await id(dialog).count() === 0 && await id('bulk-pause').count() === 0, 'old dialog or selection returned')
    }
  })
  await step('the map shows renewal observations and a saved checkpoint supersedes an older observation', async () => {
    const sample = async (route) => {
      const response = await route.fetch()
      const data = await response.json()
      if (data.props.run && data.props.steps?.items.length) {
        const detail = data.props.run
        detail.run.state = 'running'
        detail.openWaits = []
        detail.runningSteps = { [data.props.steps.items[0].stepId]: 'charge', shipping: 'Ship parcel' }
      }
      await route.fulfill({ response, json: data })
    }
    await page.route(run, sample)
    try {
      await page.getByTestId('workflow-link').first().click()
      await page.getByTestId('map-running').waitFor()
      check((await text('map-running')).includes('Ship parcel'), 'running step missing')
      check((await text('next')).includes('Ship parcel') && !(await text('next')).includes('charge'), 'stale step in the heading')
    } finally {
      await page.unrouteAll({ behavior: 'wait' })
      await page.goto(run)
    }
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
      const detail = data.props.runClock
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
      await page.unrouteAll({ behavior: 'wait' })
      await page.goto(run)
    }
  })
  await step('reveal the input: a reason is required, the value shows only in the dialog and is gone after it closes', async () => {
    await page.getByTestId('run-actions').click()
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
  await step('run polls dismiss dialogs when their grants are revoked', async () => {
    const id = name => page.getByTestId(name)
    for (const [ability, trigger, dialog, remaining] of [
      ['wfRevealPayload', 'reveal-input', 'reveal-dialog', 'action-pause'],
      ['wfPause', 'action-pause', 'dialog-pause', 'reveal-input'],
    ]) {
      try {
        await id('run-actions').click()
        await id(trigger).click()
        await id(dialog).waitFor()
        // The menu restores focus at the end of its closing animation.
        // Complete that handover before simulating a later poll.
        await id(trigger).waitFor({ state: 'detached' })
        await page.route(run, revoke(ability))
        const props = await poll('runClock')
        check(props.can?.[ability] === false, 'run poll omitted ' + ability)
        await id(dialog).waitFor({ state: 'detached', timeout: 5000 })
        await id('run-actions').press('Enter')
        await id(remaining).waitFor({ timeout: 5000 })
        check(await id(trigger).count() === 0, trigger + ' remained available after loss of grant')
        await page.keyboard.press('Escape')
      } finally {
        await page.unrouteAll({ behavior: 'wait' })
        await page.goto(run)
      }
    }
  })
  for (const action of ['signal', 'wake']) await step(`${action} requires a new selection when the chosen wait ends during a poll`, async () => {
    let phase = 0
    await page.route(run, async route => {
      const headers = route.request().headers()
      if (!headers['x-inertia-partial-data']?.split(',').includes('runClock')) return route.continue()
      const response = await route.fetch({ headers: { ...headers, 'x-inertia-held-props': 'none' } })
      const data = await response.json()
      const detail = data.props.run
      detail.run.revision += phase
      const wait = detail.openWaits[0]
      if (action === 'wake') {
        Object.assign(wait, { kind: 'sleep', eventName: null })
        detail.allowedActions.push('wake')
      }
      if (phase === 1) detail.openWaits = []
      if (phase === 2) wait.waitId = 'replacement-wait'
      await route.fulfill({ response, headers: { ...response.headers(), 'x-inertia-prop-tags': '' }, json: data })
    })
    try {
      await poll('runClock')
      await page.getByTestId('map-wait').click()
      const choice = page.getByTestId(`${action}-wait`)
      const submit = page.getByTestId('submit')
      await choice.waitFor()
      check(await submit.isEnabled(), 'current wait unavailable')
      for (phase of [1, 2]) {
        await poll('runClock')
        await page.getByTestId('accept-moved').click()
        await page.getByTestId('missing-wait').waitFor({ timeout: 5000 })
        check(await submit.isDisabled(), 'ended wait still actionable')
        check((await choice.isDisabled()) === (phase === 1), 'wrong wait options')
      }
      await choice.click()
      await page.getByRole('menuitemradio').click()
      await page.getByTestId('missing-wait').waitFor({ state: 'detached' })
      check(await submit.isEnabled(), 'explicit replacement selection ignored')
    } finally {
      await page.unrouteAll({ behavior: 'wait' })
      await page.goto(run)
    }
  })
  await step('pause with a preview, then resume', async () => {
    await page.getByTestId('run-actions').click()
    await page.getByTestId('action-pause').click()
    await page.getByTestId('dialog-pause').waitFor()
    await page.getByTestId('submit').click()
    await page.getByTestId('done').waitFor()
    await page.getByTestId('action-resume').waitFor()
    check(/paused/.test(await text('next')), `next while paused: ${await text('next')}`)
    await page.getByTestId('action-resume').click()
    await page.getByTestId('submit').click()
    await page.getByTestId('send-signal').waitFor()
  })
  await step('send the approval signal: the run sleeps, then completes; the history lists both commands', async () => {
    await page.getByTestId('map-wait').filter({ hasText: 'approval' }).click()
    await page.getByTestId('json').fill('"approved"')
    await page.getByTestId('submit').click()
    await state('completed')
    const closed = page.getByTestId('map-closed-wait')
    await closed.filter({ hasText: 'approval' }).waitFor()
    const timing = await closed.evaluateAll(boxes => Object.fromEntries(boxes.map(box =>
      [box.firstElementChild.textContent.toLowerCase(), box.lastElementChild.textContent])))
    check(await page.getByTestId('map-wait').count() === 0, 'completed approval still actionable')
    await page.getByTestId('map-end').waitFor()
    // Both parcels have their own incoming approval and outgoing sleep edge.
    // A line into the gap between the boxes is not a recorded dependency.
    await page.waitForFunction(() => {
      const parcels = [...document.querySelectorAll('[data-testid="map-step"]')].filter(el => el.textContent.includes('ship #'))
      const paths = [...document.querySelectorAll('[data-testid="map-lines"] path')]
      return parcels.length === 2 && paths.length === 6 && parcels.every(el => {
        const box = el.getBoundingClientRect()
        const touches = point => point.x >= box.left - 1 && point.x <= box.right + 1 &&
          point.y >= box.top - 1 && point.y <= box.bottom + 1
        const endpoint = (p, end) => p.getPointAtLength(end ? p.getTotalLength() : 0).matrixTransform(p.getScreenCTM())
        return paths.some(p => touches(endpoint(p, true))) && paths.some(p => touches(endpoint(p, false)))
      })
    }, null, { timeout: 5000 })
    await page.getByRole('tab', { name: 'Waterfall' }).click()
    await page.getByTestId('view-bars').click()
    await page.getByTestId('waterfall').waitFor()
    check(await page.getByRole('img', { name: /^wait: approval: waiting, / }).count() === 0, 'completed approval still waiting')
    for (const wait of ['approval', 'sleep']) {
      const bar = page.getByRole('img', { name: new RegExp(`^wait: ${wait}: resolved, \\d`) })
      check(await bar.count() === 1 && timing[wait] === await bar.innerText(), `missing or mistimed resolved ${wait}`)
    }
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
    const size = page.viewportSize()
    try {
      await page.setViewportSize({ width: 390, height: 800 })
      await page.getByRole('tab', { name: 'Map', exact: true }).click()
      const parcels = page.getByTestId('map-step').filter({ hasText: 'ship #' })
      await parcels.nth(1).waitFor()
      const [a, b] = await parcels.evaluateAll(nodes => nodes.map(n => n.getBoundingClientRect().toJSON()))
      check(a.top === b.top && a.right < b.left && b.right <= 390, 'phone map shows parallel shipments in sequence or offscreen')
      await parcels.nth(1).press('Enter')
      await page.getByTestId('step-panel').waitFor()
      check(await text('step-name') === labels[1], 'panel omitted the selected shipment number')
    } finally {
      await page.setViewportSize(size ?? { width: 1280, height: 800 })
    }
  })
  await step('a stale run link recovers the first page, removes only the cursor and can load more', async () => {
    await page.goto(`${run}?limit=1&cursor=AAAAAAAAAAAAAAAA`)
    await page.waitForURL(`${run}?limit=1`, { timeout: 15_000 })
    await page.getByRole('tab', { name: 'Steps', exact: true }).click()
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
    check(await page.getByTestId('step-row').count() === 2, 'opening a step dropped merged pages')
    await page.getByTestId('back-to-run').click()
    await page.waitForURL(`${run}?limit=1`)
    check(await page.getByTestId('step-row').count() === 2, 'closing a step dropped merged pages')
  })
  await step('phone step panel: keyboard order, Escape, focus and a revoked rerun grant', async () => {
    const size = page.viewportSize()
    const id = name => page.getByTestId(name)
    const focused = name => page.waitForFunction(name => document.activeElement?.dataset.testid === name, name, { timeout: 5000 })
    try {
      await page.setViewportSize({ width: 390, height: 800 })
      await page.goto(run)
      const charge = id('map-step').filter({ hasText: 'charge' }).first()
      await charge.press('Enter')
      await focused('back-to-run')
      const panelUrl = await charge.evaluate(link => link.href)
      await page.waitForURL(panelUrl)
      check(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth + 1), 'panel wider than phone')
      for (let i = 0; i < 16; i++) {
        await page.keyboard.press('Tab')
        if (await id('tabs').evaluate(el => el.contains(document.activeElement))) break
      }
      check(await id('tabs').evaluate(el => el.contains(document.activeElement)), 'Tab skipped the map controls below the panel')
      await id('action-rerun').press('Enter')
      await id('dialog-rerun').waitFor()
      await page.keyboard.press('Escape')
      await focused('action-rerun')
      await id('action-rerun').press('Enter')
      await id('dialog-rerun').waitFor()
      await page.route(panelUrl, revoke('wfRerun'))
      const props = await poll('step')
      check(props.can?.wfRerun === false, 'step poll omitted current grants')
      await id('dialog-rerun').waitFor({ state: 'hidden' })
      check(await id('action-rerun').count() === 0, 'rerun remained available after loss of grant')
      await focused('back-to-run')
      await id('back-to-run').evaluate(link => {
        window.__backEvent = { clicked: false }
        document.addEventListener('keydown', event => {
          window.__backEvent.target = event.target.dataset.testid ?? event.target.tagName
          window.__backEvent.prevented = event.defaultPrevented
        }, { capture: true, once: true })
        link.addEventListener('click', () => { window.__backEvent.clicked = true }, { once: true })
      })
      await page.keyboard.press('Escape')
      const backEvent = await page.evaluate(() => window.__backEvent)
      check(backEvent.clicked, 'Escape did not activate Back to run after revocation ' + JSON.stringify(backEvent))
      await page.waitForURL(run).catch(error => { throw new Error('Back to run activated but navigation failed: ' + error.message) })
      await focused('map-step')
      check(await charge.evaluate(el => {
        const rect = el.getBoundingClientRect()
        return document.activeElement === el && rect.top >= 56 && rect.bottom <= innerHeight
      }), 'closing the panel did not restore visible focus to charge')
    } finally {
      await page.unrouteAll({ behavior: 'wait' })
      await page.setViewportSize(size ?? { width: 1280, height: 800 })
    }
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
  await step('a later revision refreshes merged steps even after the last cursor (simulated earlier revision)', async () => {
    const url = `${run}?limit=1`
    await page.goto(url)
    await page.getByRole('tab', { name: 'Steps', exact: true }).click()
    const rows = page.getByTestId('step-row')
    const load = page.getByTestId('load-more')
    await rows.first().waitFor()
    // Hide the last parcel on the initial poll and the cursor response.
    // The following live poll will see the actual three-step run.
    const earlier = async route => {
      const request = route.request()
      const headers = request.headers()
      if (!headers['x-inertia-partial-data']?.split(',').includes('run')) return route.continue()
      const response = await route.fetch({ headers: { ...headers, 'x-inertia-held-props': 'none' } })
      const data = await response.json()
      data.props.run.run.revision--
      data.props.run.steps = 2
      data.props.run.run.state = 'running'
      if (new URL(request.url()).searchParams.has('cursor')) data.props.steps.next = null
      await route.fulfill({ response, headers: { ...response.headers(), 'x-inertia-prop-tags': '' }, json: data })
    }
    await page.route(url + '*', earlier)
    try {
      await poll('runClock')
      await state('running')
      await load.click()
      await rows.nth(1).waitFor()
      await load.waitFor({ state: 'detached' })
      const unchanged = await poll('runClock')
      check(!unchanged.steps && await rows.count() === 2, 'clock poll replaced the merged page')
    } finally {
      await page.unrouteAll({ behavior: 'wait' })
    }
    await poll('runClock')
    await load.waitFor({ timeout: 5000 })
    check(await rows.count() === 1, 'a newer revision did not replace the first page')
    await load.click()
    await rows.nth(1).waitFor()
    await load.click()
    await rows.nth(2).waitFor()
    await page.getByRole('tab', { name: 'Map', exact: true }).click()
    await page.getByTestId('map-end').waitFor()
    check(await page.getByTestId('map-step').count() === 3, 'completed map dropped a parcel')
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
      await page.unrouteAll({ behavior: 'wait' })
      await page.setViewportSize(size ?? { width: 1280, height: 800 })
    }
  })
  await step('100 keyed steps stay grouped on a phone, with a failed count and keyboard access', async () => {
    const size = page.viewportSize()
    const parallel = async route => {
      if (!route.request().headers()['x-inertia']) return route.continue()
      const response = await route.fetch()
      const data = await response.json()
      const ship = data.props.steps?.items.find(s => s.name === 'ship')
      if (ship) {
        data.props.steps.items = Array.from({ length: 100 }, (_, i) => ({
          ...ship, stepId: 'parcel-' + i, ordinal: i, dependsOn: [],
          state: ({ 0: 'pending', 1: 'unknown', 99: 'failed' })[i] ?? 'succeeded',
        }))
        data.props.run.waitHistory = null
      }
      await route.fulfill({ response, json: data })
    }
    await page.goto(`${base}/ops/runwick/workflows`)
    await page.route(run, parallel)
    try {
      await page.setViewportSize({ width: 390, height: 800 })
      await page.getByTestId('workflow-link').first().press('Enter')
      const summary = page.getByTestId('parallel-summary')
      await summary.waitFor()
      check(/ship × 100/.test(await summary.innerText()) && /1 failed/.test(await summary.innerText()), 'missing parallel status')
      await summary.press('Enter')
      const steps = page.getByTestId('process-map').getByTestId('map-step')
      check(await steps.count() === 100, 'parallel steps missing')
      for (const state of ['pending', 'unknown']) {
        const box = steps.filter({ hasText: state })
        check(await box.count() === 1 && await box.locator('.tabler-icon-check').count() === 0, `${state} step marked successful`)
      }
      check(await steps.locator('.tabler-icon-check').count() === 97, 'only succeeded steps should have checkmarks')
      await steps.last().focus()
      check((await steps.last().innerText()).includes('failed'), 'failed step hidden')
      check(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth + 1), 'horizontal page overflow')
      check((await page.getByTestId('process-map').boundingBox()).height < 800, 'map taller than phone')
      await summary.press('Space')
      check(!await steps.first().isVisible(), 'group did not collapse')
    } finally {
      await page.unrouteAll({ behavior: 'wait' })
      await page.setViewportSize(size ?? { width: 1280, height: 800 })
    }
  })
  await step('list: the lookup finds the run by business ID, the state chips filter, and the run opens from the row', async () => {
    await page.goto(`${base}/ops/runwick/workflows`)
    check(await page.getByTestId('lookup-go').isDisabled(), 'empty business ID accepted')
    await page.getByTestId('lookup-business').fill('e2e-order-1')
    const [request] = await Promise.all([
      page.waitForRequest(r => r.method() === 'POST' && r.url().endsWith('/workflows:lookup')),
      page.getByTestId('lookup-go').click(),
    ])
    const lookup = request.postDataJSON()
    check(lookup.name === 'demo.order' && lookup.businessId === 'e2e-order-1' && !('attributes' in lookup), 'wrong business ID lookup')
    await page.getByTestId('lookup-link').first().waitFor()
    check(await page.getByTestId('lookup-link').count() === 1, 'lookup result')
    check(!page.url().includes('e2e-order-1'), 'business ID in the URL')
    await page.getByText('Workflow and attributes', { exact: true }).click()
    await page.getByTestId('lookup-name').click()
    const refund = page.getByRole('menuitemradio', { name: 'demo.refund', exact: true })
    await refund.waitFor()
    check(await page.getByRole('menuitemradio', { name: 'Any', exact: true }).count() === 0, 'unscoped business ID lookup offered')
    await refund.click()
    await page.getByTestId('lookup-link').waitFor({ state: 'detached' })
    await page.getByTestId('state-completed').click()
    await page.waitForURL(/state=completed/)
    await page.getByTestId('workflow-row').first().waitFor()
    await page.getByTestId('workflow-link').first().click()
    await page.waitForURL(run)
  })
  await step('stop the next order before both shipments and resume it once', async () => {
    await navigate('workflows')
    await startOrder('o-stop', 'e2e-order-stop')
    await state('waiting')
    const request = page.getByRole('button', { name: /Stop before this step\s*, ship$/ })
    await request.click()
    await page.getByTestId('submit').click()
    await page.getByTestId('step-stop').waitFor()
    check((await text('step-stop')).includes('Stop requested before ship'), 'request confused with a hold')
    await page.getByTestId('run-actions').click()
    check(await text('action-resume') === 'Remove stop', 'pending request cannot be removed')
    await page.getByTestId('action-resume').click()
    await page.getByTestId('submit').click()
    await page.getByTestId('step-stop').waitFor({ state: 'detached' })
    await state('waiting')
    await request.click()
    check((await text('dialog-pause')).includes('ship'), 'wrong stop target')
    await page.getByTestId('submit').click()
    await page.getByTestId('step-stop').waitFor()
    await page.getByTestId('send-signal').click()
    await page.getByTestId('json').fill('"approved"')
    await page.getByTestId('submit').click()
    await page.waitForFunction(() => document.querySelector('[data-testid="step-stop"]')?.textContent.includes('Stopped before ship'), undefined, { timeout: 30000 })
    check(await page.getByTestId('map-step').filter({ hasText: 'ship' }).count() === 0, 'shipment started before resume')
    await page.getByTestId('action-resume').click()
    await page.getByTestId('submit').click()
    await state('completed')
    check(await page.getByTestId('map-step').filter({ hasText: 'ship' }).count() === 2, 'missing shipment after resume')
  })
  await step('a recorded final target is visible without offering to resume a closed run', async () => {
    await state('completed')
    const url = page.url()
    await page.route(url, async route => {
      if (!route.request().headers()['x-inertia-partial-data']) return route.continue()
      const response = await route.fetch({ headers: { ...route.request().headers(), 'x-inertia-held-props': 'none' } })
      const data = await response.json()
      if (data.props.run) data.props.run.stopTargetAtClose = 'ship'
      await route.fulfill({ response, headers: { ...response.headers(), 'x-inertia-prop-tags': '' }, json: data })
    })
    try {
      await poll('runClock')
      await page.getByTestId('step-stop-ended').waitFor()
      check((await text('step-stop-ended')).includes('ship'), 'missing final target')
      check(!await page.getByTestId('action-resume').count(), 'closed run offered resume')
      await page.getByTestId('run-actions').click()
      await page.getByRole('menu').waitFor()
      check(!await page.getByTestId('action-resume').count(), 'closed run offered resume in More')
      await page.keyboard.press('Escape')
    } finally {
      await page.unroute(url)
    }
  })
  await page.goto(run)
  await step('rerun from charge: preview repeated work and require fresh approval', async () => {
    await page.getByTestId('map-step').first().click()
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
    await page.getByRole('tab', { name: 'Steps', exact: true }).click()
    check(await page.getByTestId('step-row').count() === 1, 'earlier shipments shown before fresh approval')
    await page.getByTestId('step-row').getByRole('link', { name: 'charge', exact: true }).click()
    await page.getByTestId('superseded').waitFor()
    check(await page.getByTestId('attempt-row').count() === 1, 'earlier try counted in generation 2')
    check(await page.getByTestId('superseded').locator('tbody tr').count() === 1, 'expected one replaced charge')
    await page.getByTestId('back-to-run').click()
    await page.waitForURL(run)
  })
  await step('cancel the replacement generation and verify both operator decisions in history', async () => {
    await page.getByTestId('run-actions').click()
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
    await page.getByTestId('run-actions').click()
    await page.getByTestId('action-edit-and-rerun').click()
    const editor = page.getByTestId('dialog-edit-and-rerun')
    await editor.getByTestId('load-input').click()
    await page.waitForFunction(() => document.querySelector('[data-testid="json"]')?.value.includes('o-1'))
    const expire = async route => {
      if (!route.request().headers()['x-inertia']) return route.continue()
      // This fixture changes the run outside the store. Request its full value even
      // when a prior poll already holds the fingerprint of the unchanged real run.
      const response = await route.fetch({ headers: { ...route.request().headers(), 'x-inertia-held-props': 'none' } })
      const data = await response.json()
      const detail = data.props.run
      if (detail) {
        detail.run.detailExpired = true
        detail.detailExpiredAt = data.props.runClock.observedAt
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
          await page.locator(`[data-testid="workflow-link"][href$="/${run.split('/').pop()}"]`).click()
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
      await page.unrouteAll({ behavior: 'wait' })
    }
  })
  const branches = []
  for (const action of ['fork', 'edit-and-rerun']) {
    await step(`${action}: verify the new input and follow the source link back to generation 2`, async () => {
      await page.goto(run)
      await state('cancelled')
      const fork = action === 'fork'
      if (fork) await page.getByTestId('map-step').first().click()
      else await page.getByTestId('run-actions').click()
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
      await page.getByTestId('run-actions').click()
    await page.getByTestId('reveal-input').click()
      await page.getByTestId('reveal-reason').fill('check branch input')
      await page.getByTestId('reveal-go').click()
      await page.getByTestId('revealed').waitFor()
      check((await text('revealed')).includes(fork ? 'o-1' : 'replacement-only'), 'wrong branch input')
      await page.keyboard.press('Escape')
      await page.getByTestId('run-details').click()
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
  await step('Next freezes the relative workflow range from the latest held poll', async () => {
    await page.goto(`${base}/ops/runwick/workflows?range=15m&state=cancelled&limit=1`)
    const link = page.getByTestId('workflow-link')
    await link.waitFor()
    const first = await link.getAttribute('href')
    await poll('workflowRows')
    const props = await poll('workflowRows')
    check(!('workflowRows' in props) && props.workflows.cursorFrom, 'held paging metadata missing')
    await page.getByTestId('next').click()
    await page.waitForURL(/cursor=/)
    const params = new URL(page.url()).searchParams
    check(!params.has('range') && params.get('from') === props.workflows.cursorFrom, 'range moved during paging')
    check(params.get('state') === 'cancelled' && await link.getAttribute('href') !== first, 'Next returned the first workflow')
  })
  await step('compensation requires a selected effect and checkpoints one refund without reopening the order', async () => {
    await page.goto(run)
    await page.getByTestId('run-actions').click()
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
    await page.getByRole('tab', { name: 'Steps', exact: true }).click()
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
  await step('attribute pages keep the relative range, the filtered count and the private cursor', async () => {
    const list = `${base}/ops/runwick/workflows`
    await page.goto(list)
    // Two waiting orders and a failing refund share one private attribute.
    // The start form has no attribute editor, so seed them via the same POST.
    const tenant = await page.evaluate(() => crypto.randomUUID())
    for (const name of ['demo.order', 'demo.order', 'demo.refund']) {
      const id = await page.evaluate(() => crypto.randomUUID())
      const response = await page.request.post(list + ':start', {
        maxRedirects: 0,
        headers: { 'X-Inertia': 'true', 'X-Runwick-Command-Id': id,
          'X-Runwick-Csrf': await page.locator('meta[name="runwick-csrf"]').getAttribute('content') },
        data: { name, input: name === 'demo.order' ? { orderId: id, amount: 1 } : { orderId: id }, attributes: { tenant } },
      })
      check(response.status() === 303, `start ${name} returned HTTP ${response.status()}`)
      await page.goto(new URL(response.headers().location, base).href)
      await state(name === 'demo.order' ? 'waiting' : 'needs attention')
    }
    await page.goto(list + '?range=15m&state=waiting&version=1&limit=1')
    await page.getByTestId('lookup-business').fill('e2e-order-1')
    await page.getByText('Workflow and attributes', { exact: true }).click()
    check(await page.getByTestId('lookup').getByLabel(/^Attribute name/).count() === 2, 'duplicate attribute form')
    await page.getByTestId('attr-key-0').fill('tenant')
    await page.getByTestId('attr-value-0').fill(tenant)
    const submit = async button => {
      const pending = page.waitForResponse(r => r.url().startsWith(list + ':filter'))
      await page.getByTestId(button).click()
      const response = await pending
      check(response.ok(), `filter returned HTTP ${response.status()}`)
      check(!response.url().includes(tenant) && !new URL(response.url()).searchParams.has('cursor'), 'private filter in URL')
      return response
    }
    const response = await submit('attr-go')
    const body = response.request().postDataJSON()
    check(body.attributes?.tenant === tenant && !('name' in body) && !('businessId' in body), 'business ID fields in attribute filter')
    const first = await response.json()
    await page.getByTestId('attr-more').waitFor()
    check(await text('attr-total') === '2 matching runs', 'count includes the refund')
    const second = (await submit('attr-more')).request().postDataJSON()
    check(first.cursorFrom && first.cursorFrom === second.cursorFrom && first.workflows.next === second.cursor, 'lost cursor or exact range')
    const links = page.getByTestId('attr-link')
    await links.nth(1).waitFor()
    check(await links.first().getAttribute('href') !== await links.nth(1).getAttribute('href'), 'duplicate attribute page')
    await page.getByTestId('attr-value-0').fill('new-tenant')
    check(await links.count() === 0, 'old attribute result survived editing')
    await page.getByTestId('needs-attention').click()
    await page.waitForURL(u => u.searchParams.get('state') === 'needs_attention')
    const params = new URL(page.url()).searchParams
    check(params.get('range') === '15m' && params.get('version') === '1' && params.get('limit') === '1', 'shortcut dropped the active filters')
    await page.getByTestId('workflow-link').filter({ hasText: 'demo.refund' }).waitFor()
  })
  await step('definitions and compare pages load with the sample worker listed', async () => {
    await navigate('workflowDefinitions')
    await page.getByTestId('definition-row').first().waitFor()
    const example = async route => {
      const response = await route.fetch()
      const data = await response.json()
      const charge = { kind: 'step', name: 'charge', seen: 3, usualMs: 200, after: [] }
      data.props.pattern = { name: 'demo.order', version: 1, runs: 3, steps: [
        charge, { ...charge, name: 'ship', seen: 2, after: [{ kind: 'step', name: 'charge' }] },
      ] }
      await route.fulfill({ response, headers: { ...response.headers(), 'x-inertia-prop-tags': '' }, json: data })
    }
    const url = '**/workflows/definitions?*'
    await page.route(url, example)
    try {
      await page.getByTestId('definition-row').first().getByText('View steps').click()
      await page.getByTestId('pattern-lines').locator('path').waitFor({ state: 'attached' })
      check(await page.getByTestId('pattern-lines').getAttribute('stroke-dasharray') === '5 5', 'expected a dashed link')
      check((await text('expected-steps')).includes('2 of 3 runs'), 'missing frequency')
      await page.unroute(url, example)
      const props = await poll('stats')
      check(props.pattern && !(await text('expected-steps')).includes('2 of 3 runs'), 'definition kept a previous example')
    } finally {
      await page.unrouteAll({ behavior: 'wait' })
    }
    await navigate('workflowCompare')
    await page.getByTestId('compare-go').waitFor()
  })
  await step('losing Workflows.Read during a step poll replaces details with a 403 page', async () => {
    await page.goto(run)
    await page.getByTestId('map-step').first().click()
    await page.getByTestId('step-panel').waitFor()
    await poll('step')
    // Change the shared session without navigating the open document.
    const denied = page.waitForResponse(r => r.status() === 403 &&
      r.request().headers()['x-inertia-partial-data']?.split(',').includes('step'), { timeout: 15_000 })
    await page.evaluate(async () => {
      await fetch('/ops/login/viewer?returnUrl=/ops/runwick/queues')
      document.dispatchEvent(new Event('visibilitychange'))
    })
    await denied
    await page.getByTestId('status-page').waitFor({ timeout: 15_000 })
    check(await page.getByTestId('status-page').getAttribute('data-status') === '403', 'missing forbidden status')
    check(await page.getByTestId('step-panel').count() === 0 && await page.getByTestId('run-name').count() === 0,
      'revoked workflow still visible')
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
