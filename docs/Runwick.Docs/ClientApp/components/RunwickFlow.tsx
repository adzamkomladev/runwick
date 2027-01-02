import { Link } from '@inertiajs/react'
import { ArrowRight, ChevronLeft, ChevronRight, CreditCard, Database, Monitor, Pause, Play, RotateCcw, Server, type LucideIcon } from 'lucide-react'
import { useEffect, useRef, useState } from 'react'
import './RunwickFlow.css'

const actors = {
  App: Monitor, Store: Database, Worker: Server, Payments: CreditCard,
  Source: Database, Relay: Server, 'Worker A': Server, 'Worker B': Server,
}
type Actor = keyof typeof actors
type Frame = [from: Actor, to: Actor, label: string, title: string, detail: string, outcome: string]
type Story = { name: string; actors: Actor[]; guide: string; frames: Frame[] }

const charge: Frame = ['Worker', 'Payments', 'Charge', 'The card is charged', 'The charge step sends a stable key. The payment provider charges the card and returns a charge ID.', '1 call · 1 charge']
const checkpoint: Frame = ['Worker', 'Store', 'Save result', 'Commit the checkpoint', 'Runwick saves the charge ID as the result of this step. A later replay can read it without contacting the provider.', 'Charge ID saved']
const stories: Record<'job' | 'retry' | 'after' | 'before' | 'outbox' | 'approval' | 'expiry', Story> = {
  approval: {
    name: 'Approved', actors: ['App', 'Store', 'Worker'], guide: 'workflows',
    frames: [
      ['Worker', 'Store', 'Charge ID', 'Save the payment result', 'The charge step finishes. The store now has the charge ID, so a replay can reuse it.', '1 charge'],
      ['Worker', 'Store', 'Park', 'Wait for approval', 'The worker saves the open wait and finishes this activation. Other jobs can use the slot while the order waits.', 'Slot released'],
      ['App', 'Store', 'Approve', 'A person approves the order', 'SignalAsync delivers the approval before the deadline. Runwick queues a new activation for this run.', 'Approval received'],
      ['Store', 'Worker', 'Replay', 'Read the saved charge ID', 'A worker starts the method from the top. The charge step reads its checkpoint and the wait returns the approval.', 'Still 1 charge'],
      ['Worker', 'Worker', 'Ship', 'Start the shipping steps', 'Each line gets a separate ship step keyed by SKU. The workflow waits for all the parcels before continuing.', 'Approved branch'],
    ],
  },
  expiry: {
    name: 'Timed out', actors: ['App', 'Store', 'Worker'], guide: 'workflows',
    frames: [
      ['Worker', 'Store', 'Charge ID', 'Save the payment result', 'The payment has already succeeded when the workflow reaches the approval wait.', '1 charge'],
      ['Worker', 'Store', 'Park', 'Set a one-day deadline', 'Runwick stores the deadline with the wait. The worker slot is free for other jobs.', 'Slot released'],
      ['Store', 'Store', 'Deadline', 'A day passes without approval', 'The timer becomes due. Runwick schedules an activation to resume the order.', 'Wait timed out'],
      ['Store', 'Worker', 'Replay', 'Return the timeout', 'The method reads the saved charge ID. This time the wait returns a decision with TimedOut set.', 'Still 1 charge'],
      ['Worker', 'Worker', 'Refund', 'Refund the original payment', 'The example uses the stored charge ID in a separate refund step and returns an expired order. Shipping never starts.', 'Expired branch'],
    ],
  },
  job: {
    name: 'Dispatch a job', actors: ['App', 'Store', 'Worker'], guide: 'quick-start',
    frames: [
      ['App', 'Store', 'Dispatch', 'Queue a welcome email', 'Your endpoint calls DispatchAsync with a user ID. The store writes the job to the default queue.', 'email.welcome'],
      ['Store', 'App', 'Confirm', 'Return to the caller', 'The store confirms the write. Your endpoint can respond even if the worker has not started yet.', 'Job saved'],
      ['Worker', 'Store', 'Claim', 'Find eligible work', 'A worker with a free slot asks the store for a job it can run. The app does not have to find a worker.', '1 free slot'],
      ['Store', 'Worker', 'Lease', 'Run the handler', 'The store grants a time-limited lease. The worker starts the attempt and calls your email handler.', 'Attempt 1'],
      ['Worker', 'Store', 'Finish', 'Record success', 'After the handler returns, the worker reports completion. The store checks ownership and commits the outcome.', 'Succeeded'],
    ],
  },
  retry: {
    name: 'Retry a job', actors: ['Worker A', 'Store', 'Worker B'], guide: 'delivery-guarantees',
    frames: [
      ['Store', 'Worker A', 'Lease', 'First attempt', 'Worker A leases an invoice job. It sends a request to a billing service that supports idempotency keys.', 'Attempt 1'],
      ['Worker A', 'Store', 'Timeout', 'Did the invoice go out?', 'The service sent the invoice, but its reply never arrived. Worker A reports a retryable failure to Runwick.', '1 invoice sent'],
      ['Store', 'Store', 'Backoff', 'Wait without a worker', 'The store records the next eligible time. The worker slot is free to handle other jobs during the delay.', 'Retry scheduled'],
      ['Store', 'Worker B', 'New lease', 'Another worker retries', 'When the job is due, worker B claims it and sends the same key. The service recognizes it and returns the original receipt.', '2 calls · 1 invoice'],
      ['Worker B', 'Store', 'Finish', 'One invoice, two attempts', 'Worker B records success. The billing service prevented the duplicate by honoring the key. Runwick alone cannot do that for an external call.', 'Succeeded'],
    ],
  },
  after: {
    name: 'After checkpoint', actors: ['Store', 'Worker', 'Payments'], guide: 'workflows',
    frames: [
      charge, checkpoint,
      ['Worker', 'Worker', 'Crash', 'The worker disappears', 'The process exits before opening the approval wait. Its memory is gone, but the committed charge ID survives.', '1 call · 1 charge'],
      ['Store', 'Worker', 'Replay', 'Read instead of charging', 'After lease recovery, a replacement runs the workflow from the top. StepAsync returns the saved charge ID and skips the payment call.', '1 call · 1 charge'],
      ['Worker', 'Store', 'Park', 'Wait for approval', 'Runwick saves the wait and releases the worker slot. The order can wait a day without a process holding it open.', '0 slots held'],
      ['Store', 'Worker', 'Wake', 'Approval arrives', 'The app sends an approval signal. A worker picks up the next activation, reads the saved decisions and continues to shipping.', 'Ready to ship'],
    ],
  },
  before: {
    name: 'Before checkpoint', actors: ['Store', 'Worker', 'Payments'], guide: 'writing-workflows',
    frames: [
      charge,
      ['Worker', 'Worker', 'Crash', 'The result never reached the store', 'The provider has charged the card. The worker exits before Runwick can save the charge ID.', '1 call · 1 charge'],
      ['Store', 'Worker', 'Recover', 'The step has no result', 'After lease recovery, a replacement starts the workflow again. There is no committed answer for the charge step.', 'No checkpoint'],
      ['Worker', 'Payments', 'Same key', 'Ask the provider again', 'The step body runs again with the same idempotency key. This provider recognizes it and returns the original ID. Without deduplication a second charge is possible.', '2 calls · 1 charge'],
    ],
  },
  outbox: {
    name: 'Relay an outbox', actors: ['Source', 'Relay', 'Store'], guide: 'outbox',
    frames: [
      ['Source', 'Source', 'Commit', 'Save both or neither', 'Your transaction writes the order and an outbox message in the same source database. A rollback would remove both.', '1 order · 1 message'],
      ['Source', 'Relay', 'Read', 'Pick up committed work', 'The relay reads the committed message. The destination job store can be a different database, or Redis.', 'Delivery pending'],
      ['Relay', 'Store', 'Deliver', 'The reply gets lost', 'The destination stores the job and a delivery receipt. The relay never sees the confirmation.', '1 job stored'],
      ['Relay', 'Store', 'Resend', 'Deliver the same message', 'The relay retries within the deduplication window. The store recognizes the message ID and confirms the existing delivery.', '2 sends · 1 job'],
      ['Relay', 'Source', 'Confirm', 'Mark the message delivered', 'The relay records delivery at the source. The job still has its own execution and retry policy.', 'Delivery confirmed'],
    ],
  },
}

