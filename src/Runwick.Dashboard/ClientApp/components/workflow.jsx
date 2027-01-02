import { StepLink } from './step-link'
import { Choice } from './ui/select'
import { usePage } from '@inertiajs/react'
import { IconAlertTriangle, IconArrowRight, IconChevronDown, IconChevronRight, IconEye, IconLoader2 } from '@tabler/icons-react'
import { useEffect, useRef, useState } from 'react'
import { duration } from './timeline'
import { Button } from './ui/button'
import { Checkbox } from './ui/checkbox'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from './ui/dialog'
import { Input } from './ui/input'
import { Label } from './ui/label'
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from './ui/table'
import { Textarea } from './ui/textarea'
import { cn } from './ui/utils'
import { CopyButton, StateBadge, csrf, time } from '../lib'

// Workflow pieces shared by the pages (24 §18): the action dialogs (preview, reason, acknowledge, one submit, the command ID kept
// for an unknown outcome), the protected reveal, and the waterfall with its table. Nothing here puts a value in a URL or a prop.

/** A JSON POST that is not a page visit (a preview, a lookup, a reveal): the answer or its code. */
export async function postJson(url, body) {
  try {
    const response = await fetch(url, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json', Accept: 'application/json', 'X-Runwick-Csrf': csrf() },
      body: JSON.stringify(body),
      credentials: 'same-origin',
      cache: 'no-store',
    })
    return { ok: response.ok, status: response.status, data: await response.json().catch(() => ({})) }
  } catch {
    return { ok: false, status: 0, data: { code: 'no_answer' } }
  }
}

export const parseJson = (text) => {
  try { return { ok: true, value: JSON.parse(text) } } catch (e) { return { ok: false, error: e.message } }
}

export const WAIT_KINDS = ['sleep', 'event', 'any', 'all', 'member', 'read', 'retry', 'job', 'workflow']
export const RUN_STATES = ['ready', 'running', 'waiting', 'needs_attention', 'completed', 'failed', 'cancelled', 'timed_out', 'continued']
const EVENT_KINDS = ['event', 'read', 'any', 'all', 'member']
export const isEventWait = (w) => EVENT_KINDS.includes(w.kind) && !!w.eventName

/** A run is closed when it can no longer run: the same states the server calls closed. */
export const isClosed = (state) => ['completed', 'failed', 'cancelled', 'timed_out', 'continued'].includes(state)

export const WAIT_LABEL = { sleep: 'Sleep', event: 'Event', any: 'Any of events', all: 'All of events', member: 'Member of a group', read: 'Read', retry: 'Retry back-off', job: 'Child job', workflow: 'Child workflow' }

const ACTIONS = {
  pause: { label: 'Pause', ability: 'wfPause', text: 'The worker finishes its current activation. The run stays paused when it next waits for work.' },
  resume: { label: 'Resume', ability: 'wfResume', text: 'The run continues. Signals and timers kept while it was paused are delivered.' },
  cancel: { label: 'Cancel', ability: 'wfCancel', ack: true, destructive: true, reason: 'optional', text: 'Asks the run to stop. A body that is running now stops at its next checkpoint, then cleanup runs. This cannot be undone.' },
  wake: { label: 'Wake', ability: 'wfWake', wake: true, reason: 'optional', text: 'Ends the selected sleep early. Only sleeps can be woken by hand.' },
  retry: { label: 'Retry step', ability: 'wfRetry', step: true, reason: 'optional', text: 'Runs the failed step again with a fresh attempt budget. It keeps its effect key, so another system sees a retry of the same request.' },
  'supply-result': { label: 'Supply result', ability: 'wfSupplyResult', step: true, reason: 'required', json: 'value', text: 'Records a result for the failed step without running it. The JSON must fit the step’s result type.' },
  rerun: { label: 'Rerun from here', ability: 'wfRerun', step: true, reason: 'required', ack: true, preview: true, warn: true, text: 'Keeps the results before this step and runs this step and the ones after it again, with new effect keys.' },
  fork: { label: 'Fork', ability: 'wfFork', step: true, reason: 'optional', ack: true, preview: true, warn: true, newRun: true, text: 'Starts an independent run from this checkpoint with the original input. The source run is not changed.' },
  'edit-and-rerun': { label: 'Edit and rerun', ability: 'wfEditAndRerun', reason: 'optional', ack: true, preview: true, warn: true, newRun: true, json: 'input', text: 'Starts a new run from the beginning with the input you give. No earlier result is reused.' },
  compensate: { label: 'Compensate', ability: 'wfCompensate', reason: 'required', ack: true, preview: true, compensate: true, text: 'Runs the registered undo operations for completed effects, in the order shown. Operators cannot supply code.' },
  signal: { label: 'Send signal', ability: 'wfSignal', json: 'payload', text: 'Delivers an event to this wait. The caller is recorded as the sender; the payload decides nothing about who may send.' },
}
export const ACTION_LABELS = Object.fromEntries(Object.entries(ACTIONS).map(([k, v]) => [k, v.label]))

