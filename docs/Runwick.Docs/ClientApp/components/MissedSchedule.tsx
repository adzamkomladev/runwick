import { useState } from 'react'
import { Clock, Package } from 'lucide-react'

const policies = {
  RunOnce: { jobs: ['09:00 – 11:00'], note: 'One job covers the three missed hours.' },
  Skip: { jobs: [], note: 'Runwick records the skipped range. The next job is due at noon.' },
  CatchUp: { jobs: ['09:00', '10:00', '11:00'], note: 'Runwick queues three jobs in time order, starting with 09:00.' },
}

export function MissedSchedule() {
  const [policy, select] = useState<keyof typeof policies>('RunOnce')
  const { jobs, note } = policies[policy]
  return (
    <figure className="not-prose flow my-7 overflow-hidden rounded-xl border border-border bg-card shadow-lift">
      <div role="group" aria-label="Misfire policy" className="flex flex-wrap gap-1 border-b border-border p-3">
        {(Object.keys(policies) as (keyof typeof policies)[]).map(name =>
          <button type="button" key={name} onClick={() => select(name)} aria-pressed={policy === name}
            className="rounded-md px-3 py-2 text-sm font-medium hover:bg-muted aria-pressed:bg-primary aria-pressed:text-primary-foreground">{name}</button>)}
      </div>
      <div className="flow-board text-center text-xs tabular-nums" aria-hidden="true">
        <div className="relative grid grid-cols-3">
          <div className="absolute inset-x-[16.666%] top-4 border-t border-dashed border-muted-foreground" />
          {['09:00', '10:00', '11:00'].map(time =>
            <div key={time} className="relative grid justify-items-center gap-1">
              <Clock className="size-8 rounded-full border border-border-strong bg-card p-1.5" />{time}
            </div>)}
        </div>
        <svg viewBox="0 0 300 44" preserveAspectRatio="none" className="h-12 w-full text-primary" key={policy}>
          {[50, 150, 250].map(x => {
            const end = policy === 'RunOnce' ? 150 : x
            return <path key={x} className="schedule-path" d={policy === 'Skip' ? 'M'+x+' 3v19m-4 0 8 8m0-8-8 8' : 'M'+x+' 3 C'+x+' 25 '+end+' 19 '+end+' 43'}
              fill="none" stroke="currentColor" strokeWidth="1.5" vectorEffect="non-scaling-stroke" pathLength="1" />
          })}
        </svg>
        <div className="flex min-h-12 items-center justify-around">
          {jobs.length === 0 ? <span>No jobs queued</span> : jobs.map(job =>
            <div key={job} className="inline-flex items-center gap-1.5 rounded-lg border border-primary/40 bg-primary-soft px-2 py-2 font-medium text-primary">
              <Package size={16} />{job}
            </div>)}
        </div>
      </div>
      <figcaption className="p-4 text-sm" aria-live="polite">
        <strong className="mr-2 tabular-nums">11:10</strong>{note}
      </figcaption>
    </figure>
  )
}
