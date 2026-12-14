// Opt in with RUNWICK_DASH_SCALE=1. Use real persisted pages, not intercepted responses.
async page => {
  const base = 'http://127.0.0.1:5791'
  const results = []
  const errors = []
  const check = (ok, message) => { if (!ok) throw new Error(message) }
  const id = name => page.getByTestId(name)
  const count = (name, n) => page.waitForFunction(([name, n]) =>
    document.querySelectorAll(`[data-testid="${name}"]`).length === n, [name, n], { timeout: 30_000 })
  const state = value => page.waitForFunction(value =>
    document.querySelector('[data-testid="run-state"]')?.textContent === value, value, { timeout: 240_000 })
  page.on('pageerror', e => errors.push(e.message))
  try {
    await page.goto(`${base}/ops/login/admin?returnUrl=/ops/runwick/workflows`)
    await id('start').click()
    await id('start-name').selectOption('demo.batch')
    await id('start-input').fill('{}')
    await id('start-business').fill('scale-batch')
    await id('submit').click()
    await state('waiting')
    const url = page.url()
    check(await id('step-row').count() === 0, 'future steps shown before release')
    await page.getByRole('tab', { name: 'Waterfall' }).click()
    await count('wf-row', 1)
    check((await id('wf-row').innerText()).includes('release'), 'expected only the release wait')
    results.push('pass  chromium: scale: no future steps while parked')
    await id('send-signal').click()
    await id('json').fill('"go"')
    await id('submit').click()
    await state('completed')
    await page.goto(url)
    await count('step-row', 100)
    await page.getByRole('tab', { name: 'Waterfall' }).click()
    await count('wf-row', 1)
    await page.getByRole('button', { name: 'Expand parcel' }).press('Enter')
    await count('wf-row', 101)
    await id('view-graph').click()
    await count('graph-node', 1)
    check((await id('graph-node').innerText()).includes('94 more in parallel'), 'missing fan-out summary')
    results.push('pass  chromium: scale: 100 keyed steps agree across table, expanded bars and graph')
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
    await id('step-row').last().getByRole('link', { name: 'checkpoint-899', exact: true }).press('Enter')
    await count('attempt-row', 1)
    check(page.url() === links[999], 'last step opened a different record')
    check(errors.length === 0, errors.join('; '))
    results.push('pass  chromium: scale: ten distinct pages, recorded dependencies, keyboard navigation to step 1000')
  } catch (e) {
    results.push(`FAIL  chromium: scale: ${e.message.split('\n')[0]} at ${page.url()}`)
  }
  return results
}