const Preview = ({ items, title, tone }) => items?.length > 0 && (
  <div className="grid gap-1"><p className={cn('text-xs font-medium', tone)}>{title} ({items.length})</p>
    <ul className="grid max-h-32 gap-0.5 overflow-auto rounded-md border bg-muted/40 p-2 font-mono text-xs">{items.slice(0, 50).map((s) => <li key={s} className="break-all">{s}</li>)}
      {items.length > 50 && <li className="text-muted-foreground">and {items.length - 50} more</li>}</ul></div>
)

/**
 * One action on a run or a step, as a dialog (24 §18.5): the impact preview bound to the revision it was read at, a reason where the
 * API needs one, an acknowledgment for the actions that can repeat effects, one submit. The same command ID is sent again only for
 * the same body (an unknown outcome); a rejected submit reloads the preview at the run's new revision and asks again.
 */
export function ActionDialog({ action, run, step, stopBefore, waitId: clicked, command, onClose, onCloseAutoFocus, canLoadInput = false }) {
  const { base } = usePage().props
  const cfg = stopBefore
    ? { ...ACTIONS.pause, label: 'Stop before this step', text: `Request a pause before the first ${stopBefore} step. If it has started, it can finish. The pause then applies to the next step, if there is one. This branch might never run.` }
    : action === 'resume' && run.stopBefore && !run.run.paused
      ? { ...ACTIONS.resume, label: 'Remove stop', text: `Let the run continue through ${run.stopBefore}.` }
      : ACTIONS[action]
  const head = run.run
  const [reason, setReason] = useState('')
  const [ack, setAck] = useState(false)
  const [text, setText] = useState('')
  const [pid, setPid] = useState('')
  const [correlation, setCorrelation] = useState('')
  const waits = action === 'signal' ? run.openWaits.filter(isEventWait)
    : cfg.wake ? run.openWaits.filter(w => w.kind === 'sleep') : []
  // A row's own button names its wait; the dialog starts on that member, never on the first one listed.
  const [waitId, setWaitId] = useState(clicked ?? waits[0]?.waitId ?? '')
  const wait = waits.find(w => w.waitId === waitId)
  // Accepting a newer revision must never retarget a signal or wake to a different wait.
  const missingWait = (cfg.wake || action === 'signal') && !wait
  const [businessId, setBusinessId] = useState(() => `${run.businessId}:${action}:${crypto.randomUUID().slice(0, 8)}`)
  const [preview, setPreview] = useState(cfg.preview ? { status: 'loading' } : null)
  const [skipped, setSkipped] = useState([])
  const identity = useRef(null)
  const stepId = step?.stepId
  // The position on screen when the dialog opened: a poll that moves the run never silently becomes the expected revision (24 §18.6).
  const [seen, setSeen] = useState({ revision: head.revision, generation: head.generation })
  const moved = !cfg.preview && (head.revision !== seen.revision || head.generation !== seen.generation)

  useEffect(() => {
    if (!cfg.preview) return undefined
    let live = true
    setPreview({ status: 'loading' })
    setAck(false) // an acknowledgment belongs to the impact on screen
    postJson(`${base}/workflows:preview`, { action, runId: head.runId, stepId }).then((r) => {
      if (live) setPreview(r.ok ? { status: 'ready', data: r.data } : { status: 'error', code: r.data?.code ?? `http_${r.status}` })
    })
    return () => { live = false }
  }, [head.revision, head.runId, action, stepId, base]) // eslint-disable-line react-hooks/exhaustive-deps -- cfg is constant per action

  const data = preview?.data
  const blockers = data?.blockers ?? []
  const parsed = cfg.json ? parseJson(text) : null
  const needsReason = cfg.reason === 'required' && !reason.trim()
  const targets = cfg.compensate ? (data?.compensation ?? []).filter((s) => !skipped.includes(s)) : []
  const ready = (!cfg.preview || (preview?.status === 'ready' && blockers.length === 0)) && (!cfg.ack || ack) && !needsReason && !moved
    && (!cfg.compensate || (targets.length >= 1 && targets.length <= 100))
    && (!cfg.json || (cfg.json === 'payload' ? text.trim() === '' || parsed.ok : parsed.ok)) && !missingWait && (!cfg.newRun || businessId.trim())

  const body = {
    expectedRevision: cfg.preview ? data?.revision ?? head.revision : seen.revision,
    expectedGeneration: cfg.preview ? data?.generation ?? head.generation : seen.generation,
    reason: reason.trim() || undefined,
    acknowledge: cfg.ack ? ack : undefined,
    stopBefore,
    waitId: cfg.wake || action === 'signal' ? waitId : undefined,
    eventName: action === 'signal' ? wait?.eventName : undefined,
    correlationId: action === 'signal' && correlation.trim() ? correlation.trim() : undefined,
    value: cfg.json === 'value' && parsed?.ok ? parsed.value : undefined,
    input: cfg.json === 'input' && parsed?.ok ? parsed.value : undefined,
    payload: action === 'signal' ? (text.trim() === '' ? null : parsed?.value) : undefined,
    businessId: cfg.newRun ? businessId.trim() : undefined,
    steps: cfg.compensate ? targets : undefined, // always the chosen IDs: the API has no "all" default
  }
  const url = `${base}/workflows/${head.runId}${stepId ? `/steps/${encodeURIComponent(stepId)}` : ''}/${action}`
  const submit = () => {
    const json = JSON.stringify(body)
    if (identity.current?.json !== json) identity.current = { json, id: crypto.randomUUID() }
    const message = stopBefore ? 'Stop requested. Check the run state.' : cfg.newRun ? 'The new run was started.' : 'done'
    command.run(cfg.label, url, body, message, (ok) => { if (ok) onClose() }, identity.current.id)
  }
  const busy = command.busy(url)

  // Reading the current input is an audited reveal; the editor then holds it in this dialog only.
  const loadInput = async () => {
    const r = await postJson(`${base}/workflows/${head.runId}/payload:reveal`, { target: 'input', reason: reason.trim() || 'Edit and rerun' })
    if (r.ok) setText(JSON.stringify(r.data.value, null, 2))
  }

  return (
    <Dialog open onOpenChange={(open) => { if (!open) onClose() }}>
      <DialogContent onCloseAutoFocus={onCloseAutoFocus} className="max-h-[90vh] max-w-2xl overflow-y-auto" data-testid={`dialog-${action}`}>
        <DialogHeader>
          <DialogTitle>{cfg.label}{stepId && <> <span className="font-mono text-sm font-normal text-muted-foreground">{step.name}</span></>}</DialogTitle>
          <DialogDescription>{cfg.text}</DialogDescription>
        </DialogHeader>
        <div className="grid gap-4">
          <p className="text-xs text-muted-foreground">Checked against revision <span className="tabular-nums" data-testid="dialog-revision">{body.expectedRevision}</span>, generation {body.expectedGeneration}.</p>
          {moved && <div data-testid="run-moved" className="flex flex-wrap items-center justify-between gap-2 rounded-md border border-warning/40 bg-warning/5 p-2 text-sm">
            <span className="flex items-center gap-2"><IconAlertTriangle className="size-4 shrink-0 text-warning" aria-hidden />The run changed since you opened this (now revision {head.revision}, generation {head.generation}). Check it again before you go ahead.</span>
            <Button size="sm" variant="outline" data-testid="accept-moved" onClick={() => setSeen({ revision: head.revision, generation: head.generation })}>Use the current state</Button></div>}
          {cfg.preview && <section aria-label="Impact preview" data-testid="preview" className="grid gap-3 rounded-lg border p-3">
            {preview.status === 'loading' && <p className="flex items-center gap-2 text-sm text-muted-foreground"><IconLoader2 className="size-4 animate-spin" />Reading the impact…</p>}
            {preview.status === 'error' && <p className="text-sm text-destructive" data-testid="preview-error">The impact could not be read: <code>{preview.code}</code></p>}
            {preview.status === 'ready' && <>
              {blockers.length > 0 && <div data-testid="blockers" className="grid gap-1 rounded-md bg-chocolate-50 p-2 text-sm text-chocolate-800 dark:bg-chocolate-400/10 dark:text-chocolate-200">
                <p className="font-medium">Blocked</p><ul className="list-disc pl-5">{blockers.map((b) => <li key={b}><code>{b}</code></li>)}</ul></div>}
              {data.cut && <>
                <Preview items={data.cut.inherited} title="Kept (results reused)" />
                <Preview items={data.cut.invalidated} title="Run again" tone="text-warning" />
                <Preview items={data.cut.freshInput} title="Wait for fresh input" tone="text-warning" />
                <Preview items={data.cut.impactedChildren} title="Child runs affected" />
              </>}
              {cfg.compensate && <div className="grid gap-1"><p className="text-xs font-medium">Undo operations, in order ({data.compensation?.length ?? 0})</p>
                <ol className="grid gap-1 text-sm">{(data.compensation ?? []).map((s, i) => (
                  <li key={s} className="flex items-center gap-2"><Checkbox aria-label={`Include ${s}`} checked={!skipped.includes(s)}
                    onCheckedChange={(on) => setSkipped((k) => (on ? k.filter((x) => x !== s) : [...k, s]))} /><span className="text-muted-foreground tabular-nums">{i + 1}.</span><code className="break-all text-xs">{s}</code></li>
                ))}</ol>
                {(data.compensation ?? []).length === 0 && <p className="text-sm text-muted-foreground">Nothing to undo.</p>}
                {targets.length > 100 && <p className="text-sm text-destructive">Choose at most 100 at a time.</p>}</div>}
              {action === 'edit-and-rerun' && blockers.length === 0 && <p className="text-sm text-muted-foreground">The new run uses the replacement input below. No earlier result is reused.</p>}
            </>}
          </section>}
          {cfg.warn && <p className="flex items-start gap-2 rounded-md border border-warning/40 bg-warning/5 p-2 text-sm"><IconAlertTriangle className="mt-0.5 size-4 shrink-0 text-warning" aria-hidden />
            Work that runs again may repeat effects in other systems, such as a charge or an email, unless they are safe to repeat.</p>}
          {missingWait && <p role="alert" data-testid="missing-wait" className="text-sm text-destructive">
            The selected wait has ended. {waits.length ? 'Choose another wait to continue.' : 'No other wait is available for this action.'}
          </p>}
          {cfg.wake && <div className="grid gap-1.5"><Label htmlFor="wf-wake">Sleep to end</Label>
            <Choice id="wf-wake" data-testid="wake-wait" value={waitId} onValueChange={setWaitId} options={waits}
              keyOf={(w) => w.waitId} label={(w) => `${w.dueAt ? `due ${time(w.dueAt)}` : 'no due time'} (${w.waitId.slice(0, 8)})`} /></div>}
          {action === 'signal' && <>
            <div className="grid gap-1.5"><Label htmlFor="wf-signal-wait">Open wait</Label>
              <Choice id="wf-signal-wait" data-testid="signal-wait" value={waitId} onValueChange={setWaitId} options={waits}
              keyOf={(w) => w.waitId} label={(w) => `${w.eventName} (${w.kind})`} /></div>
            <div className="grid gap-1.5"><Label htmlFor="wf-correlation">Correlation ID (only when the address needs one)</Label>
              <Input id="wf-correlation" value={correlation} onChange={(e) => setCorrelation(e.target.value)} /></div>
          </>}
          {cfg.json && <div className="grid gap-1.5">
            <div className="flex items-center justify-between gap-2"><Label htmlFor="wf-json">{cfg.json === 'input' ? 'New input (JSON)' : cfg.json === 'value' ? 'Result (JSON)' : 'Payload (JSON, empty for null)'}</Label>
              {canLoadInput && <Button type="button" size="sm" variant="ghost" data-testid="load-input" onClick={loadInput}><IconEye />Load current input (audited)</Button>}</div>
            <Textarea id="wf-json" data-testid="json" rows={6} spellCheck={false} autoComplete="off" className="font-mono text-xs" value={text} onChange={(e) => setText(e.target.value)}
              aria-invalid={(text.trim() !== '' || cfg.json !== 'payload') && parsed && !parsed.ok ? true : undefined} />
            {parsed && !parsed.ok && (text.trim() !== '' || cfg.json !== 'payload') && <p className="text-xs text-destructive">Not valid JSON: {parsed.error}</p>}
            {cfg.json === 'input' && <p className="text-xs text-muted-foreground">The editor is not filled from the page. Loading the current input is a disclosure that is audited; what you type stays in this dialog.</p>}
          </div>}
          {cfg.newRun && <div className="grid gap-1.5"><Label htmlFor="wf-business">Business ID of the new run</Label>
            <Input id="wf-business" data-testid="business-id" value={businessId} onChange={(e) => setBusinessId(e.target.value)} />
            <p className="text-xs text-muted-foreground">It must be new: the new run has its own binding, independent of this one.</p></div>}
          {cfg.reason && <div className="grid gap-1.5"><Label htmlFor="wf-reason">Reason{cfg.reason === 'required' ? '' : ' (optional)'}</Label>
            <Input id="wf-reason" data-testid="reason" maxLength={500} value={reason} onChange={(e) => setReason(e.target.value)} /></div>}
          {cfg.ack && <label className="flex items-start gap-2 text-sm"><Checkbox data-testid="acknowledge" className="mt-0.5" checked={ack} onCheckedChange={(v) => setAck(v === true)} />
            <span>{cfg.destructive ? 'I understand this cannot be undone.' : 'I have read the impact above and want to go ahead.'}</span></label>}
        </div>
        <DialogFooter>
          <Button variant="outline" onClick={onClose}>Back</Button>
          <Button data-testid="submit" variant={cfg.destructive ? 'destructive' : 'default'} disabled={!ready || busy} onClick={submit}>
            {busy && <IconLoader2 className="animate-spin" />}{cfg.label}</Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  )
}

