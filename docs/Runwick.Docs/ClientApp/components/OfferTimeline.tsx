import { useState } from 'react'

// Illustrative event times in ms. Each accepted job is immediately due.
const jobs = [
  { name: 'A', offer: 0, accepted: 100, claimed: 100, finished: 400 },
  { name: 'B', offer: 100, accepted: 400, claimed: 500, finished: 700 },
  { name: 'C', offer: 200, accepted: 500, claimed: 700, finished: 800 },
]
const end = 800

export function OfferTimeline() {
  const [now, setNow] = useState(300)
  const outstanding = jobs.filter(j => j.offer <= now && now < j.finished)
  const due = outstanding.filter(j => j.accepted <= now && now < j.claimed)
  const waiting = outstanding.filter(j => now < j.accepted)
  const running = outstanding.length - due.length - waiting.length
  const completed = jobs.filter(j => j.finished <= now).length
  const oldest = outstanding.length ? now - Math.min(...outstanding.map(j => j.offer)) : null

  return (
    <figure className="not-prose flow my-7 overflow-hidden rounded-xl border border-border bg-card shadow-lift">
      <label className="grid gap-2 border-b border-border px-4 py-3 text-sm font-medium">
        <span className="flex justify-between">Elapsed time <span aria-hidden className="tabular-nums">{now} ms</span></span>
        <input type="range" min={0} max={end} step={100} value={now} aria-valuetext={now + ' milliseconds'}
          onChange={event => setNow(event.target.valueAsNumber)} className="h-6 w-full cursor-pointer accent-primary" />
      </label>
      <div className="grid gap-3 bg-muted/40 p-4 text-xs tabular-nums">
        {jobs.map(j => {
          const state = now < j.offer ? 'Later' : now < j.accepted ? 'Producer wait'
            : now < j.claimed ? 'Due in queue' : now < j.finished ? 'Running' : 'Completed'
          return (
            <div key={j.name} className="grid grid-cols-[auto_minmax(0,1fr)_6rem] items-center gap-2">
              <strong>Job {j.name}</strong>
              <svg aria-hidden viewBox="0 0 800 24" preserveAspectRatio="none" className="h-6 w-full overflow-visible">
                <path d="M0 12H800" className="stroke-border-strong" />
                <rect x={j.offer} y="9" width={j.accepted - j.offer} height="6" className="fill-muted-foreground" />
                <rect x={j.accepted} y="6" width={j.claimed - j.accepted} height="12" className="fill-primary/50" />
                <rect x={j.claimed} y="3" width={j.finished - j.claimed} height="18" className="fill-primary" />
                <rect x={now} width="1" height="24" className="stroke-foreground motion-safe:transition-[x] motion-safe:duration-200"
                  vectorEffect="non-scaling-stroke" />
              </svg>
              <span className="text-right">{state}</span>
            </div>
          )
        })}
        <p className="text-muted-foreground">Bars grow thicker from producer wait to queue wait to execution. The vertical line marks the selected time.</p>
      </div>
      <figcaption className="grid gap-2 border-t border-border p-4 text-sm tabular-nums" aria-live="polite" aria-atomic="true">
        <div className="flex flex-wrap gap-x-4 gap-y-1">
          <span>{waiting.length} at producer</span>
          <span>{due.length} due</span>
          <span>{running} running</span>
          <span>{completed} completed</span>
        </div>
        <strong>{oldest === null ? 'All three jobs completed.' : `${outstanding.length} outstanding. Oldest offer is ${oldest} ms old.`}</strong>
      </figcaption>
    </figure>
  )
}
