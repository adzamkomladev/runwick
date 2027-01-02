// The page and the persistent notification bell share a single partial reload slot (21 §4.1).
export function createPolling(router, acting) {
  let running = false
  const idle = new Set()

  // A command would abort an unfinished reload in WebKit. Give it up to three seconds to finish.
  const afterPolls = () => !running ? Promise.resolve() : new Promise(resolve => {
    const done = () => {
      clearTimeout(timer)
      idle.delete(done)
      resolve()
    }
    const timer = setTimeout(done, 3000)
    idle.add(done)
  })

  function poll(seconds, { only, reset, onPolling, notifications = false }) {
    const base = seconds * 1000
    const cap = Math.max(base, 60_000)
    let delay = base, timer, stopped = false, inFlight = false

    const schedule = (extra = 0) => {
      clearTimeout(timer)
      if (!stopped && (notifications || !document.hidden)) timer = setTimeout(tick, delay + extra)
    }
    const tick = () => {
      if (stopped || inFlight) return
      if (document.hidden || acting()) return schedule()
      if (running) {
        idle.add(tick)
        return
      }
      running = inFlight = true
      onPolling?.(true)
      let ok = false
      router.reload({
        only, reset, async: true,
        onSuccess: () => { ok = true },
        onHttpException: response => {
          // A denied page read must discard stale props and dialogs. The status page itself
          // can legitimately return 403 or 404 to its notification poll.
          if (!notifications && !stopped && [401, 403, 404].includes(response.status)) window.location.reload()
          return false
        },
        onNetworkError: () => false,
        onFinish: () => {
          running = inFlight = false
          onPolling?.(false)
          delay = ok ? base : Math.min(delay * 2, cap)
          schedule()
          if (idle.size) {
            const waiting = [...idle]
            idle.clear()
            for (const wake of waiting) wake()
          }
        },
      })
    }
    const visibility = () => {
      clearTimeout(timer)
      if (!document.hidden) tick()
    }
    // A visible page refreshes immediately. The bell keeps its own slower interval,
    // with an initial offset to spread minute-boundary reads across viewers.
    if (!notifications) document.addEventListener('visibilitychange', visibility)
    schedule(notifications ? Math.floor(Math.random() * 1000) : 0)
    return () => {
      stopped = true
      clearTimeout(timer)
      idle.delete(tick)
      if (!notifications) document.removeEventListener('visibilitychange', visibility)
    }
  }

  return { poll, afterPolls }
}