/**
 * A reveal in its own view (24 §18.6): nothing is requested until a reason is given, the value lives in this component only and is
 * gone when it closes or the page changes, and the dialog says that what was shown cannot be taken back.
 */
export function RevealDialog({ reveal, run, onClose, onCloseAutoFocus }) {
  const { base } = usePage().props
  const [reason, setReason] = useState('')
  const [state, setState] = useState({ status: 'idle' })
  const go = async () => {
    setState({ status: 'loading' })
    const r = await postJson(`${base}/workflows/${run.run.runId}/${reveal.error ? 'error' : 'payload'}:reveal`, { target: reveal.target, stepId: reveal.stepId, waitId: reveal.waitId, reason: reason.trim() })
    if (!r.ok) {
      setState({ status: 'error', text: r.status === 410 ? 'The detail of this run has expired.' : r.status === 403 ? 'You do not have the permission for this.' : `${r.data?.code ?? 'error'} (${r.status})` })
      return
    }
    const v = reveal.error ? r.data.error : r.data.value
    setState({ status: 'ok', text: typeof v === 'string' ? v : JSON.stringify(v, null, 2) ?? 'null' })
  }
  useEffect(() => () => setState({ status: 'idle' }), [])
  return (
    <Dialog open onOpenChange={(open) => { if (!open) onClose() }}>
      <DialogContent onCloseAutoFocus={onCloseAutoFocus} className="max-w-2xl" data-testid="reveal-dialog">
        <DialogHeader><DialogTitle>{reveal.title}</DialogTitle>
          <DialogDescription>This shows business data. The disclosure is recorded with your name and reason before it is shown, and once shown it cannot be recalled. It is not kept on this page after you close this window.</DialogDescription></DialogHeader>
        {state.status !== 'ok' && <div className="grid gap-1.5"><Label htmlFor="wf-reveal-reason">Reason</Label>
          <Input id="wf-reveal-reason" data-testid="reveal-reason" maxLength={500} value={reason} onChange={(e) => setReason(e.target.value)} /></div>}
        {state.status === 'error' && <p className="text-sm text-destructive" data-testid="reveal-error-text">{state.text}</p>}
        {state.status === 'ok' && <div className="grid gap-2 rounded-lg border bg-muted/40 p-3">
          <div className="flex items-center justify-between text-xs font-medium text-muted-foreground"><span>{reveal.title}</span><CopyButton value={state.text} label="Copy value" /></div>
          <pre data-testid="revealed" className="max-h-96 overflow-auto font-mono text-xs break-all whitespace-pre-wrap">{state.text}</pre></div>}
        <DialogFooter>
          <Button variant="outline" onClick={onClose}>{state.status === 'ok' ? 'Close and clear' : 'Back'}</Button>
          {state.status !== 'ok' && <Button data-testid="reveal-go" disabled={!reason.trim() || state.status === 'loading'} onClick={go}>
            {state.status === 'loading' ? <IconLoader2 className="animate-spin" /> : <IconEye />}Reveal</Button>}
        </DialogFooter>
      </DialogContent>
    </Dialog>
  )
}

