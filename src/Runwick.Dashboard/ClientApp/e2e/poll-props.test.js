import assert from 'node:assert/strict'
import test from 'node:test'
import { http } from '@inertiajs/core'
import { setupPollProps } from '../poll-props.js'

const a = '0123456789abcdef', b = 'FEDCBA98765432_-'
const held = 'X-Inertia-Held-Props'
const partial = 'X-Inertia-Partial-Component'
const version = 'X-Inertia-Version'

function harness(t) {
  const original = http.getClient()
  t.after(() => http.setClient(original))
  const pending = []
  http.setClient({
    request: config => new Promise(resolve => pending.push({
      config,
      held: config.headers[held],
      reply: (tags, props, page, status = 200) => resolve({
        status,
        headers: { 'x-inertia': 'true', 'x-inertia-prop-tags': tags },
        data: JSON.stringify({ component: 'Queues', version: 'v1', props, ...page }),
      }),
    })),
  })
  setupPollProps()
  return function poll(headers, options) {
    const response = http.getClient().request({
      method: 'get', url: '/queues', headers: { 'X-Inertia': 'true', [partial]: 'Queues', [version]: 'v1', ...headers }, ...options,
    })
    return { ...pending.at(-1), response, pending }
  }
}

async function seed(poll, workers = [{ id: 1 }, { id: 2 }]) {
  const first = poll({ [partial]: undefined })
  assert.equal(first.held, 'none')
  first.reply('workers=' + a, { workers })
  return (await first.response).data.props.workers
}

test('polls use the base each request sent and late responses cannot replace newer rows', async t => {
  const poll = harness(t)
  const rows = await seed(poll)
  const older = poll(), newer = poll()
  assert.equal(older.held, 'workers=' + a)
  assert.equal(newer.held, older.held)
  newer.reply('workers=' + b + ':' + a, { workers: { from: [1, 1, -1, 1, 0, 1], rows: [{ id: 3 }] } })
  const changed = (await newer.response).data.props.workers
  assert.deepEqual(changed, [{ id: 2 }, { id: 3 }, { id: 1 }])
  assert.equal(changed[0], rows[1])
  older.reply('workers=' + a, {})
  assert.equal((await older.response).data.props.workers, rows)
  const next = poll()
  assert.equal(next.held, 'workers=' + b)
  next.reply('workers=' + b, {})
  assert.equal((await next.response).data.props.workers, changed)
})

test('only requested props are advertised and aborted updates are discarded', async t => {
  const poll = harness(t)
  await seed(poll)
  const controller = new AbortController()
  const visit = poll({ 'X-Inertia-Partial-Data': 'workflowRows' }, { signal: controller.signal })
  assert.equal(visit.held, 'none')
  controller.abort()
  visit.reply('workflowRows=' + b, { workflowRows: [] })
  await visit.response
  assert.equal(poll().held, 'workers=' + a)
})

test('navigation, query, component, reset and asset changes start a new scope', async t => {
  const poll = harness(t)
  for (const [headers, options] of [
    [{ [partial]: 'Workers' }], [{ [version]: 'v2' }], [{ 'X-Inertia-Reset': 'workers' }],
    [{}, { url: '/queues?cursor=next' }], [{}, { params: { queue: 'next' } }],
  ]) {
    await seed(poll)
    const late = poll()
    assert.equal(poll(headers, options).held, 'none')
    late.reply('workers=' + a, {})
    await late.response
    assert.equal(poll().held, 'none')
  }
  await seed(poll)
  const visit = poll()
  visit.reply('workers=' + a, {}, { clearHistory: true })
  await visit.response
  assert.equal(poll().held, 'none')
  await seed(poll)
  assert.equal(poll({}, { method: 'post' }).held, undefined)
  assert.equal(poll().held, 'none')
})

