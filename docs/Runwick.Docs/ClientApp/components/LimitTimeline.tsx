import { useState } from 'react'

const duration = 2
const windowSeconds = 5

// Equal durations, FIFO, no scheduling delay. Each bound constrains the
// earliest possible start independently of the other.
function earliestStarts(concurrency: boolean, rate: boolean) {
  const starts: number[] = []
  for (let i = 0; i < 6; i++) {
    const slot = concurrency && i >= 2 ? starts[i - 2] + duration : 0
    const authorization = rate && i >= 3 ? starts[i - 3] + windowSeconds : 0
    starts.push(Math.max(slot, authorization))
  }
  return starts
}

export function LimitTimeline() {
  const [concurrency, setConcurrency] = useState(true)
  const [rate, setRate] = useState(true)
  const starts = earliestStarts(concurrency, rate)
  const button = 'rounded-md border border-border px-3 py-2 text-sm font-medium hover:bg-muted aria-pressed:border-primary aria-pressed:bg-primary aria-pressed:text-primary-foreground'
  return (
    <figure className="not-prose flow my-7 overflow-hidden rounded-xl border border-border bg-card shadow-lift">
      <div className="flex flex-wrap gap-2 border-b border-border p-3" role="group" aria-label="Limits for six example jobs">
        <button type="button" className={button} aria-pressed={concurrency} onClick={() => setConcurrency(!concurrency)}>2 at once</button>
        <button type="button" className={button} aria-pressed={rate} onClick={() => setRate(!rate)}>3 starts per 5 seconds</button>
      </div>
      <div className="grid gap-2 bg-muted/40 p-4 text-xs tabular-nums">
        <div className="flex justify-between pl-12 pr-14 text-muted-foreground" aria-hidden="true">
          {[0, 3, 6, 9].map(t => <span key={t}>{t}s</span>)}
        </div>
        {starts.map((start, i) => (
          <div className="grid grid-cols-[2.5rem_minmax(0,1fr)_3rem] items-center gap-2" key={i}>
            <span>Job {i + 1}</span>
            <svg viewBox="0 0 270 20" preserveAspectRatio="none" aria-hidden="true" className="h-5 w-full">
              <path d="M0 10 H270" stroke="currentColor" strokeDasharray="2 3" className="text-muted-foreground/50" />
              <rect x={start * 30} y="1" width="60" height="18" rx="4" className="fill-primary motion-safe:transition-[x] motion-safe:duration-300" />
            </svg>
            <span className="text-right">{start}–{start + duration} s</span>
          </div>
        ))}
      </div>
      <figcaption className="border-t border-border p-4 text-sm" aria-live="polite">
        <strong className="tabular-nums">All six finish in {starts[5] + duration} seconds. </strong>
        {rate
          ? concurrency
            ? 'A slot opens at 4 seconds, but three starts still count. Job 4 waits until 5 seconds.'
            : 'The first three finish at 2 seconds. The next three wait until the first starts leave the window.'
          : concurrency
            ? 'Each pair frees both slots for the next pair.'
            : 'With enough workers, all six can start together.'}
      </figcaption>
    </figure>
  )
}