// ---- Waterfall and graph ---------------------------------------------------------------------------------------------------

const place = (left, width) => (el) => { if (el) { el.style.left = `${left}%`; el.style.width = `${width}%` } } // the CSSOM, not a style attribute (CSP)
const BAR = {
  succeeded: 'bg-lime-yellow-600 dark:bg-lime-yellow-500', failed: 'bg-chocolate-600 dark:bg-chocolate-400', running: 'bg-pine-blue-600 dark:bg-pine-blue-400',
  pending: 'bg-midnight-violet-400', skipped: 'bg-midnight-violet-300',
}
const barOf = (state) => BAR[state] ?? 'bg-midnight-violet-400'

// Occurrences count calls per key. Distinct siblings can all be occurrence
// zero; identify them by the position shown on the step page instead.
export const stepLabel = s => s.keyed ? `${s.name} #${s.ordinal}` : s.name

/** Steps and their delays as rows: keyed fan-out grouped by name, waits hollow, back-off between attempts. */
export function buildRows(run, steps, analysis) {
  const t0 = Date.parse(run.run.createdAt)
  const end = Math.max(Date.parse(run.run.completedAt ?? run.observedAt), ...steps.map((s) => Date.parse(s.completedAt) || 0))
  const delays = analysis?.delays ?? []
  const segs = (s) => {
    const own = delays.filter((d) => d.recordId === s.stepId && (d.kind === 'step' || d.kind === 'backoff'))
    return own.length > 0 ? own.map((d) => ({ kind: d.kind, from: Date.parse(d.from), to: Date.parse(d.to) }))
      : [{ kind: 'step', from: Date.parse(s.createdAt), to: Math.max(Date.parse(s.completedAt), Date.parse(s.createdAt)) }]
  }
  const rows = []
  const groups = new Map()
  for (const s of steps) {
    const row = { id: s.stepId, label: stepLabel(s), step: s, segs: segs(s), state: s.state, from: Math.min(...segs(s).map((x) => x.from)), to: Math.max(...segs(s).map((x) => x.to)) }
    if (s.keyed) {
      const g = groups.get(s.name) ?? (groups.set(s.name, { id: `group:${s.name}`, label: s.name, group: true, children: [], state: 'succeeded' }), rows.push(groups.get(s.name)), groups.get(s.name))
      g.children.push(row)
      if (s.state === 'failed') g.state = 'failed'
      else if (g.state !== 'failed' && s.state !== 'succeeded') g.state = s.state
    } else rows.push(row)
  }
  for (const g of groups.values()) {
    g.from = Math.min(...g.children.map((c) => c.from))
    g.to = Math.max(...g.children.map((c) => c.to))
    g.segs = [{ kind: 'step', from: g.from, to: g.to }]
  }
  // Ranked delays exclude intended waits. Use the same snapshot as the map.
  // Only open waits grow with the clock. A missing resolution time stays unknown.
  for (const w of [...(run.waitHistory?.waits ?? []), ...run.openWaits]) {
    const from = Date.parse(w.createdAt)
    const to = !w.state ? end : w.resolvedAt ? Date.parse(w.resolvedAt) : null
    rows.push({ id: w.waitId, label: `wait: ${w.eventName ?? w.kind}`, wait: true, kind: w.kind, state: w.state ?? 'waiting',
      from, to, segs: to == null ? [] : [{ kind: 'wait', from, to }] })
  }
  rows.sort((a, b) => a.from - b.from)
  return { rows, t0, span: Math.max(end - t0, 1) }
}