type Scenario = keyof typeof stories
function paymentFrames(deduplicate: boolean): Frame[] {
  const [first, crash, recover, retry] = stories.before.frames
  const repeat: Frame = deduplicate ? retry : [
    'Worker', 'Payments', 'Same key', 'The card is charged twice',
    'The replacement sends exactly the same key. This provider ignores it and creates a second charge. Runwick has no record of the first payment.',
    '2 calls · 2 charges',
  ]
  return [first, crash, recover, repeat, [
    'Worker', 'Store', 'Save result', 'One checkpoint in either case',
    deduplicate
      ? 'The original charge ID is now durable. Try switching off provider deduplication to see why counting checkpoints alone cannot tell you how many charges happened.'
      : 'Runwick records the second charge ID. The first charge still exists at the provider. Reconcile both payments before issuing a refund.',
    repeat[5],
  ]]
}

export function RunwickFlow({ start }: { start?: Scenario }) {
  const [id, setId] = useState<Scenario>(start ?? 'job')
  const [index, setIndex] = useState(0)
  const [playing, setPlaying] = useState(false)
  const [visible, setVisible] = useState(false)
  const [deduplicate, setDeduplicate] = useState(true)
  const root = useRef<HTMLElement>(null)
  const touched = useRef(false)
  const story = stories[id]
  const frames = id === 'before' ? paymentFrames(deduplicate) : story.frames
  const [from, to, , title, detail, outcome] = frames[index]
  const last = index === frames.length - 1
  const choices: Scenario[] = !start ? ['job', 'retry', 'after', 'before', 'outbox']
    : start === 'approval' || start === 'expiry' ? ['approval', 'expiry']
    : start === 'outbox' ? ['outbox'] : start === 'job' || start === 'retry' ? ['job', 'retry'] : ['after', 'before']

  useEffect(() => {
    const motion = window.matchMedia('(prefers-reduced-motion: reduce)')
    const stop = () => { if (motion.matches) setPlaying(false) }
    let inView = false
    const update = () => {
      setVisible(inView && !document.hidden)
      if (inView && !touched.current) {
        touched.current = true
        setPlaying(!motion.matches)
      }
    }
    const observer = new IntersectionObserver(([entry]) => {
      inView = entry.intersectionRatio >= 0.35
      update()
    }, { threshold: 0.35 })
    observer.observe(root.current!)
    document.addEventListener('visibilitychange', update)
    motion.addEventListener('change', stop)
    return () => {
      observer.disconnect()
      document.removeEventListener('visibilitychange', update)
      motion.removeEventListener('change', stop)
    }
  }, [])

  useEffect(() => {
    if (!playing || !visible) return
    if (last) { setPlaying(false); return }
    const timer = window.setTimeout(() => setIndex(index + 1), 5200)
    return () => window.clearTimeout(timer)
  }, [id, index, playing, visible, last])

  function seek(next: number, play = false) {
    touched.current = true
    setPlaying(play)
    setIndex(next)
  }
  const Action = last ? RotateCcw : playing ? Pause : Play
  return (
    <section ref={root} className="not-prose flow my-7 rounded-xl border border-border bg-card shadow-lift" aria-label="Interactive Runwick walkthrough">
      {choices.length > 1 && <div className="flex flex-wrap gap-1 border-b border-border p-3" role="group" aria-label="Scenario">
        {choices.map(key => (
          <button key={key} type="button" aria-pressed={key === id}
            className="rounded-md px-3 py-2 text-sm font-medium hover:bg-muted aria-pressed:bg-primary aria-pressed:text-primary-foreground"
            onClick={() => { setId(key); seek(0, playing) }}>
            {stories[key].name}
          </button>
        ))}
      </div>}
      <div className="flow-body">
        <div className="flow-board">
          <div className="grid grid-cols-3" aria-hidden>
            {story.actors.map(name => {
              const Icon: LucideIcon = actors[name]
              return <div key={name} className="flex flex-col items-center gap-1.5 text-xs font-medium">
                <span className={`grid size-10 place-items-center rounded-xl border transition-colors ${name === from || name === to ? 'border-primary bg-primary-soft text-primary' : 'border-border bg-card text-muted-foreground'}`}>
                  <Icon size={20} />
                </span>{name}
              </div>
            })}
          </div>
          <ol className="flow-trace" data-visible={visible}>
            {frames.map(([a, b, label, heading], i) => {
              const left = Math.min(story.actors.indexOf(a), story.actors.indexOf(b))
              const reverse = story.actors.indexOf(a) > story.actors.indexOf(b)
              return <li key={`${id}-${i}`}>
                <button type="button" onClick={() => seek(i)} aria-current={index === i ? 'step' : undefined}
                  aria-label={`${label}, step ${i + 1}. ${a === b ? a : `${a} to ${b}`}: ${heading}`}
                  className={`flow-event ${i < index ? 'past' : ''}`}>
                  <span className={`flow-line ${a === b ? 'local' : reverse ? 'reverse' : ''}`} style={{left: `${(left + (a === b ? 0 : 0.5)) * 100 / 3}%`}}>
                    <span className="flow-label">{label}</span>
                    {i === index && a !== b && <span key={String(deduplicate)} className="flow-packet" />}
                  </span>
                </button>
              </li>
            })}
          </ol>
          {id === 'before' && (
            <label className="mx-auto flex min-h-11 w-fit cursor-pointer items-center gap-2 px-3 text-sm font-medium">
              <input type="checkbox" className="size-4 accent-primary" checked={deduplicate}
                onChange={event => {
                  setDeduplicate(event.target.checked)
                  seek(3)
                }} />
              Provider honors the key
            </label>
          )}
        </div>
        <div className="flex flex-col gap-4 p-5 sm:p-6">
          <div className="flex flex-wrap items-center justify-between gap-2 font-mono text-xs text-muted-foreground">
            <span>Step {index + 1} / {frames.length}</span>
            <span className={`rounded px-2 py-1 ${id === 'before' && !deduplicate && index >= 3 ? 'bg-warning/10 text-danger' : 'bg-primary-soft text-primary'}`}>{outcome}</span>
          </div>
          <div className="flow-copy" aria-live={playing ? 'off' : 'polite'} aria-atomic="true">
            <p className="text-xl font-semibold tracking-tight">{title}</p>
            <p className="mt-2 text-sm leading-6 text-muted-foreground">{detail}</p>
          </div>
          <div className="mt-auto flex flex-wrap items-center gap-2">
            <button type="button" className="flex h-10 w-26 items-center justify-center gap-2 rounded-md bg-primary text-sm font-medium text-primary-foreground"
              onClick={() => seek(last ? 0 : index, last || !playing)}>
              <Action size={16} aria-hidden />{last ? 'Replay' : playing ? 'Pause' : 'Play'}
            </button>
            <button type="button" className="flow-arrow" aria-label="Previous step" disabled={!index} onClick={() => seek(index - 1)}><ChevronLeft size={17} /></button>
            <button type="button" className="flow-arrow" aria-label="Next step" disabled={last} onClick={() => seek(index + 1)}><ChevronRight size={17} /></button>
          </div>
          {!start && <Link href={`/docs/${story.guide}`} className="inline-flex items-center gap-2 self-start text-sm font-medium text-primary hover:underline">
            Read the guide <ArrowRight size={15} />
          </Link>}
        </div>
      </div>
    </section>
  )
}
