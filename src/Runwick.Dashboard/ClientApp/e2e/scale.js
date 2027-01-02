// Opt in with RUNWICK_DASH_SCALE=1. Use real persisted pages, not intercepted responses.
async page => {
  const base = 'http://127.0.0.1:5791'
  const browser = page.context().browser().browserType().name()
  const results = []
  const errors = []
  const check = (ok, message) => { if (!ok) throw new Error(message) }
  const id = name => page.getByTestId(name)
  const count = async (name, n) => {
    try {
      await page.waitForFunction(([name, n]) =>
        document.querySelectorAll(`[data-testid="${name}"]`).length === n, [name, n], { timeout: 30_000 })
    } catch (e) {
      throw new Error(`${name}: expected ${n}, found ${await id(name).count()}: ${e.message}`)
    }
  }
  const state = value => page.waitForFunction(value =>
    document.querySelector('[data-testid="run-state"]')?.textContent === value.replaceAll('_', ' '), value, { timeout: 240_000 })
  page.on('pageerror', e => errors.push(e.message))
  const startBatch = async business => {
    await page.goto(`${base}/ops/login/admin?returnUrl=/ops/runwick/workflows`)
    await id('start').click()
    await id('start-name').click()
    const option = page.getByRole('menuitemradio', { name: 'demo.batch', exact: true })
    await option.click()
    await option.waitFor({ state: 'detached' })
    await page.waitForFunction(() => document.activeElement?.dataset.testid === 'start-name' &&
      document.activeElement.textContent.trim() === 'demo.batch')
    await id('start-input').fill('{}')
    await id('start-business').fill(`${business}-${browser}`)
    await id('submit').click()
    await state('waiting')
    return page.url()
  }
  try {
    const url = await startBatch('scale-batch')
    check(await id('step-row').count() === 0, 'future steps shown before release')
    await page.getByRole('tab', { name: 'Waterfall' }).click()
    await count('wf-row', 1)
    check((await id('wf-row').innerText()).includes('release'), 'expected only the release wait')
    results.push(`pass  ${browser}: scale: no future steps while parked`)
    await id('send-signal').click()
    await id('json').fill('"go"')
    await id('submit').click()
    await state('completed')
    await page.goto(url)
    await page.getByRole('tab', { name: 'Steps', exact: true }).click()
    await count('step-row', 100)
    const parcels = new Map(await id('step-row').evaluateAll(rows => rows.map(row =>
      [row.querySelector('a').href, `parcel #${row.cells[0].textContent}`])))
    check(parcels.size === 100 && new Set(parcels.values()).size === 100, 'duplicate parcel positions')
    const verifyLabels = async (links, n, view) => {
      const pairs = await links.evaluateAll(items => items.map(item => [item.closest('a').href, item.textContent]))
      check(pairs.length === n && new Set(pairs.map(([url]) => url)).size === n, `${view}: missing parcel links`)
      check(pairs.every(([url, label]) => parcels.get(url) === label), `${view}: parcel label disagrees with position`)
    }
    await verifyLabels(id('step-row').locator('td:nth-child(2) a'), 100, 'table')
    await page.getByRole('tab', { name: 'Waterfall' }).click()
    await count('wf-row', 1)
    await page.getByRole('button', { name: 'Expand parcel' }).press('Enter')
    await count('wf-row', 101)
    await verifyLabels(id('wf-row').getByRole('link'), 100, 'waterfall')
    check(await page.getByRole('img', { name: /^parcel #\d+: succeeded, / }).count() === 100, 'unnamed parcel bars')
    await id('view-graph').click()
    await count('graph-node', 1)
    check((await id('graph-node').innerText()).includes('94 more in parallel'), 'missing fan-out summary')
    await verifyLabels(id('graph-node').locator('a > span:first-child'), 6, 'graph')
    results.push(`pass  ${browser}: scale: 100 keyed steps agree across table, expanded bars and graph`)
    await page.getByRole('tab', { name: 'Steps', exact: true }).click()
    const recorded = []
    for (let n = 200; n <= 1000; n += 100) {
      const response = page.waitForResponse(r => r.ok() && new URL(r.url()).searchParams.has('cursor'))
      await id('load-more').click()
      recorded.push(...(await (await response).json()).props.steps.items)
      await count('step-row', n)
    }
    check(await id('load-more').count() === 0, 'unexpected extra page')
    const links = await id('step-row').evaluateAll(rows => rows.map(row => row.querySelector('a').href))
    check(new Set(links).size === 1000, 'step links repeated during pagination')
    await page.getByRole('tab', { name: 'Waterfall' }).click()
    await id('view-graph').click()
    await count('graph-node', 901)
    // §19.8 caps a wide frontier at 17 recorded IDs per call. Several
    // checkpoints can therefore still depend on members of the fan-out.
    const names = new Map(links.slice(0, 100).map(link => [decodeURIComponent(new URL(link).pathname.split('/').pop()), 'parcel']))
    const edges = new Map(await id('graph-node').evaluateAll(nodes =>
      nodes.map(node => [node.querySelector('a span').textContent, node.dataset.after])))
    check(recorded.length === 900 && edges.size === 901, 'missing checkpoint records')
    for (const [i, step] of recorded.entries()) {
      const expected = [...new Set(step.dependsOn.map(key => names.get(key)))].sort()
      check(expected.includes(i ? recorded[i - 1].name : 'parcel') && !expected.includes(undefined), `missing dependency at ${step.name}`)
      check(edges.get(step.name)?.split(',').sort().join(',') === expected.join(','), `graph disagrees with ${step.name}`)
      names.set(step.stepId, step.name)
    }
    await id('view-table').click()
    await count('step-row', 1000)
    const selection = page.waitForResponse(r => r.url() === links[999] && r.ok() &&
      r.request().headers()['x-inertia-partial-data']?.split(',').includes('step'))
    await id('step-row').last().getByRole('link', { name: 'checkpoint-899', exact: true }).press('Enter')
    // Inertia can render the attempt before the browser updates history.
    await page.waitForURL(links[999], { timeout: 30_000 })
    await count('attempt-row', 1)
    check(page.url() === links[999], 'last step opened a different record')
    const panel = await (await selection).json()
    check(panel.component === 'WorkflowRun' && !('steps' in panel.props), 'opening a panel replaced cursor pages')
    await count('step-row', 1000)
    await id('back-to-run').click()
    await page.waitForURL(url)
    await count('step-panel', 0)
    await count('step-row', 1000)
    results.push(`pass  ${browser}: scale: ten distinct pages, recorded dependencies, keyboard navigation to step 1000`)

    // A copied deep link starts with a bounded page, even for the final step.
    await page.goto(links[999])
    await id('process-map').waitFor()
    await count('attempt-row', 1)
    check(await id('step-name').textContent() === 'checkpoint-899', 'deep link selected a different step')
    await page.getByRole('tab', { name: 'Steps', exact: true }).click()
    await count('step-row', 100)
    await id('load-more').click()
    await count('step-row', 200)
    await count('attempt-row', 1)
    check(page.url() === links[999], 'appending changed the deep link')
    check(errors.length === 0, errors.join('; '))
    results.push(`pass  ${browser}: scale: direct step link keeps map, tabs and incremental loading`)

    const failed = await startBatch('scale-failure')
    await id('send-signal').click()
    await id('json').fill('"fail"')
    await id('submit').click()
    await state('needs_attention')
    await page.goto(failed)
    await id('process-map').waitFor()
    await count('failed-step-link', 1)
    check(await id('action-pause').count() === 0, 'pause displaced failure review')
    check(!/private-carrier-id|Carrier refused dispatch/.test(await page.content()), 'step key or message disclosed')
    await page.getByRole('link', { name: /^Review step dispatch #\d+$/ }).press('Enter')
    await id('action-retry').waitFor()
    await id('action-supply-result').waitFor()
    check(/^dispatch #\d+$/.test(await id('step-name').textContent()), 'review opened a different step')
    await page.getByRole('tab', { name: 'Steps', exact: true }).click()
    await count('step-row', 100)
    await id('load-more').click()
    await count('step-row', 101)
    await count('failed-step-link', 1)
    check(errors.length === 0, errors.join('; '))
    results.push(`pass  ${browser}: scale: keyboard review of failure on page two before loading it, no duplicate after merge`)
  } catch (e) {
    results.push(`FAIL  ${browser}: scale: ${e.message.split('\n')[0]} at ${page.url()}`)
  }
  return results
}