function Row({ row, t0, span, depth = 0, selected, base, runId, open, onToggle }) {
  const pct = (t) => Math.min(100, Math.max(0, ((t - t0) / span) * 100))
  const label = <span className="min-w-0 truncate">{row.label}</span>
  const Name = row.step
    ? <StepLink href={`${base}/workflows/${runId}/steps/${encodeURIComponent(row.step.stepId)}`} title={row.label} className="min-w-0 truncate rounded-sm outline-none hover:underline focus-visible:ring-[3px] focus-visible:ring-ring/50">{row.label}</StepLink>
    : label
  const on = selected && selected === row.id
  const elapsed = row.to == null ? 'duration unavailable' : duration(row.to - row.from)
  return (
    <li data-testid="wf-row" data-state={row.state} className={cn('grid grid-cols-[min(42%,16rem)_minmax(0,1fr)] items-center gap-3 rounded-md px-1 py-0.5', on && 'bg-accent ring-2 ring-primary')}>
      <span className={cn('flex min-w-0 flex-wrap items-center gap-x-1.5 text-sm', depth > 0 && 'pl-4')}>
        {row.group ? <button type="button" aria-expanded={open} aria-label={`${open ? 'Collapse' : 'Expand'} ${row.label}`} onClick={onToggle} className="rounded-sm outline-none focus-visible:ring-[3px] focus-visible:ring-ring/50">
          {open ? <IconChevronDown className="size-4" /> : <IconChevronRight className="size-4" />}</button> : null}
        {Name}
        {row.group && <span className="text-xs text-muted-foreground">×{row.children.length}</span>}
        <span className="text-xs text-muted-foreground">{row.state}</span>
      </span>
      <span className="relative h-6 rounded bg-muted/50" role="img" aria-label={`${row.label}: ${row.state}, ${elapsed}`}>
        {row.segs.map((sg, i) => {
          const l = pct(sg.from), w = Math.max(pct(sg.to) - l, 0.6)
          return <span key={i} ref={place(l, w)} title={`${sg.kind}: ${duration(sg.to - sg.from)}`} className={cn('absolute inset-y-0.5 rounded-sm',
            sg.kind === 'wait' ? 'border-2 border-dashed border-pine-blue-500 bg-transparent' : sg.kind === 'backoff' ? 'border border-chocolate-500 bg-chocolate-300/40' : barOf(row.state))} />
        })}
        <span className="absolute inset-y-0 right-1 flex items-center text-[0.7rem] text-foreground/80 tabular-nums">{elapsed}</span>
      </span>
    </li>
  )
}

