import { useState } from 'react'

const outcomes = ['No renewal', 'Confirmed', 'Reply lost'] as const
const renewal = 15
const duration = 60
const margin = 10
const end = 80

export function LeaseTimeline() {
  const [outcome, setOutcome] = useState<typeof outcomes[number]>('Reply lost')
  const [now, setNow] = useState(55)
  const applied = now >= renewal && outcome !== 'No renewal'
  const expiry = duration + (applied ? renewal : 0)
  const deadline = duration - margin + (applied && outcome === 'Confirmed' ? renewal : 0)
  const explanation = now < renewal ? 'The worker has its original lease.'
    : now >= expiry ? 'The lease has expired. The store can recover the job. The original worker cannot finish it.'
    : now >= deadline ? `The worker must stop. The store still holds the lease for ${expiry - now} s.`
    : outcome === 'Confirmed' ? 'The reply arrived in time. The worker can use the extended lease.'
    : outcome === 'Reply lost' ? 'The store extended the lease. Without confirmation, the worker still uses its original deadline.'
    : 'The renewal never reached the store. Both deadlines stay where they started.'

  return (
    <figure className="not-prose flow my-7 overflow-hidden rounded-xl border border-border bg-card shadow-lift">
      <div role="group" aria-label="Renewal at 15 seconds" className="flex flex-wrap gap-1 border-b border-border p-3">
        {outcomes.map(label =>
          <button type="button" key={label} aria-pressed={outcome === label} onClick={() => setOutcome(label)}
            className="rounded-md px-3 py-2 text-sm font-medium hover:bg-muted aria-pressed:bg-primary aria-pressed:text-primary-foreground">
            {label}
          </button>)}
      </div>
      <div className="grid gap-4 bg-muted/40 p-4 text-sm tabular-nums">
        {([['Worker stops', deadline], ['Lease expires', expiry]] as const).map(([label, at]) =>
          <div key={label} className="grid gap-1">
            <div className="flex justify-between gap-2 font-medium"><span>{label}</span> <span>{at} s</span></div>
            <svg aria-hidden viewBox="0 0 80 10" preserveAspectRatio="none" className="h-6 w-full overflow-visible">
              <rect y="2" width={end} height="6" className="fill-border" />
              <rect y="2" width={at} height="6" className="fill-primary/70 motion-safe:transition-[width] motion-safe:duration-200" />
              <path d="M15 0V10" className="stroke-foreground" strokeDasharray="3 2" vectorEffect="non-scaling-stroke" />
              <rect x={now} width="0.2" height="10" className="fill-foreground stroke-foreground motion-safe:transition-[x] motion-safe:duration-200"
                vectorEffect="non-scaling-stroke" />
            </svg>
          </div>)}
        <label className="grid gap-1">
          <span className="flex justify-between gap-2">Time since claim <span aria-hidden>{now} s</span></span>
          <input type="range" min={0} max={end} step={5} value={now} aria-valuetext={now + ' seconds'}
            onChange={event => setNow(event.target.valueAsNumber)} className="h-6 w-full cursor-pointer accent-primary" />
        </label>
      </div>
      <figcaption className="border-t border-border p-4 text-sm" aria-live="polite" aria-atomic="true">
        <strong>{now} s</strong> · {explanation}
      </figcaption>
    </figure>
  )
}
