// Chromium, on the sample host with RUNWICK_DASH_WORKFLOWS=1. The operator drill with three identities (admin, operator, and a viewer
// without Workflows.Read) on demo.refund: start from JSON, a permanent failure, two tabs at one revision (a retry wins, the other tab's
// supplied result is stale), an invalid then a valid result, pause, resume, signal and wake, audit and reveal, direct URLs refused.
// Then, on a waiting demo.order: polling stops in a hidden tab, recovers after going offline and after back/forward (bfcache), focus
// and filters survive a poll, keyboard-only operation, accessible names, a narrow viewport and 200% zoom. browser.sh replaces the port.
async page => {
  const base = 'http://127.0.0.1:5791'
  const results = [], dialogs = [], errors = []
  const step = async (name, fn) => {
    // A timeout names the locator it waited for (the call log's "waiting for" line), not only "Timeout exceeded".
    try { await fn(); results.push(`pass  chromium: drill: ${name}`) } catch (e) {
      const lines = e.message.split('\n'), waited = lines.find((l) => /waiting for/.test(l))?.trim()
      results.push(`FAIL  chromium: drill: ${name}: ${lines[0]}${waited ? ` (${waited})` : ''}`)
    }
  }
  const check = (ok, what) => { if (!ok) throw new Error(what) }
  const ctx = page.context()
  const watch = (p) => {
    p.on('dialog', (d) => { dialogs.push(d.message()); d.dismiss() })
    p.on('pageerror', (e) => errors.push(e.message))
  }
  // The previous flow's page is still open and polling a host that browser.sh restarts between flows; its failed polls are not this flow's.
  await page.goto('about:blank')
  watch(page)
  const text = (id, p = page) => p.getByTestId(id).first().textContent()
  const runState = (want, p = page) => p.waitForFunction((s) => document.querySelector('[data-testid="run-state"]')?.textContent === s.replaceAll('_', ' '), want, { timeout: 60_000 })
  const signIn = async (user, path) => {
    await ctx.clearCookies()
    await page.goto(`${base}/ops/login/${user}?returnUrl=${encodeURIComponent(path)}`)
  }
  // Polls are partial reloads; count the requests and their successful answers by the props they name.
  const polls = [], answered = []
  const only = (r) => { const d = r.headers()['x-inertia-partial-data']; return d ? [...new Set(d.split(','))] : null }
  page.on('request', (r) => { const o = only(r); if (o) polls.push({ at: Date.now(), only: o }) })
  page.on('response', (r) => { const o = only(r.request()); if (o && r.status() === 200) answered.push({ at: Date.now(), only: o }) })
  const pollsOf = (prop, since = 0, list = polls) => list.filter((p) => p.at > since && p.only.includes(prop))
  const waitPoll = async (prop, since, timeout, list = polls) => {
    const until = Date.now() + timeout
    while (pollsOf(prop, since, list).length === 0 && Date.now() < until) await page.waitForTimeout(250)
    return pollsOf(prop, since, list).length > 0
  }
  await ctx.addInitScript(() => {
    window.__csp = []
    window.__shows = []
    document.addEventListener('securitypolicyviolation', (e) => window.__csp.push(`${e.violatedDirective} ${e.blockedURI} at ${location.pathname} on <${e.target?.tagName?.toLowerCase?.() ?? '?'} ${e.target?.getAttribute?.('data-slot') ?? ''} ${e.target?.getAttribute?.('data-testid') ?? ''} class="${String(e.target?.getAttribute?.('class') ?? '').slice(0, 60)}"> line ${e.lineNumber}:${e.columnNumber} ${e.sourceFile ?? ''} sample=${e.sample ?? ''}`))
    window.addEventListener('pageshow', (e) => window.__shows.push(e.persisted))
  })
  const hide = (p, hidden) => p.evaluate((h) => {
    Object.defineProperty(document, 'hidden', { configurable: true, get: () => h })
    document.dispatchEvent(new Event('visibilitychange'))
  }, hidden)
  // Presses Tab until the focused element has this test ID (or, given 'role=x', this role).
  const tabTo = async (target, p = page, max = 120) => {
    for (let i = 0; i < max; i++) {
      await p.keyboard.press('Tab')
      if (await p.evaluate((t) => (t.startsWith('role=') ? document.activeElement?.getAttribute('role') === t.slice(5)
        : document.activeElement?.dataset?.testid === t), target)) return true
    }
    return false
  }
  let refund = '', quote = '', order = ''
  const chooseWorkflow = async name => {
    await page.getByTestId('start-name').click()
    const option = page.getByRole('menuitemradio', { name, exact: true })
    await option.click()
    await option.waitFor({ state: 'detached' })
    await page.waitForFunction(name => document.activeElement?.dataset.testid === 'start-name' &&
      document.activeElement.textContent.trim() === name, name)
  }

  // ---- Operator drill: admin starts, operator recovers, viewer is refused ------------------------------------------------------------

  await step('admin: start demo.refund from JSON; the run needs an operator with a safe code and its actions', async () => {
    await signIn('admin', '/ops/runwick/workflows')
    await page.getByTestId('start').click()
    await chooseWorkflow('demo.refund')
    await page.getByTestId('start-input').fill('{"orderId":"r-1"}')
    await page.getByTestId('start-business').fill('drill-refund-1')
    await page.getByTestId('submit').click()
    await page.waitForURL(/\/ops\/runwick\/workflows\/[0-9a-f-]{36}$/)
    refund = page.url()
    await runState('needs_attention')
    check(/Needs an operator/.test(await text('next')), `next: ${await text('next')}`)
    await page.getByTestId('failed-steps').waitFor()
    check((await text('failed-steps')).includes('pricing_unavailable'), 'safe error code')
    check(!(await page.content()).includes('refused the quote'), 'error message in the page')
    await page.getByTestId('failed-step-link').click()
    await page.getByTestId('action-retry').waitFor()
    await page.getByTestId('action-supply-result').waitFor()
    quote = page.url()
  })
  await step('recording off: failed attempts show no fabricated process usage', async () => {
    const usage = page.getByTestId('attempt-usage')
    await usage.first().waitFor()
    check((await usage.allInnerTexts()).every(value => value === '—'), 'expected unavailable usage on every try')
  })
  let tabB = null
  await step('operator, two tabs at one revision: the retry wins and the supplied result from the other tab is refused as stale', async () => {
    await signIn('operator', new URL(quote).pathname)
    await page.getByTestId('action-retry').waitFor()
    tabB = await ctx.newPage()
    watch(tabB)
    await tabB.goto(quote)
    await tabB.getByTestId('action-supply-result').click()
    await tabB.getByTestId('dialog-supply-result').waitFor()
    await tabB.getByTestId('json').fill('7')
    await tabB.getByTestId('reason').fill('drill: from the older tab')
    await hide(tabB, true) // a background tab: no poll moves its revision
    try {
      await page.getByTestId('action-retry').click()
      await page.getByTestId('dialog-retry').waitFor()
      await page.getByTestId('submit').click()
      await page.getByTestId('done').waitFor()
      await page.waitForURL(refund) // an applied retry returns to the run: the step has no record until it runs again
      await tabB.getByTestId('submit').click()
      await tabB.getByTestId('rejected').waitFor()
      check((await text('rejected', tabB)).includes('stale_revision'), `older tab: ${await text('rejected', tabB)}`)
    } finally {
      await tabB.close()
      tabB = null
      await page.bringToFront()
    }
  })
  await step('the retry fails again; an invalid result is refused, a valid one is applied once', async () => {
    if (page.url() !== refund) await page.goto(refund)
    await page.getByTestId('failed-step-link').click({ timeout: 60_000 }) // offered again once the retried step has failed
    await page.waitForURL(quote)
    await page.getByTestId('superseded').waitFor() // the first failure, replaced by the retry
    await page.getByTestId('action-supply-result').click()
    await page.getByTestId('dialog-supply-result').waitFor()
    await page.getByTestId('json').fill('"not a number"')
    await page.getByTestId('reason').fill('drill: wrong type')
    await page.getByTestId('submit').click()
    await page.getByTestId('rejected').waitFor()
    await page.getByTestId('json').fill('7')
    await page.getByTestId('reason').fill('drill: quoted by phone')
    await page.getByTestId('submit').click()
    await page.getByTestId('done').waitFor()
    await page.getByTestId('back-to-run').click()
    await runState('waiting')
  })
  await step('pause during the wait, resume, send the confirmation, wake the cool-off: the run completes', async () => {
    if (page.url() !== refund) await page.goto(refund)
    await runState('waiting')
    await page.getByTestId('run-actions').click()
    await page.getByTestId('action-pause').click()
    await page.getByTestId('submit').click()
    await page.getByTestId('action-resume').waitFor()
    check(await page.getByTestId('send-signal').count() === 0, 'signal offered while paused')
    await page.getByTestId('action-resume').click()
    await page.getByTestId('submit').click()
    await page.getByTestId('send-signal').click()
    await page.getByTestId('json').fill('"confirmed"')
    await page.getByTestId('submit').click()
    await page.waitForFunction(() => /Sleeping until/.test(document.querySelector('[data-testid="next"]')?.textContent ?? ''), null, { timeout: 60_000 })
    await page.getByTestId('run-actions').click()
    await page.getByTestId('action-wake').click()
    await page.getByTestId('dialog-wake').waitFor()
    await page.getByTestId('submit').click()
    await runState('completed')
    await page.getByRole('tab', { name: 'History' }).click()
    await page.waitForFunction(() => document.querySelectorAll('[data-testid="history-row"]').length >= 5)
    const history = await text('history')
    for (const op of ['RetryStep', 'SupplyResult', 'Pause', 'Resume', 'Wake']) check(history.includes(op), `history lacks ${op}`)
  })
  await step('admin: the audit names the operator as text, the result reveal is audited, earlier generations stay on the step page', async () => {
    await signIn('admin', new URL(refund).pathname)
    await page.getByTestId('run-details').click()
    await page.getByTestId('load-audit').click()
    await page.getByTestId('audit').waitFor()
    const audit = await text('audit')
    check(audit.includes('WorkflowSupplyResult') && audit.includes('WorkflowRetryStep'), 'audit rows')
    check(audit.includes('<img src=x onerror=alert(2)>'), 'hostile operator name not shown as text')
    check(await page.locator('main img').count() === 0, 'an <img> was created')
    await page.getByTestId('run-actions').click()
    await page.getByTestId('reveal-result').click()
    await page.getByTestId('reveal-reason').fill('drill check')
    await page.getByTestId('reveal-go').click()
    await page.getByTestId('revealed').waitFor()
    check((await text('revealed')).includes('rf_r-1_7'), `result ${await text('revealed')}`)
    await page.keyboard.press('Escape')
    await page.goto(quote)
    await page.getByTestId('superseded').waitFor()
    check(await page.locator('[data-testid="superseded"] tbody tr').count() >= 2, 'both replaced records listed')
  })
  await step('a parked stream read offers a signal bound to the recipient wait', async () => {
    await page.goto(`${base}/ops/runwick/workflows`)
    await page.getByTestId('start').click()
    await chooseWorkflow('demo.receipt')
    await page.getByTestId('start-input').fill('{"orderId":"manual-1"}')
    await page.getByTestId('start-business').fill('drill-receipt-1')
    await page.getByTestId('submit').click()
    await runState('waiting')
    const wait = page.getByTestId('map-wait').filter({ hasText: 'recipient' })
    await wait.waitFor()
    check(await page.getByTestId('send-signal').count() === 1, 'stream read has no signal action')
    await page.getByTestId('send-signal').click()
    check(await page.getByTestId('signal-wait').innerText() === 'recipient (read)', 'wrong stream wait selected')
    await page.getByTestId('json').fill('"customer"')
    await page.getByTestId('submit').click()
    await runState('needs_attention')
  })
  await step('void step: only explicit null can record manual completion and it is audited once', async () => {
    await page.getByTestId('failed-step-link').click()
    await page.getByTestId('action-supply-result').click()
    await page.getByTestId('reason').fill('receipt sent manually')
    check(await page.getByTestId('submit').isDisabled(), 'empty input accepted as a void result')
    await page.getByTestId('json').fill('true')
    await page.getByTestId('submit').click()
    await page.getByTestId('rejected').waitFor()
    check((await text('rejected')).includes('workflow_result_type_mismatch'), 'wrong refusal for non-null result')
    await page.getByTestId('json').fill('null')
    await page.getByTestId('submit').click()
    await page.getByTestId('done').waitFor()
    await page.getByTestId('back-to-run').click()
    await runState('completed')
    await page.getByTestId('run-details').click()
    await page.getByTestId('load-audit').click()
    await page.getByTestId('audit').waitFor()
    check((await text('audit')).split('WorkflowSupplyResult').length === 2, 'expected exactly one supply audit')
  })
  await step('viewer without Workflows.Read: no nav, the run and step URLs are 403 pages, a hand-made control POST is 403', async () => {
    await signIn('viewer', '/ops/runwick/queues')
    await page.getByTestId('nav-queues').waitFor()
    check(await page.getByTestId('nav-workflows').count() === 0, 'nav-workflows')
    const status = await page.evaluate(async (url) => (await fetch(`${url}/pause`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json', 'X-Inertia': 'true', 'X-Runwick-Command-Id': crypto.randomUUID(),
        'X-Runwick-Csrf': document.querySelector('meta[name="runwick-csrf"]').content },
      body: JSON.stringify({ expectedRevision: 1, expectedGeneration: 1 }),
    })).status, new URL(refund).pathname)
    check(status === 403, `POST answered ${status}`)
    for (const url of [refund, quote]) {
      const visit = await page.goto(url)
      check(visit.status() === 403, `${url}: ${visit.status()}`)
      check(await page.getByTestId('status-permission').textContent() === 'Workflows.Read', 'permission not named')
      check(!(await page.content()).includes('drill-refund-1'), 'business ID on a refused page')
    }
  })

  // ---- The run page under real browser conditions -------------------------------------------------------------------------------------

  await step('admin: a demo.order waits for approval (an open run whose page polls)', async () => {
    await signIn('admin', '/ops/runwick/workflows')
    await page.getByTestId('start').click()
    await chooseWorkflow('demo.order')
    await page.getByTestId('start-input').fill('{"orderId":"o-9","amount":9}')
    await page.getByTestId('submit').click()
    await page.waitForURL(/\/ops\/runwick\/workflows\/[0-9a-f-]{36}$/)
    order = page.url()
    await runState('waiting')
  })
  await step('a hidden tab sends no polls; becoming visible sends one at once', async () => {
    await hide(page, true)
    const from = Date.now()
    await page.waitForTimeout(11_000)
    check(pollsOf('run', from).length === 0, `${pollsOf('run', from).length} polls while hidden`)
    const shown = Date.now()
    await hide(page, false)
    await page.waitForTimeout(1_500)
    check(pollsOf('run', shown).length === 1, `${pollsOf('run', shown).length} polls on becoming visible`)
  })
  await step('offline: failed polls raise no error and keep the page; back online, polling recovers on its own', async () => {
    await ctx.setOffline(true)
    try {
      await page.waitForTimeout(12_000)
      check(await page.locator('iframe, dialog[open]').count() === 0, 'an error modal opened')
      check(await text('run-state') === 'waiting', 'page content lost')
    } finally { await ctx.setOffline(false) }
    const online = Date.now()
    check(await waitPoll('run', online, 45_000, answered), 'no successful poll within 45 s of going back online')
  })
  let restored = null
  await step('back/forward: returning to the run shows its current state and polling resumes', async () => {
    await page.goto(`${base}/ops/runwick/queues`)
    await page.getByTestId('nav-queues').waitFor()
    await page.goBack()
    await page.getByTestId('run-name').waitFor()
    restored = await page.evaluate(() => window.__shows.at(-1) ?? null)
    check(await text('run-state') === 'waiting', 'state')
    check(await waitPoll('run', Date.now(), 12_000), 'no poll after returning')
    check(!JSON.stringify(await page.evaluate(() => window.history.state ?? null)).includes('o-9'), 'input in history state')
  })
  results.push(`pass  chromium: drill: note: the back navigation ${restored === true ? 'came from the bfcache' : 'reloaded the page (no bfcache entry)'}`)
  await step('focus and filters survive a poll on the list', async () => {
    await page.goto(`${base}/ops/runwick/workflows?state=waiting`)
    await page.getByTestId('workflow-row').first().waitFor()
    await page.getByTestId('lookup-business').focus()
    await page.keyboard.type('typed-while-polling')
    const from = Date.now()
    check(await waitPoll('workflows', from, 15_000, answered), 'no poll of the list')
    await page.waitForTimeout(500)
    check(await page.evaluate(() => document.activeElement?.dataset?.testid) === 'lookup-business', 'focus moved')
    check(await page.getByTestId('lookup-business').inputValue() === 'typed-while-polling', 'typed text lost')
    check(page.url().includes('state=waiting'), 'filter left the URL')
    check(await page.getByTestId('state-waiting').getAttribute('aria-current') === 'true', 'filter chip')
  })
  await step('keyboard only: reach Pause, open and close its dialog with focus returned, switch tabs and views with keys', async () => {
    await page.goto(order)
    await runState('waiting')
    await page.locator('body').focus()
    check(await tabTo('run-actions'), 'Tab never reached Pause')
    await page.keyboard.press('Enter')
    await page.getByTestId('action-pause').focus()
    await page.keyboard.press('Enter')
    await page.getByTestId('dialog-pause').waitFor()
    check(await page.evaluate(() => !!document.activeElement?.closest('[role="dialog"]')), 'focus outside the dialog')
    await page.keyboard.press('Escape')
    await page.getByTestId('dialog-pause').waitFor({ state: 'detached' })
    // Radix returns focus in a timer after the dialog unmounts, so the detach above can resolve a moment before focus lands.
    check(await page.waitForFunction(() => document.activeElement?.dataset?.testid === 'run-actions', null, { timeout: 2000 }).then(() => true, () => false),
      `focus not returned to Pause (on ${await page.evaluate(() => document.activeElement?.outerHTML.slice(0, 80))})`)
    check(await tabTo('role=tab', page, 60), 'Tab never reached the tabs')
    check(await page.evaluate(() => document.activeElement?.textContent) === 'Map', 'the selected tab is not the one in the tab order')
    await page.keyboard.press('ArrowRight')
    await page.getByRole('tab', { name: 'Steps', selected: true }).waitFor()
    await page.keyboard.press('ArrowRight')
    await page.getByRole('tab', { name: 'Waterfall', selected: true }).waitFor()
    check(await tabTo('view-graph', page, 30), 'Tab never reached the Graph view')
    await page.keyboard.press('Enter')
    await page.getByTestId('step-graph').waitFor()
    check(await tabTo('view-table', page, 5), 'Tab never reached the Table view')
    await page.keyboard.press('Enter')
    await page.getByTestId('step-row').first().waitFor()
  })
  await step('screen reader: every control has a name, states are words, and waterfall bars describe themselves', async () => {
    await page.goto(order)
    await runState('waiting')
    await page.getByRole('tab', { name: 'Waterfall' }).click()
    await page.getByTestId('view-bars').click()
    await page.getByTestId('waterfall').waitFor()
    const unnamed = await page.evaluate(() => {
      const name = (el) => (el.getAttribute('aria-label')
        || (el.getAttribute('aria-labelledby') ?? '').split(' ').map((id) => document.getElementById(id)?.textContent ?? '').join(' ')
        || [...(el.labels ?? [])].map((l) => l.textContent).join(' ') || el.textContent || el.getAttribute('title') || el.getAttribute('placeholder') || '').trim()
      return [...document.querySelectorAll('button, a[href], [role="tab"], select, input, textarea, [tabindex="0"]')]
        .filter((el) => el.checkVisibility() && !name(el)).map((el) => el.dataset.testid ?? el.outerHTML.slice(0, 80))
    })
    check(unnamed.length === 0, `no accessible name: ${unnamed.join(' | ')}`)
    check(await text('run-state') === 'waiting', 'state as text')
    const bars = await page.locator('[data-testid="waterfall"] [role="img"]').evaluateAll((els) => els.map((e) => e.getAttribute('aria-label') ?? ''))
    check(bars.length > 0 && bars.every((l) => /: \w/.test(l)), `bar labels: ${bars.join(' | ')}`)
    check(await page.getByRole('group', { name: 'View' }).count() === 1, 'view switch not labelled')
  })
  await step('narrow viewport (390 px) and 200% zoom (1280x800 at 2x): no sideways scroll, state shown, Pause reachable by keyboard', async () => {
    const size = page.viewportSize(), problems = []
    try {
      for (const [label, viewport] of [['390 px', { width: 390, height: 844 }], ['200%', { width: 640, height: 400 }]]) {
        await page.setViewportSize(viewport)
        for (const url of [order, refund, quote, `${base}/ops/runwick/workflows`]) {
          await page.goto(url)
          await page.locator('main h1').first().waitFor()
          await page.waitForFunction(() => !document.querySelector('main [data-skeleton]'), null, { timeout: 15_000 })
          const [scroll, client] = await page.evaluate(() => [document.documentElement.scrollWidth, document.documentElement.clientWidth])
          if (scroll > client + 1) problems.push(`${new URL(url).pathname} at ${label}: ${scroll} > ${client}`)
        }
        await page.goto(order)
        await runState('waiting')
        if (!(await page.getByTestId('run-state').isVisible())) problems.push(`${label}: state hidden`)
        await page.locator('body').focus()
        if (!(await tabTo('run-actions'))) problems.push(`${label}: Pause not reachable by Tab`)
      }
    } finally { await page.setViewportSize(size ?? { width: 1280, height: 800 }) }
    check(problems.length === 0, problems.join('; '))
  })
  await step('no CSP violations, dialogs or page errors', async () => {
    check((await page.evaluate(() => window.__csp)).length === 0, 'CSP')
    check(dialogs.length === 0 && errors.length === 0, `dialogs=${dialogs} errors=${errors}`)
  })
  if (tabB) await tabB.close().catch(() => {})
  return results
}