/** The durable timestamps of a run as bars; waits hollow, back-off tinted, fan-out grouped. Selected: a delay chosen in Bottlenecks. */
export function Waterfall({ run, steps, analysis, selected }) {
  const { base } = usePage().props
  const { rows, t0, span } = buildRows(run, steps, analysis)
  const [opened, setOpened] = useState({})
  if (rows.length === 0) {
    return <p className="py-8 text-center text-sm text-muted-foreground" data-testid="wf-empty">
      {isClosed(run.run.state) ? 'No steps were recorded for this run.' : 'No steps yet. Steps appear here as the handler runs; only what has run is drawn, never the steps a handler may still reach.'}</p>
  }
  const ticks = [0, 0.25, 0.5, 0.75, 1]
  return (
    <div className="grid grid-cols-1 gap-2" data-testid="waterfall">
      <div className="grid grid-cols-[min(42%,16rem)_minmax(0,1fr)] gap-3 px-1 text-xs text-muted-foreground" aria-hidden>
        <span />
        <span className="flex justify-between tabular-nums">{ticks.map((t) => <span className={t > 0 && t < 1 ? 'hidden lg:inline' : ''} key={t}>+{duration(span * t)}</span>)}</span>
      </div>
      <ol className="grid grid-cols-1 gap-0.5">
        {rows.map((row) => {
          const open = opened[row.id] ?? row.children?.length <= 8
          return [<Row key={row.id} row={row} t0={t0} span={span} selected={selected} base={base} runId={run.run.runId} open={open} onToggle={() => setOpened((o) => ({ ...o, [row.id]: !open }))} />,
            ...(row.group && open ? row.children.map((c) => <Row key={c.id} row={c} depth={1} t0={t0} span={span} selected={selected} base={base} runId={run.run.runId} />) : [])]
        })}
      </ol>
      <p className="flex flex-wrap gap-x-4 gap-y-1 text-xs text-muted-foreground">
        <span>Solid: step attempt</span><span>Dashed outline: waiting</span><span>Tinted with border: retry back-off</span><span>Each bar also carries its state and duration as text.</span></p>
    </div>
  )
}

