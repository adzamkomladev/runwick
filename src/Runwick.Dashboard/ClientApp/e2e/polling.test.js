import assert from 'node:assert/strict'
import test from 'node:test'
import { createPolling } from '../polling.js'

const bell = { only: ['notifications'], notifications: true }
const page = { only: ['jobs', 'stats'], reset: ['jobs'] }

function setup(t) {
  t.mock.timers.enable({ apis: ['setTimeout'] })
  t.mock.method(Math, 'random', () => 0.5)
  globalThis.document = Object.assign(new EventTarget(), { hidden: false })
  globalThis.window = { location: { reload: t.mock.fn() } }
  t.after(() => { delete globalThis.window; delete globalThis.document })
  const requests = []
  const controls = { acting: false }
  const scheduler = createPolling({ reload: options => requests.push(options) }, () => controls.acting)
  return {
    ...scheduler, requests, controls,
    tick: ms => t.mock.timers.tick(ms),
    visible: shown => {
      document.hidden = !shown
      document.dispatchEvent(new Event('visibilitychange'))
    },
  }
}

test('notification offset and page reloads share one request slot', t => {
  const { poll, requests, tick, visible } = setup(t)
  poll(60, page)
  poll(60, bell)
  tick(60_000)
  assert.deepEqual(requests[0].only, page.only)
  assert.deepEqual(requests[0].reset, page.reset)
  requests[0].onFinish()
  tick(499)
  assert.equal(requests.length, 1)
  tick(1)
  assert.deepEqual(requests[1].only, bell.only)
  assert.equal(requests[1].reset, undefined)
  tick(120_000)
  visible(true)
  visible(true)
  assert.equal(requests.length, 2)
  requests[1].onFinish()
  assert.equal(requests.length, 3)
  assert.deepEqual(requests[2].only, page.only)
  tick(60_000)
  assert.equal(requests.length, 3)
  requests[2].onFinish()
  assert.deepEqual(requests[3].only, bell.only)
})

test('hidden and acting suppress both timers, showing refreshes the page once', t => {
  const { poll, requests, tick, controls, visible } = setup(t)
  const stop = poll(5, page)
  const stopBell = poll(60, bell)
  visible(false)
  tick(60_500)
  assert.equal(requests.length, 0)
  visible(true)
  visible(true)
  assert.equal(requests.length, 1)
  requests[0].onFinish()
  controls.acting = true
  tick(60_000)
  assert.equal(requests.length, 1)
  controls.acting = false
  stop()
  stopBell()
  visible(true)
  tick(120_000)
  assert.equal(requests.length, 1)
})

test('failures back off to a minute and success restores the original delay', t => {
  const { poll, requests, tick } = setup(t)
  poll(5, page)
  for (const [i, seconds] of [5, 10, 20, 40, 60, 60, 5].entries()) {
    tick(seconds * 1000 - 1)
    assert.equal(requests.length, i)
    tick(1)
    if (i === 5) requests[i].onSuccess()
    else if (i % 2) assert.equal(requests[i].onHttpException({ status: 429 }), false)
    else assert.equal(requests[i].onNetworkError(), false)
    requests[i].onFinish()
  }
})

test('a failed request never accelerates a longer viewer interval', t => {
  const { poll, requests, tick } = setup(t)
  poll(180, page)
  tick(180_000)
  requests[0].onFinish()
  tick(179_999)
  assert.equal(requests.length, 1)
  tick(1)
  assert.equal(requests.length, 2)
})

test('commands wait at most three seconds and queued polls yield to commands', async t => {
  const { poll, requests, tick, controls, afterPolls } = setup(t)
  poll(5, page)
  poll(60, bell)
  tick(60_500)
  assert.equal(requests.length, 1)
  controls.acting = true
  let sent = false
  afterPolls().then(() => { sent = true })
  tick(2999)
  await Promise.resolve()
  assert.equal(sent, false)
  tick(1)
  await Promise.resolve()
  assert.equal(sent, true)
  requests[0].onSuccess()
  requests[0].onFinish()
  assert.equal(requests.length, 1)
  controls.acting = false
  tick(5000)
  const waiting = afterPolls()
  requests[1].onFinish()
  await waiting
})

test('a stopped subscription cannot refresh or revive a stale page', t => {
  const { poll, requests, tick } = setup(t)
  const stop = poll(5, page)
  const stopBell = poll(60, bell)
  tick(60_500)
  stopBell()
  stop()
  requests[0].onHttpException({ status: 403 })
  requests[0].onFinish()
  tick(120_000)
  assert.equal(window.location.reload.mock.callCount(), 0)
  assert.equal(requests.length, 1)
})

test('discard denied page state, but keep the status page on its own notification check', t => {
  const { poll, requests, tick } = setup(t)
  const stop = poll(5, page)
  tick(5000)
  requests[0].onHttpException({ status: 403 })
  assert.equal(window.location.reload.mock.callCount(), 1)
  stop()
  requests[0].onFinish()
  poll(60, bell)
  tick(60_500)
  requests[1].onHttpException({ status: 403 })
  assert.equal(window.location.reload.mock.callCount(), 1)
})
