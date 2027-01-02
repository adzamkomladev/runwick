import { useState } from 'react'
import { ArrowDown, ArrowRight, Check, CircleAlert, Clock, LoaderCircle, Pause, RotateCcw, type LucideIcon } from 'lucide-react'

const scenes = [
  { state: 'Waiting', action: 'Approve sample order', detail: 'The charge is saved. The worker released its slot and the order is waiting for an approval signal.' },
  { state: 'Running', action: 'See shipping outcome', detail: 'The signal arrived. A worker read the saved charge ID and started two shipping steps in parallel.' },
  { state: 'Needs attention', action: 'Inspect parcel 2', detail: 'Parcel 1 shipped. Parcel 2 ran out of retries. Check its attempts and the carrier’s records before retrying.' },
  { state: 'Needs attention', action: 'Retry parcel 2', detail: 'The carrier rejected all three attempts because the address was incomplete. The address is now fixed and the carrier confirms it created no label.' },
  { state: 'Completed', action: 'Start over', detail: 'Parcel 2 shipped on attempt four. The worker reused the saved charge and parcel 1 results. Only the failed step needed another attempt.' },
]

const icons: Record<string, LucideIcon> = { Stopped: Pause, Sent: Check, Saved: Check, Waiting: Clock, Approved: Check, Running: LoaderCircle, Shipped: Check, Failed: CircleAlert }

function Node({ name, state }: { name: string; state: string }) {
  const Icon = icons[state]
  const tone = !Icon ? 'border-dashed text-muted-foreground' : state === 'Failed' ? 'border-danger text-danger'
    : state === 'Waiting' || state === 'Running' || state === 'Stopped' ? 'border-primary bg-primary-soft text-primary' : 'border-border-strong bg-card'
  return <div className={'grid min-w-0 justify-items-center gap-1 rounded-lg border px-1 py-2 text-sm ' + tone}>
    <strong>{name}</strong>
    <span className="inline-flex items-center gap-1 text-xs">
      {Icon && <Icon aria-hidden size={14} className={state === 'Running' ? 'motion-safe:animate-spin' : ''} />}{state}
    </span>
  </div>
}

export function RunExample() {
  const [index, setIndex] = useState(0)
  const scene = scenes[index]
  const next = index === 0 ? 'Possible' : index === 1 ? 'Running' : 'Shipped'
  return (
    <figure className="not-prose flow my-7 overflow-hidden rounded-xl border border-border bg-card shadow-lift">
      <div className="flex flex-wrap items-center justify-between gap-2 border-b border-border px-4 py-3 text-sm">
        <span className="font-medium">Sample order · 1042</span>
        <span aria-live="polite" className="font-medium text-primary">{scene.state}</span>
      </div>
      <div className="bg-muted/40 p-4">
        <div className="mx-auto max-w-sm">
          <div className="mx-auto w-36">
            <Node name="Charge" state="Saved" />
            <ArrowDown aria-hidden className="mx-auto my-1 size-4 text-muted-foreground" />
            <Node name="Approval" state={index ? 'Approved' : 'Waiting'} />
          </div>
          <svg key={index === 0 ? 'future' : 'recorded'} aria-hidden viewBox="0 0 300 36" preserveAspectRatio="none" className="h-9 w-full text-muted-foreground">
            <path d="M150 0V10 Q150 18 142 18H81 Q73 18 73 26V36 M150 10Q150 18 158 18H219 Q227 18 227 26V36"
              className={index ? 'schedule-path' : ''} pathLength="1" strokeDasharray={index ? undefined : '0.03 0.02'}
              fill="none" stroke="currentColor" vectorEffect="non-scaling-stroke" strokeWidth="1.5" />
          </svg>
          <div className="grid grid-cols-2 gap-3">
            <Node name="Parcel 1" state={next} />
            <Node name="Parcel 2" state={index === 2 || index === 3 ? 'Failed' : next} />
          </div>
        </div>
      </div>
      <figcaption className="grid gap-3 border-t border-border p-4 text-sm">
        <span aria-live="polite" className="min-h-16">{scene.detail}</span>
        <div className="flex flex-wrap items-center gap-3">
          <button type="button" className="rounded-md bg-primary px-3 py-2 font-medium text-primary-foreground"
            onClick={() => setIndex((index + 1) % scenes.length)}>{scene.action}</button>
          {index > 0 && index < scenes.length - 1 &&
            <button type="button" className="inline-flex items-center gap-1 py-2" onClick={() => setIndex(0)}>
              <RotateCcw size={14} aria-hidden /> Reset
            </button>}
        </div>
      </figcaption>
    </figure>
  )
}

const stopScenarios = ['Before shipping', 'During shipping', 'Store pickup'] as const

export function StopExample() {
  const [scenario, setScenario] = useState<typeof stopScenarios[number]>('Before shipping')
  const [resumed, setResumed] = useState(false)
  const pickup = scenario === 'Store pickup'
  const late = scenario === 'During shipping'
  const completed = resumed || pickup
  const outcome = pickup
    ? 'The customer chose pickup. The worker skipped shipping and sent the pickup email. The unused stop expired when the order finished.'
    : resumed
      ? late ? 'The worker reused the saved shipping result and sent the tracking email.' : 'The worker printed the label and sent the tracking email.'
      : late ? 'The worker finished printing the label. Check with the carrier before resuming the email step.' : 'The label has not been printed. Check the address before resuming.'
  return (
    <figure className="not-prose flow my-7 overflow-hidden rounded-xl border border-border bg-card shadow-lift">
      <div role="group" aria-label="Stop before ship scenarios" className="flex flex-wrap gap-1 border-b border-border p-3">
        {stopScenarios.map(label =>
          <button type="button" key={label} aria-pressed={scenario === label}
            onClick={() => { setScenario(label); setResumed(false) }}
            className="rounded-md px-3 py-2 text-sm font-medium hover:bg-muted aria-pressed:bg-primary aria-pressed:text-primary-foreground">
            {label}
          </button>)}
      </div>
      <div className="bg-muted/40 p-4">
        <div className="mx-auto grid max-w-sm grid-cols-[1fr_auto_1fr] items-center gap-2">
          <Node name="ship" state={pickup ? 'Skipped' : late || resumed ? 'Shipped' : 'Stopped'} />
          <ArrowRight aria-hidden className="size-4 text-muted-foreground" />
          <Node name="notify" state={completed ? 'Sent' : late ? 'Stopped' : 'Pending'} />
        </div>
      </div>
      <figcaption className="grid gap-3 border-t border-border p-4 text-sm">
        <div aria-live="polite" aria-atomic="true">
          <strong>{completed ? 'Completed.' : late ? 'Stopped before notify.' : 'Stopped before ship.'}</strong>{' '}
          {outcome}
        </div>
        {!pickup && <button type="button" className="justify-self-start rounded-md bg-primary px-3 py-2 font-medium text-primary-foreground"
          onClick={() => setResumed(!resumed)}>{resumed ? 'Replay stop' : 'Resume sample order'}</button>}
      </figcaption>
    </figure>
  )
}