/** The same data as a table: keyboard and screen-reader friendly, every column the bars encode. */
export function StepTable({ run, steps, selected }) {
  const { base } = usePage().props
  return (
    <Table data-testid="step-table">
      <TableHeader><TableRow className="hover:bg-transparent"><TableHead>#</TableHead><TableHead>Step</TableHead><TableHead>Kind</TableHead><TableHead>State</TableHead><TableHead className="text-right">Attempts</TableHead>
        <TableHead>Started</TableHead><TableHead>Took</TableHead><TableHead>Generation</TableHead><TableHead className="w-10" /></TableRow></TableHeader>
      <TableBody>{steps.map((s) => (
        <TableRow key={s.stepId} data-testid="step-row" data-state={s.stepId === selected ? 'selected' : undefined}>
          <TableCell className="text-muted-foreground tabular-nums">{s.ordinal}</TableCell>
          <TableCell className="max-w-72 truncate font-medium"><StepLink href={`${base}/workflows/${run.run.runId}/steps/${encodeURIComponent(s.stepId)}`} className="rounded-sm underline-offset-4 outline-none hover:underline focus-visible:ring-[3px] focus-visible:ring-ring/50">{stepLabel(s)}</StepLink>
            {s.keyed && <span className="ml-1.5 text-xs text-muted-foreground">keyed</span>}</TableCell>
          <TableCell className="text-muted-foreground">{s.kind}</TableCell>
          <TableCell><StateBadge state={s.state} />{s.errorCode && <code className="ml-1.5 text-xs">{s.errorCode}</code>}{s.inherited && <span className="ml-1.5 text-xs text-muted-foreground">inherited</span>}</TableCell>
          <TableCell className="text-right tabular-nums">{s.attempts}</TableCell>
          <TableCell className="whitespace-nowrap text-muted-foreground">{time(s.createdAt)}</TableCell>
          <TableCell className="tabular-nums">{duration(Date.parse(s.completedAt) - Date.parse(s.createdAt))}</TableCell>
          <TableCell className="tabular-nums">{s.generation}</TableCell>
          <TableCell><Button asChild size="icon-sm" variant="ghost"><StepLink href={`${base}/workflows/${run.run.runId}/steps/${encodeURIComponent(s.stepId)}`} aria-label={`Open step ${stepLabel(s)}`}><IconArrowRight /></StepLink></Button></TableCell>
        </TableRow>
      ))}</TableBody>
    </Table>
  )
}