test('invalid negotiations retry once without tags and cannot commit partial changes', async t => {
  const poll = harness(t)
  const delta = 'workers=' + b + ':' + a
  const many = Object.fromEntries(Array.from({ length: 65 }, (_, i) => ['p' + i, 0]))
  for (const [tags, props] of [
    ['workers=bad', {}], ['workers=' + b, {}], ['workers=' + a + ',workers=' + a, {}],
    ['__proto__=' + a, {}], ['x'.repeat(4096) + '=' + a, {}],
    [Object.keys(many).map(name => name + '=' + a).join(','), many],
    [delta, { workers: null }],
    ...[[0], [0, 0], [0, -1], [1, 2], [-2, 1], [-1, 1], [0, 0.5], [0.1, 1], [0, 2 ** 53]].map(from =>
      [delta, { workers: { from, rows: [] } }]),
    [delta, { workers: { from: [0, 1], rows: [1] } }],
    [delta, { workers: { from: [0, 1], rows: null } }],
  ]) {
    await seed(poll)
    const visit = poll()
    visit.reply(tags, props)
    await Promise.resolve()
    const retry = visit.pending.at(-1)
    assert.equal(retry.held, undefined)
    retry.reply(null, { workers: ['full'] })
    assert.deepEqual(JSON.parse((await visit.response).data).props.workers, ['full'])
    assert.equal(poll().held, 'none')
  }
})

test('missing response tags retry omitted rows and unexpanded deltas exactly once', async t => {
  const poll = harness(t)
  const headers = { 'X-Inertia-Partial-Data': 'workers,counts' }
  const delta = { workers: { from: [0, 1], rows: [] } }
  for (const [tags, props] of [[null, {}], [null, delta], ['counts=' + b, { counts: 1 }]]) {
    await seed(poll)
    const visit = poll(headers)
    visit.reply(tags, props)
    await Promise.resolve()
    const retry = visit.pending.at(-1)
    assert.equal(retry.held, undefined)
    assert.equal(retry.config.headers['X-Inertia-Partial-Data'], 'workers,counts')
    retry.reply(null, { workers: [{ id: 3 }], counts: 1 })
    assert.deepEqual(JSON.parse((await visit.response).data).props.workers, [{ id: 3 }])
  }

  for (const invalid of [{}, delta, null]) {
    await seed(poll)
    const visit = poll(headers)
    const before = visit.pending.length
    visit.reply(null, delta)
    await Promise.resolve()
    visit.pending.at(-1).reply(null, invalid)
    await assert.rejects(visit.response, /Inertia/)
    assert.equal(visit.pending.length, before + 1)
  }
})

test('untagged complete lists, legacy workflow pages, redirects and denials do not replay', async t => {
  const poll = harness(t)
  for (const [props, page, status] of [
    [{ workers: [] }], [{}, { component: 'Other' }], [{}, undefined, 403],
  ]) {
    await seed(poll)
    const visit = poll()
    const before = visit.pending.length
    visit.reply(null, props, page, status)
    assert.deepEqual(JSON.parse((await visit.response).data).props, props)
    assert.equal(visit.pending.length, before)
  }

  const first = poll({ [partial]: undefined })
  first.reply('workflowRows=' + a, { workflowRows: [{ id: 1 }] }, { component: 'Workflows' })
  await first.response
  const visit = poll({ [partial]: 'Workflows', 'X-Inertia-Partial-Data': 'workflowRows,workflows' })
  assert.equal(visit.held, 'workflowRows=' + a)
  const workflows = { items: [{ id: 2 }], next: null }
  visit.reply(null, { workflows }, { component: 'Workflows' })
  assert.deepEqual(JSON.parse((await visit.response).data).props.workflows, workflows)
})

test('partial exclusions win over only and never advertise an excluded base', async t => {
  const poll = harness(t)
  await seed(poll)
  const visit = poll({ 'X-Inertia-Partial-Data': 'workers,workflowRows', 'X-Inertia-Partial-Except': 'workers, workflowRows' })
  assert.equal(visit.held, 'none')
  visit.reply(null, {})
  await visit.response
  assert.equal(visit.pending.length, 2)
})

test('a rescued workflow pattern clears previously held examples without retrying the poll', async t => {
  const poll = harness(t)
  const page = { component: 'WorkflowRun' }
  const headers = { [partial]: page.component, 'X-Inertia-Partial-Data': 'pattern,runClock' }
  const first = poll(headers)
  first.reply('pattern=' + a, { pattern: { runs: 2 } }, page)
  await first.response
  const next = poll(headers)
  assert.equal(next.held, 'pattern=' + a)
  next.reply(null, { runClock: 1 }, { ...page, rescuedProps: ['pattern'] })
  assert.equal((await next.response).data.props.pattern, null)
  assert.equal(next.pending.length, 2)
  const after = poll(headers)
  assert.equal(after.held, 'none')
  after.reply('pattern=' + b, { pattern: { runs: 0 } }, page)
  await after.response
})

test('a malformed first workflow poll cannot pass a raw delta through its fallback', async t => {
  const poll = harness(t)
  const visit = poll({ [partial]: 'Workflows', 'X-Inertia-Partial-Data': 'workflowRows,workflows' })
  const delta = { workflows: { observedAt: 'now' }, workflowRows: { from: [0, 1], rows: [] } }
  visit.reply(null, delta, { component: 'Workflows' })
  await Promise.resolve()
  const retry = visit.pending.at(-1)
  assert.equal(retry.held, undefined)
  retry.reply(null, delta, { component: 'Workflows' })
  await assert.rejects(visit.response, /Missing workflow rows/)
  assert.equal(visit.pending.length, 2)
})

test('Definitions clears held workers when Capacity.Read is revoked, including on fallback', async t => {
  const poll = harness(t)
  const page = { component: 'WorkflowDefinitions' }
  const headers = { [partial]: page.component, 'X-Inertia-Partial-Data': 'workers' }
  for (const mode of ['tagged', 'untagged', 'fallback']) {
    const first = poll({ [partial]: undefined })
    first.reply('workers=' + a, { workers: [{ id: 1 }] }, page)
    await first.response
    const visit = poll(headers)
    assert.equal(visit.held, 'workers=' + a)
    const before = visit.pending.length
    if (mode === 'fallback') {
      visit.reply(null, {}, page)
      await Promise.resolve()
      assert.equal(visit.pending.at(-1).held, undefined)
      visit.pending.at(-1).reply(null, { workers: null }, page)
    } else {
      visit.reply(mode === 'tagged' ? 'workers=' + b : null, { workers: null }, page)
    }
    await Promise.resolve()
    assert.equal(visit.pending.length, before + Number(mode === 'fallback'))
    const { data } = await visit.response
    assert.equal((typeof data === 'string' ? JSON.parse(data) : data).props.workers, null)
    assert.equal(poll(headers).held, mode === 'tagged' ? 'workers=' + b : 'none')
  }
})

test('oversized values are delivered but never retained', async t => {
  const poll = harness(t)
  const value = 'x'.repeat(8 * 1024 * 1024)
  assert.equal(await seed(poll, value), value)
  assert.equal(poll().held, 'none')
})

test('page history and cross-origin visits cannot carry fingerprints between pages', async t => {
  globalThis.window = new EventTarget()
  globalThis.location = new URL('https://dashboard.example.test/queues')
  t.after(() => {
    delete globalThis.window
    delete globalThis.location
  })
  const poll = harness(t)
  for (const event of ['popstate', 'pagehide']) {
    await seed(poll)
    window.dispatchEvent(new Event(event))
    assert.equal(poll().held, 'none')
  }
  await seed(poll)
  assert.equal(poll({}, { url: 'https://other.example.test/queues' }).held, undefined)
  assert.equal(poll().held, 'none')
})

test('successive partial responses cannot overflow the outgoing header or retain more than 64 props', async t => {
  const poll = harness(t)
  const names = Array.from({ length: 64 }, (_, i) => 'p' + i)
  const full = poll()
  full.reply(names.map(name => name + '=' + a).join(','), Object.fromEntries(names.map(name => [name, 0])))
  await full.response
  const more = poll()
  more.reply('extra=' + b, { extra: 1 })
  await more.response
  assert.equal(poll().held, [...names.slice(1).map(name => name + '=' + a), 'extra=' + b].join(','))
  const longName = 'x'.repeat(4000)
  const next = poll()
  next.reply(longName + '=' + b, { [longName]: 1 })
  await next.response
  assert.ok(poll().held.length <= 4096)
  assert.equal(poll({ 'X-Inertia-Partial-Data': longName }).held, longName + '=' + b)
})