/**
 * Steps as columns from their recorded dependencies (24 §19.8): a step sits one column after the latest step it depended on, and keyed
 * steps of one name with the same dependencies (a fan-out) share a node. Runs without recorded dependencies show the order reached.
 */
export function buildGraph(steps, expandThrough = 0) {
  if (!steps.some((s) => Array.isArray(s.dependsOn))) return null
  const groups = new Map()
  for (const s of steps) {
    const deps = [...(s.dependsOn ?? [])].sort()
    const id = s.keyed ? 'group:' + JSON.stringify([s.name, deps]) : s.stepId
    let node = groups.get(id)
    if (!node) {
      node = { id, label: s.name, group: s.keyed, children: [], deps, level: -1 }
      groups.set(id, node)
    }
    node.children.push({ id: s.stepId, label: stepLabel(s), state: s.state, step: s })
  }
  // The process map draws small groups as individual boxes. Resolve edges
  // after expanding so a successor of just one sibling points to that box.
  const nodes = [...groups.values()].flatMap(n => n.group && n.children.length <= expandThrough
    ? n.children.map(c => ({ ...n, id: c.id, label: c.label, group: false, children: [c] }))
    : n)
  const nodeOf = new Map()
  for (const n of nodes) for (const c of n.children) nodeOf.set(c.id, n)
  for (const n of nodes) n.after = [...new Set(n.deps.map(d => nodeOf.get(d)).filter(d => d && d !== n))]
  const level = (n, seen = new Set()) => {
    if (n.level >= 0) return n.level
    if (seen.has(n)) return 0 // not reachable for recorded dependencies; a guard, not a layout rule
    seen.add(n)
    n.level = n.after.length === 0 ? 0 : 1 + Math.max(...n.after.map((d) => level(d, seen)))
    return n.level
  }
  const columns = []
  for (const n of nodes) (columns[level(n)] ??= []).push(n)
  return columns.filter(Boolean)
}

export function StepGraph({ run, steps, selected }) {
  const { base } = usePage().props
  const columns = buildGraph(steps)
  const href = (c) => `${base}/workflows/${run.run.runId}/steps/${encodeURIComponent(c.step.stepId)}`
  const renderNode = n => (
    <div key={n.id} data-testid="graph-node" data-after={n.after.map((d) => d.label).join(',')} className={cn('grid min-w-28 gap-1 rounded-lg border bg-card p-2 text-xs',
      n.children.some((c) => c.id === selected) && 'ring-2 ring-primary')}>
      {n.children.slice(0, 6).map((c) => <StepLink key={c.id} href={href(c)}
        className="flex min-w-0 items-center justify-between gap-2 rounded-sm outline-none hover:underline focus-visible:ring-[3px] focus-visible:ring-ring/50"><span className="wrap-anywhere">{c.label}</span><StateBadge state={c.state} /></StepLink>)}
      {n.children.length > 6 && <span className="text-muted-foreground">and {n.children.length - 6} more in parallel</span>}
      {n.after.length > 0 && <span className="wrap-anywhere text-muted-foreground">after {n.after.map((d) => d.label).join(', ')}</span>}
    </div>
  )
  if (columns) {
    if (columns.length === 0) return null
    return (
      <ol data-testid="step-graph" data-recorded="true" aria-label="Steps by their recorded dependencies" className="flex flex-wrap items-start gap-2">
        {columns.map((col, i) => (
          <li key={i} className="flex min-w-0 max-w-full items-center gap-2">
            <div className="grid min-w-0 gap-2">{col.map(renderNode)}</div>
            {i < columns.length - 1 && <IconArrowRight aria-hidden className="size-4 text-muted-foreground" />}
          </li>
        ))}
      </ol>
    )
  }
  const { rows } = buildRows(run, steps, null)
  const stepRows = rows.filter((r) => !r.wait)
  if (stepRows.length === 0) return null
  return (
    <ol data-testid="step-graph" data-recorded="false" aria-label="Steps in the order they were reached" className="flex flex-wrap items-stretch gap-2">
      {stepRows.map((r, i) => (
        <li key={r.id} className="flex items-center gap-2">
          {renderNode({ id: r.id, label: r.label, after: [], children: r.group ? r.children : [r] })}
          {i < stepRows.length - 1 && <IconArrowRight aria-hidden className="size-4 text-muted-foreground" />}
        </li>
      ))}
    </ol>
  )
}
