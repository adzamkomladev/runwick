import { StepLink, StepNavigation } from '../components/step-link'
import { StepPanel } from '../components/step-panel'
import { ExpectedSteps, liveSteps, ProcessMap } from '../components/process-map'
import { DropdownMenu, DropdownMenuTrigger, DropdownMenuContent, DropdownMenuItem } from '../components/ui/dropdown-menu'
import { router, usePage } from '@inertiajs/react'
import {
  IconAlertTriangle, IconBan, IconCheck, IconChevronDown, IconCircleDashed, IconClockPlay, IconEye, IconGitFork, IconHourglass, IconListDetails, IconLoader2, IconPlayerPause,
  IconPlayerPlay, IconRefresh, IconSend, IconSettingsAutomation, IconSitemap, IconTable, IconTimeline, IconUserBolt,
} from '@tabler/icons-react'
import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import { BarList } from '../components/charts'
import { Kpi, KpiStrip } from '../components/kpis'
import { duration, relative, Timeline } from '../components/timeline'
import { Badge } from '../components/ui/badge'
import { Button } from '../components/ui/button'
import { Card, CardAction, CardContent, CardHeader, CardTitle } from '../components/ui/card'
import { Tabs, TabsContent, TabsList, TabsTrigger } from '../components/ui/tabs'
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '../components/ui/table'
import { ActionDialog, isClosed, isEventWait, RevealDialog, StepGraph, stepLabel, StepTable, WAIT_LABEL, Waterfall } from '../components/workflow'
import { CommandBar, Copyable, Layout, NameLink, StateBadge, TableCard, time, useCommand, usePoll, useSkeleton } from '../lib'

const Field = ({ label, children, testId }) => <div className="grid min-w-0 grid-cols-1 gap-1"><dt className="text-xs text-muted-foreground">{label}</dt><dd data-testid={testId} className="min-w-0 text-sm break-words">{children ?? '—'}</dd></div>

const GAPS = {
  activation_latency_not_recorded: 'The time between a signal or timer and the body starting again (queueing, claiming and replay) is not recorded, so it appears as “other”.',
  inherited_steps_timed_in_source_generation: 'Steps inherited from an earlier generation were timed when they first ran, not in this generation.',
  overlapping_intervals: 'Parallel steps and waits overlap, so the parts add up to more than the elapsed time.',
}

/** What the run is doing now, in the words an operator needs: waiting for input, paused, due, queued, running or stuck. */
function nextLine(run, now, running) {
  const r = run.run
  const waits = run.openWaits
  if (r.state === 'needs_attention') return run.failedSteps
    ? 'Needs an operator. Review the failed step to retry it or supply a result.'
    : `Needs an operator${r.attentionCode ? ' (' + r.attentionCode.replaceAll('_', ' ') + ')' : ''}.`
  if (r.state === 'waiting') {
    const sleep = waits.find((w) => w.kind === 'sleep' && w.dueAt)
    const late = sleep && Date.parse(sleep.dueAt) < now - 5000
    const base = late ? `This run was due to wake at ${time(sleep.dueAt)}.`
      : sleep ? `Sleeping until ${time(sleep.dueAt)}.`
        : waits.length > 0 ? `Waiting for ${waits.map(w => w.eventName ?? WAIT_LABEL[w.kind]?.toLowerCase() ?? w.kind).join(', ')}.` : 'Waiting.'
    return r.paused ? `${base} The run is paused, so anything that arrives is kept until it is resumed.` : base
  }
  if (r.state === 'ready') return r.paused ? 'Ready to run, but paused.' : 'Queued for a worker slot. If it stays here, check that a live worker can run this version (Definitions).'
  if (running.length) {
    const names = running.map(([, name]) => name)
    const shown = names.slice(0, 2).join(' and ')
    return `At the last lease renewal the worker was running ${shown}${names.length > 2 ? ` and ${names.length - 2} more` : ''}.`
  }
  if (r.state === 'running') return 'A worker is running the workflow.'
  if (r.state === 'completed') return `Completed in ${duration(run.elapsedMs)}.`
  if (r.state === 'continued') return 'Continued in a new run.'
  if (isClosed(r.state)) return `The run ${r.state === 'cancelled' ? 'was cancelled' : r.state.replaceAll('_', ' ')}.`
  if (r.abandonReason) return `Stopping (${r.abandonReason.replaceAll('_', ' ')}).`
  return r.state.replaceAll('_', ' ')
}

/** The run's history by durable time: created, each step, each operator command and the end. */
function timeline(run, steps, history) {
  const r = run.run
  const out = [{ id: 'created', at: r.createdAt, title: 'Created', icon: IconCircleDashed, state: 'pending', note: <>Queue <b className="font-medium text-foreground">{r.queue}</b>, version {r.version}</> }]
  for (const s of steps ?? []) {
    if (s.inherited) continue
    out.push({ id: `s-${s.stepId}`, at: s.completedAt, title: `Step ${s.name}: ${s.state}`, icon: s.state === 'failed' ? IconAlertTriangle : IconCheck, state: s.state, error: s.errorCode,
      note: s.attempts > 1 ? `${s.attempts} attempts` : null })
  }
  for (const h of history?.items ?? []) {
    out.push({ id: `h-${h.commandId}`, at: h.occurredAt, title: h.operation.replace(/^Workflow/, ''), icon: IconUserBolt, state: 'pending', actor: h.actorDisplay ?? h.actorSubject, note: h.effect?.replaceAll('_', ' ') })
  }
  out.sort((a, b) => Date.parse(a.at) - Date.parse(b.at))
  if (r.completedAt) out.push({ id: 'end', at: r.completedAt, title: `Ended: ${r.state.replaceAll('_', ' ')}`, icon: IconClockPlay, state: r.state === 'completed' ? 'succeeded' : 'failed' })
  else out.push({ id: 'now', at: null, title: `Now ${r.state.replaceAll('_', ' ')}`, state: r.state, live: true })
  return out
}

function firstPage(url) {
  const u = new URL(url, window.location.href)
  u.searchParams.delete('cursor')
  return u.pathname + u.search + u.hash
}

const runProps = ['steps', 'step', 'run', 'runClock', 'can', 'notice']
const liveRunProps = [...runProps, 'pattern']

function useLoadMore(steps, { generation, revision }, runUrl, only) {
  const { url, props: { notice } } = usePage()
  const skeleton = useSkeleton()
  const [state, setState] = useState({ generation, mergedAt: null, loading: false })
  const merged = state.generation === generation && state.mergedAt != null
  const stale = merged && state.mergedAt !== revision
  // Parallel saves can fill gaps *before* a cursor. When the run advances,
  // replace the merged snapshot from page one, even if it had no next page.
  // Clock-only polls keep all loaded pages and don't read steps again.
  useEffect(() => {
    if (!stale || state.loading || skeleton || steps.expired) return
    setState({ generation, mergedAt: null, loading: true, refreshing: true })
    router.reload({ only, reset: ['steps'],
      onFinish: () => setState({ generation, mergedAt: null, loading: false }) })
  }, [stale, state.loading, skeleton, steps.expired, generation, only])
  // A direct visit already has page one. Remove the rejected cursor from
  // the current history entry so later polls and Load more use that page.
  useEffect(() => {
    if (!skeleton && !state.loading && notice === 'invalid_cursor' && new URL(url, window.location.href).searchParams.has('cursor')) {
      router.replace({ url: firstPage(url), preserveState: true, preserveScroll: true })
    }
  }, [url, notice, skeleton, state.loading])
  const load = () => {
    setState((x) => ({ ...x, loading: true }))
    let appended = false
    // A cursor belongs to one generation: after a rerun the server refuses it and answers no rows (notice invalid_cursor), so nothing
    // of the new generation is appended to the old list; the list and the run are then read again together and replace what is shown.
    // The run and steps are separate reads: a rerun between them shows in either signal.
    router.reload({ only, data: { cursor: steps.next }, preserveUrl: true, preserveScroll: true,
      onSuccess: (page) => {
        appended = page.props.run?.run?.generation === generation && page.props.notice !== 'invalid_cursor'
        if (!appended) router.get(page.props.step ? firstPage(url) : runUrl, {}, { replace: true, preserveScroll: true })
      },
      onFinish: () => setState(x => ({ generation, mergedAt: appended ? revision : x.mergedAt, loading: false })) })
  }
  return { more: merged, loading: state.loading, refreshing: stale || state.refreshing, load }
}

function Bottlenecks({ analysis, onShow }) {
  if (analysis === undefined) return <p className="flex items-center gap-2 py-6 text-sm text-muted-foreground"><IconLoader2 className="size-4 animate-spin" />Reading where the time went…</p>
  if (analysis?.expired) return <p className="py-6 text-sm text-muted-foreground" data-testid="analysis-expired">The detail of this run has expired, so its timings are no longer kept.</p>
  const waits = Object.entries(analysis.waitingMs ?? {}).filter(([, v]) => v > 0).map(([label, value]) => ({ label: `waiting: ${label}`, value, display: duration(value) }))
  const delays = analysis.delays.filter((d) => d.kind === 'step' || d.kind === 'backoff').sort((a, b) => b.ms - a.ms).slice(0, 10)
  const waitList = analysis.delays.filter((d) => d.kind.startsWith('wait:')).sort((a, b) => b.ms - a.ms).slice(0, 5)
  const parts = [{ label: 'Active (attempts)', value: analysis.activeMs, display: duration(analysis.activeMs) }, { label: 'Retry back-off', value: analysis.backoffMs, display: duration(analysis.backoffMs) },
    { label: 'Activation queue delay', value: analysis.queueMs ?? 0, display: duration(analysis.queueMs ?? 0) },
    { label: 'Other (replay, unrecorded)', value: analysis.otherMs, display: duration(analysis.otherMs) }]
  return (
    <div className="grid grid-cols-1 gap-6" data-testid="bottlenecks">
      {analysis.provisional && <p className="text-sm text-muted-foreground" data-testid="analysis-provisional">The run is not finished, so these figures are provisional and will change.</p>}
      <KpiStrip label="Where the time went">
        <Kpi label="Elapsed" value={duration(analysis.elapsedMs)} foot="Created to now or to the end" />
        <Kpi label="Active" value={duration(analysis.activeMs)} foot="Sum of step attempts" />
        <Kpi label="Retry back-off" value={duration(analysis.backoffMs)} foot="Between attempts of a step" />
        <Kpi label="Typical for this version" value={analysis.baselineP50Ms == null ? '—' : duration(analysis.baselineP50Ms)} foot={analysis.baselineRuns ? `median of ${analysis.baselineRuns} completed runs` : 'no completed run to compare'} />
      </KpiStrip>
      <div className="grid grid-cols-1 gap-6 lg:grid-cols-2">
        <Card><CardHeader><CardTitle className="text-base">Delays, longest first</CardTitle></CardHeader><CardContent>
          {delays.length === 0 ? <p className="text-sm text-muted-foreground">No delay recorded.</p> : <ol className="grid gap-2" data-testid="delays">{delays.map((d, i) => (
            <li key={`${d.recordId}-${d.from}`} className="grid grid-cols-[1.5rem_1fr_auto_auto] items-center gap-2 text-sm">
              <span className="text-muted-foreground tabular-nums">{i + 1}.</span>
              <span className="min-w-0 truncate">{d.label} <span className="text-xs text-muted-foreground">{d.kind === 'backoff' ? 'retry back-off' : 'attempt'}</span></span>
              <span className="font-medium tabular-nums">{duration(d.ms)}</span>
              <Button size="sm" variant="ghost" onClick={() => onShow(d.recordId)}>Show</Button></li>))}</ol>}
          <p className="mt-4 text-xs text-muted-foreground">Each figure is the time between two stored timestamps. Active is the length of an attempt; back-off is the gap before the next attempt of the same step; other is the rest.</p>
        </CardContent></Card>
        <Card><CardHeader><CardTitle className="text-base">Time by cause</CardTitle></CardHeader><CardContent className="grid gap-5">
          <BarList items={parts} color="text-chart-4" empty="No time recorded." />
          <div className="grid gap-2"><p className="text-xs font-medium text-muted-foreground">Intentional waits (not delays)</p>
            <BarList items={waits} color="text-chart-1" empty="No waits." />
            {waitList.length > 0 && <ul className="text-xs text-muted-foreground">{waitList.map((w) => <li key={w.recordId}>{w.label}: {duration(w.ms)} <Button size="sm" variant="link" className="h-auto p-0 text-xs" onClick={() => onShow(w.recordId)}>show</Button></li>)}</ul>}</div>
        </CardContent></Card>
      </div>
      {analysis.criticalPath?.length > 0 && <Card><CardHeader><CardTitle className="text-base">Critical path, latest first</CardTitle></CardHeader><CardContent>
        <ol className="grid gap-2" data-testid="critical-path">{analysis.criticalPath.map((d, i) => (
          <li key={`${d.recordId}-${d.from}-${i}`} className="grid grid-cols-[1.5rem_1fr_auto_auto] items-center gap-2 text-sm">
            <span className="text-muted-foreground tabular-nums">{i + 1}.</span>
            <span className="min-w-0 truncate">{d.label} <span className="text-xs text-muted-foreground">{d.kind}</span></span>
            <span className="font-medium tabular-nums">{duration(d.ms)}</span>
            {d.recordId ? <Button size="sm" variant="ghost" onClick={() => onShow(d.recordId)}>Show</Button> : <span />}</li>))}</ol>
        {analysis.ties?.length > 0 && <p className="mt-4 text-xs text-muted-foreground" data-testid="critical-ties">Branches finished at the same moment at {analysis.ties.join(', ')}; either could be on the path.</p>}
      </CardContent></Card>}
      {analysis.gaps.length > 0 && <Card><CardHeader><CardTitle className="text-base">What the data cannot say</CardTitle></CardHeader><CardContent>
        <ul className="grid gap-2 text-sm" data-testid="gaps">{analysis.gaps.map((g) => <li key={g}><code className="text-xs">{g}</code> <span className="text-muted-foreground">{GAPS[g]}</span></li>)}</ul></CardContent></Card>}
    </div>
  )
}

export default function WorkflowRun(props) {
  return <RunView key={props.run.run.runId} {...props} />
}

// An optional prop can outlive a change of revision or readable queues.
// Keep the reply together with the view that requested it. A late reply to
// an earlier visit must never restore a link that is no longer visible.
function useRunDetail(name, enabled, version, path) {
  const [loaded, setLoaded] = useState(null)
  const current = loaded?.version === version ? loaded : null
  useEffect(() => {
    if (!enabled || current) return
    let active = true, value
    router.reload({
      only: [name],
      onSuccess: page => { value = page.props[name] },
      onCancel: () => { active = false },
      onHttpException: response => {
        if (active && [401, 403, 404].includes(response.status)) window.location.reload()
        return false
      },
      onNetworkError: () => false,
      onFinish: () => { if (active) setLoaded({ version, value }) },
    })
    return () => { active = false }
  }, [name, enabled, version, path, current])
  const retry = enabled && current && current.value === undefined
    ? <span role="alert" className="text-sm">Could not load {name}. <Button size="sm" variant="link" onClick={() => setLoaded(null)}>Try again</Button></span>
    : null
  return [current?.value, retry]
}

function RunView({ base, can, run: head, runClock, step: detail, steps: pageSteps, pattern }) {
  const run = { ...head, ...runClock }
  const r = run.run
  const url = `${base}/workflows/${r.runId}`
  const { url: pageUrl, rescuedProps } = usePage()
  const current = new URL(pageUrl, window.location.href)
  const limit = current.searchParams.get('limit')
  const query = limit ? '?limit=' + encodeURIComponent(limit) : ''
  const opener = useRef(null)
  const back = useRef(null)
  const expired = !!run.detailExpiredAt || r.detailExpired || pageSteps.expired || detail?.expired
  const active = !expired && detail?.step
  // Once retention marks the run, discard any deferred views still held by Inertia.
  const steps = expired ? { expired: true } : pageSteps
  // Every visit that refreshes the run can also see a narrower set of example
  // queues. Refresh the first step page with it unless we hold merged pages.
  const props = !expired && !isClosed(r.state) ? liveRunProps : runProps
  const more = useLoadMore(steps, r, url + query, props)
  const navigation = useMemo(() => ({
    query, opener, only: more.more || expired ? props.filter(name => name !== 'steps') : props,
  }), [query, more.more, expired, props])
  // A poll resets the merged steps. Don't append a cursor page while
  // that reset is in flight, or start a reset while waiting for the page.
  const [polling, setPolling] = useState(false)
  // A selected step can still refresh independently of the paged list.
  const poll = navigation.only.filter(name => name !== 'notice' && (name !== 'step' || active))
  const live = usePoll(poll, more.loading ? 0 : 5, setPolling)
  const command = useCommand()
  const [dialog, setDialog] = useState(null)
  const menuTrigger = useRef(null)
  // The menu can finish closing after the dialog has already closed.
  // Only the dialog should return focus for this interaction.
  const openingDialog = useRef(false)
  const openFromMenu = next => {
    openingDialog.current = true
    setDialog({ ...next, fromMenu: true })
  }
  const returnToMenu = event => {
    if (!menuTrigger.current) return
    event.preventDefault()
    menuTrigger.current.focus({ preventScroll: true })
  }
  const revoked = !!dialog && !can[dialog.ability]
  useEffect(() => {
    if (revoked) setDialog(null)
  }, [revoked])
  const canLoadInput = dialog?.action === 'edit-and-rerun' && !expired && can.wfRevealPayload
  const [tab, setTab] = useState('map')
  const [view, setView] = useState('bars')
  const [selected, setSelected] = useState(null)
  const allowed = (a, ability) => run.allowedActions.includes(a) && can[ability]
  const items = steps.items ?? []
  const incomplete = !!steps.next || more.refreshing || items.length !== run.steps
  // A deep link may select a record outside the loaded cursor pages.
  // Show it on the map using only the dependencies recorded on that step.
  const mapItems = useMemo(() => active && !items.some(s => s.stepId === active.stepId)
    ? [...items, active] : items, [items, active])
  const running = useMemo(() => expired ? [] : liveSteps(head, items), [expired, head, items])
  // The head covers the whole run. Keep its failure visible before the
  // cursor reaches it and while stale pages are being replaced.
  const first = !expired && run.firstFailedStep
  const failed = more.refreshing ? [] : items.filter(s => s.state === 'failed' && s.stepId !== first?.stepId)
  if (first) failed.unshift(first)
  // A skeleton can be drawn inside another page during a slow visit.
  // Asking that page for an optional run prop would return 403.
  const skeleton = useSkeleton()
  const previous = useRef({ generation: r.generation, detail })
  const stepRoute = /\/steps\/[^/]+$/.test(current.pathname)
  useEffect(() => {
    if (skeleton) return
    const changed = previous.current.generation !== r.generation
    const closed = previous.current.detail && !detail
    previous.current = { generation: r.generation, detail }
    // A partial visit can leave cursor pages and deferred views from a
    // different generation. Commands already redirect to a full page and
    // a refused cursor is handled by useLoadMore.
    if (!more.loading && ((changed && !command.state) || (stepRoute && !detail))) {
      router.get(detail ? firstPage(current.href) : url + query, {}, { replace: true, preserveScroll: true })
    } else if (closed) {
      const target = opener.current?.isConnected ? opener.current : document.querySelector('[data-testid="tabs"] [aria-selected="true"]')
      target?.focus({ preventScroll: true })
      target?.scrollIntoView({ block: 'nearest' })
      opener.current = null
    }
  }, [skeleton, r.generation, detail, stepRoute, current.href, url, query, more.loading, command.state])
  const [details, setDetails] = useState(false)
  const [showAudit, setShowAudit] = useState(false)
  const version = `${r.generation}:${r.revision}:${head.readScope}`
  const readable = !skeleton && !expired
  const [pageHistory, retryHistory] = useRunDetail('history', readable && (tab === 'history' || details), version, current.pathname)
  const [pageAnalysis, retryAnalysis] = useRunDetail('analysis', readable && (tab === 'waterfall' || tab === 'bottlenecks'), version, current.pathname)
  const [audit, retryAudit] = useRunDetail('audit', !skeleton && details && can.audit && showAudit, `${version}:${can.audit}`, current.pathname)
  const history = expired ? { expired: true } : pageHistory
  const analysis = expired ? { expired: true } : pageAnalysis
  // Opening or closing a step cancels requests to the old path. Resume only
  // reads still missing on the new one. Inertia loads pattern on first entry.
  const lastPath = useRef(current.pathname)
  const missedPattern = pattern === undefined && !rescuedProps?.includes('pattern')
  useEffect(() => {
    const moved = lastPath.current !== current.pathname
    lastPath.current = current.pathname
    if (moved && missedPattern && !skeleton && !expired) router.reload({ only: ['pattern'] })
  }, [skeleton, expired, current.pathname, missedPattern])
  const now = Date.now()
  const show = (id) => { setSelected(id); setTab('waterfall') }
  const reveal = (target, title, error = false) => openFromMenu({ ability: error ? 'wfRevealError' : 'wfRevealPayload', reveal: { target, title, error } })
  const buttons = [['pause', IconPlayerPause, 'wfPause'], ['resume', IconPlayerPlay, 'wfResume'], ['wake', IconClockPlay, 'wfWake'], ['cancel', IconBan, 'wfCancel'],
    ['edit-and-rerun', IconRefresh, 'wfEditAndRerun'], ['compensate', IconSettingsAutomation, 'wfCompensate']]
  const labels = { pause: 'Pause', resume: run.stopBefore && !r.paused ? 'Remove stop' : 'Resume', wake: 'Wake', cancel: 'Cancel', 'edit-and-rerun': 'Edit and rerun', compensate: 'Compensate' }
  const signal = can.wfSignal && !r.paused && run.openWaits.find(isEventWait)
  const canSignal = !!signal
  const canWake = allowed('wake', 'wfWake')
  const stop = useCallback(stopBefore => setDialog({ action: 'pause', ability: 'wfPause', stopBefore }), [])
  const waitAction = useCallback((w) => {
    if (canSignal && isEventWait(w)) return { label: 'Send signal', open: () => setDialog({ action: 'signal', ability: 'wfSignal', waitId: w.waitId }) }
    if (w.kind === 'sleep' && canWake) return { label: 'Wake', open: () => setDialog({ action: 'wake', ability: 'wfWake', waitId: w.waitId }) }
  }, [canSignal, canWake])
  const actions = buttons.filter(([a, , ability]) => allowed(a, ability))
  const needsReview = r.state === 'needs_attention' && failed.length > 0
  const primary = signal || needsReview ? null : actions.find(([a]) => a === 'resume' || a === 'pause')
  const rest = actions.filter(item => item !== primary)
  const showMenu = rest.length > 0 || (!expired && (can.wfRevealPayload || (can.wfRevealError && run.hasError)))
  return (
    <StepNavigation value={navigation}>
    <Layout live={live}
      heading={<span className="flex min-w-0 items-center gap-3">
        <span data-testid="run-name" className="truncate">{r.name}</span>
        <span className="sr-only whitespace-pre">, </span>
        <span data-testid="run-state"><StateBadge state={r.state} key={r.state} className="animate-page-in" /></span>
        {r.paused && <><span className="sr-only whitespace-pre">, </span><StateBadge state="paused" /></>}
      </span>}
      description={<span role="status" className="wrap-anywhere" data-testid="next">{nextLine(run, now, running)}</span>}
      actions={<>
        {signal && <Button size="sm" data-testid="send-signal" onClick={() => setDialog({ action: 'signal', ability: 'wfSignal', waitId: signal.waitId })}><IconSend />Send signal</Button>}
        {primary && <Button size="sm" data-testid={`action-${primary[0]}`} onClick={() => setDialog({ action: primary[0], ability: primary[2] })}>{labels[primary[0]]}</Button>}
        {showMenu && <DropdownMenu><DropdownMenuTrigger asChild><Button size="sm" variant="outline" ref={menuTrigger} data-testid="run-actions">More <IconChevronDown /></Button></DropdownMenuTrigger>
          <DropdownMenuContent align="end" onCloseAutoFocus={event => {
            if (openingDialog.current) event.preventDefault()
            openingDialog.current = false
          }}>
            {rest.map(([a, Icon, ability]) => <DropdownMenuItem key={a} data-testid={`action-${a}`} onSelect={() => openFromMenu({ action: a, ability })}><Icon />{labels[a]}</DropdownMenuItem>)}
            {can.wfRevealPayload && !expired && <DropdownMenuItem data-testid="reveal-input" onSelect={() => reveal('input', 'Input')}><IconEye />Input</DropdownMenuItem>}
            {can.wfRevealPayload && !expired && run.hasResult && <DropdownMenuItem data-testid="reveal-result" onSelect={() => reveal('result', 'Result')}><IconEye />Result</DropdownMenuItem>}
            {can.wfRevealError && !expired && run.hasError && <DropdownMenuItem data-testid="reveal-run-error" onSelect={() => reveal('error', 'Error', true)}><IconEye />Error</DropdownMenuItem>}
          </DropdownMenuContent></DropdownMenu>}
      </>}>
      <CommandBar command={command} />
      {!expired && run.stopTargetAtClose && <p role="status" data-testid="step-stop-ended" className="rounded-lg border bg-card p-3 text-sm wrap-anywhere">
        The run ended with a recorded <strong>{run.stopTargetAtClose}</strong> step despite the stop request. Check the step result before retrying.
      </p>}
      {run.stopBefore && <p role="status" data-testid="step-stop" className="rounded-lg border bg-card p-3 text-sm wrap-anywhere">
        {run.stopTargetStarted
          ? `${run.stopBefore} may already have started. ${r.paused ? 'Stopped before the next step.' : 'The stop applies to the next step, if there is one.'}`
          : r.paused ? `Stopped before ${run.stopBefore}. Resume to continue.` : `Stop requested before ${run.stopBefore}. The run has not paused yet.`}
      </p>}
      {expired && <p className="flex items-center gap-2 rounded-lg border border-warning/40 bg-warning/5 p-3 text-sm" data-testid="detail-expired"><IconAlertTriangle className="size-4 text-warning" />
        The detail of this run expired {time(run.detailExpiredAt)}: its steps, history and values are gone. Its identity, state and times remain.</p>}

      {needsReview && <Card className="border-chocolate-500/40" data-testid="failed-steps"><CardHeader><CardTitle className="text-base">Failed steps</CardTitle></CardHeader>
        <CardContent><ul className="grid gap-2">{failed.map((s) => <li key={s.stepId} className="flex flex-wrap items-center justify-between gap-2 text-sm">
          <span className="min-w-0 wrap-anywhere"><b className="font-medium">{stepLabel(s)}</b> <code className="text-xs">{s.errorCode}</code> <span className="text-xs text-muted-foreground">after {s.attempts} {s.attempts === 1 ? 'attempt' : 'attempts'}</span></span>
          <Button asChild size="sm"><StepLink href={`${url}/steps/${encodeURIComponent(s.stepId)}`} data-testid="failed-step-link" aria-label={`Review step ${stepLabel(s)}`}>Review step</StepLink></Button></li>)}</ul></CardContent></Card>}
      {expired && detail && <StepLink href={url} data-testid="back-to-run" className="w-fit text-sm underline">Back to run</StepLink>}
      <div className={`grid min-w-0 grid-cols-1 items-start gap-4 ${active ? 'xl:grid-cols-[minmax(0,1fr)_26rem]' : ''}`}
        onKeyDown={event => {
          // Ignore React portal events and leave Escape to open editors.
          // An unrelated hover tooltip can also consume Escape at document
          // capture, even when focus is on the panel's own Back link.
          if (event.key !== 'Escape' || !event.currentTarget.contains(event.target) || !back.current) return
          if (event.defaultPrevented && event.target !== back.current) return
          event.preventDefault()
          back.current.click()
        }}>
          {active && <StepPanel back={back} key={r.generation + ':' + active.stepId} url={url} run={run} can={can} detail={detail} command={command} />}
          <Tabs className="min-w-0" value={tab} onValueChange={setTab}>
            <TabsList data-testid="tabs" className="[&>button]:scroll-mt-20 h-auto max-w-full flex-wrap justify-start [&>button]:h-9"><TabsTrigger value="map"><IconSitemap />Map</TabsTrigger><TabsTrigger value="overview"><IconListDetails />Steps</TabsTrigger><TabsTrigger value="waterfall"><IconTimeline />Waterfall</TabsTrigger>
              <TabsTrigger value="bottlenecks"><IconHourglass />Bottlenecks</TabsTrigger><TabsTrigger value="history"><IconUserBolt />History</TabsTrigger></TabsList>
            <TabsContent value="map">
              {!expired && <ProcessMap run={head} items={mapItems} selected={active?.stepId} url={url} more={incomplete} waitAction={waitAction} />}
              {!expired && !incomplete && !isClosed(r.state) && !rescuedProps?.includes('pattern') && <ExpectedSteps pattern={pattern} items={items} running={running}
                stopBefore={run.stopBefore} onStop={allowed('pause', 'wfPause') ? stop : undefined} />}
              {steps.next && !expired && <Button variant="link" onClick={more.load} disabled={more.loading || polling}>Load more steps</Button>}
            </TabsContent>
            <TabsContent value="overview">
              {steps.expired ? <p className="p-6 text-sm text-muted-foreground">Steps are no longer kept for this run.</p> : <TableCard empty={items.length === 0 && (isClosed(r.state) ? 'No steps were recorded.' : 'No steps yet: they appear as the handler runs.')}
                pager={steps.next && <div className="flex justify-center border-t pt-3"><Button variant="outline" size="sm" data-testid="load-more" onClick={more.load} disabled={more.loading || polling}>
                  {more.loading ? <IconLoader2 className="animate-spin" /> : <IconChevronDown />}Load more steps</Button></div>}>
                {items.length > 0 && <StepTable run={run} steps={items} selected={active?.stepId} />}</TableCard>}
            </TabsContent>
            <TabsContent value="waterfall">
              <Card><CardHeader className="flex flex-wrap justify-between"><CardTitle className="text-base">Waterfall</CardTitle>
                <CardAction><div className="flex flex-wrap gap-1" role="group" aria-label="View">{[['bars', IconTimeline, 'Bars'], ['graph', IconSitemap, 'Graph'], ['table', IconTable, 'Table']].map(([k, Icon, label]) => (
                  <Button key={k} size="sm" variant={view === k ? 'secondary' : 'ghost'} aria-pressed={view === k} data-testid={`view-${k}`} onClick={() => setView(k)}><Icon />{label}</Button>))}</div></CardAction></CardHeader>
                <CardContent className="grid grid-cols-1 gap-4">
                  {retryAnalysis}
                  {steps.expired ? <p className="text-sm text-muted-foreground">Steps are no longer kept for this run.</p>
                    : view === 'bars' ? <Waterfall run={run} steps={items} analysis={analysis?.delays ? analysis : null} selected={active?.stepId ?? selected} />
                      : view === 'graph' ? <StepGraph run={run} steps={items} selected={active?.stepId ?? selected} /> : <StepTable run={run} steps={items} selected={active?.stepId} />}
                  {steps.next && <p className="text-xs text-muted-foreground">Showing the first {items.length} steps. <Button variant="link" className="h-auto p-0 text-xs" onClick={more.load} disabled={more.loading || polling}>Load more</Button></p>}
                  {view === 'graph' && <p className="text-xs text-muted-foreground">Each step sits one column after the latest step whose result the handler had when it called it (recorded, never guessed from timing); a dependency through a wait or child is followed to the steps before it. Keyed steps with the same dependencies ran as one fan-out and share a box. A run without recorded dependencies shows the order the handler reached its steps.</p>}
                </CardContent></Card>
            </TabsContent>
            <TabsContent value="bottlenecks">{retryAnalysis ?? <Bottlenecks analysis={analysis} onShow={show} />}</TabsContent>
            <TabsContent value="history">
              <TableCard empty={history?.expired ? 'Operator history is no longer kept for this run.' : (history?.items ?? []).length === 0 && (history === undefined ? retryHistory ?? 'Loading…' : 'No operator commands on this run.')}>
                {(history?.items ?? []).length > 0 && <Table data-testid="history"><TableHeader><TableRow className="hover:bg-transparent"><TableHead>When</TableHead><TableHead>Command</TableHead><TableHead>By</TableHead><TableHead>Effect</TableHead><TableHead>Revision</TableHead><TableHead>New run</TableHead></TableRow></TableHeader>
                  <TableBody>{history.items.map((h) => <TableRow key={h.commandId} data-testid="history-row"><TableCell className="whitespace-nowrap text-muted-foreground">{time(h.occurredAt)}</TableCell><TableCell>{h.operation.replace(/^Workflow/, '')}</TableCell>
                    <TableCell>{h.actorDisplay ?? h.actorSubject}</TableCell><TableCell>{h.effect?.replaceAll('_', ' ') ?? '—'}</TableCell><TableCell className="tabular-nums">{h.expectedRevision} → {h.resultingRevision}</TableCell>
                    <TableCell>{h.newRunId ? <NameLink href={`${base}/workflows/${h.newRunId}`}>open</NameLink> : '—'}</TableCell></TableRow>)}</TableBody></Table>}</TableCard>
            </TabsContent>
          </Tabs>
      </div>
      <details className="grid gap-4 border-t pt-4" onToggle={event => setDetails(event.currentTarget.open)}>
        <summary data-testid="run-details" className="cursor-pointer font-medium">Run details</summary>
        <Copyable value={r.runId} label="Copy run ID"><code className="text-xs">{r.runId}</code></Copyable>
      <div className="grid grid-cols-1 items-start gap-6 xl:grid-cols-[minmax(0,1fr)_24rem]">
        <div className="grid min-w-0 grid-cols-1 gap-6">
          <Card><CardContent><dl className="grid grid-cols-1 gap-5 sm:grid-cols-2 lg:grid-cols-4">
            <Field label="Business ID"><Copyable value={run.businessId} label="Copy business ID"><span data-testid="business-id">{run.businessId}</span></Copyable></Field>
            <Field label="Version" testId="run-version">{r.version}</Field>
            <Field label="Queue"><span data-testid="run-queue">{r.queue}</span></Field>
            <Field label="State">{r.state}</Field>
            <Field label="Generation / revision"><span className="tabular-nums"><span data-testid="generation">{r.generation}</span> / <span data-testid="revision">{r.revision}</span></span></Field>
            <Field label="Elapsed / active"><span className="tabular-nums">{duration(run.elapsedMs)} / {duration(run.activeMs)}</span></Field>
            <Field label="Steps">{run.steps}{run.failedSteps > 0 && <span className="text-destructive"> ({run.failedSteps} failed)</span>}</Field>
            <Field label="Deadline">{run.deadlineAt ? time(run.deadlineAt) : '—'}</Field>
            <Field label="Created">{time(r.createdAt)}</Field>
            <Field label="Last progress">{time(r.updatedAt)}</Field>
            <Field label="Ended">{r.completedAt ? time(r.completedAt) : '—'}</Field>
            <Field label="Cleanup / compensation">{r.cleanupState ?? '—'} / {r.compensationState ?? '—'}</Field>
            {Object.keys(run.attributes).length > 0 && <Field label="Attributes"><span className="flex flex-wrap gap-1">{Object.entries(run.attributes).map(([k, v]) => <Badge key={k} variant="outline">{k}={v}</Badge>)}</span></Field>}
          </dl></CardContent></Card>
          {(run.openWaits.length > 0) && <Card data-testid="waits"><CardHeader><CardTitle className="flex items-center gap-2 text-base"><IconHourglass className="size-4 text-muted-foreground" aria-hidden />Open waits</CardTitle></CardHeader>
            <CardContent><ul className="grid gap-2">{run.openWaits.map((w) => {
              const late = w.kind === 'sleep' && w.dueAt && Date.parse(w.dueAt) < now - 5000
              return <li key={w.waitId} data-testid="wait" className="flex flex-wrap items-center justify-between gap-2 rounded-lg border p-2.5 text-sm">
                <span className="grid gap-0.5"><span><b className="font-medium">{WAIT_LABEL[w.kind] ?? w.kind}</b>{w.eventName && <> · contract <code className="text-xs">{w.eventName}</code></>}
                  {w.members != null && <span className="text-muted-foreground" data-testid="wait-members"> · {w.received} of {w.members} received{w.kind === 'any' ? ' (one is enough)' : ''}</span>}</span>
                  <span className="text-xs text-muted-foreground">since {time(w.createdAt)}{w.dueAt ? ` · ${w.kind === 'sleep' ? 'due' : 'deadline'} ${time(w.dueAt)}` : ' · no deadline'}{late && <> · <StateBadge state="overdue" /></>}</span></span>
                {can.wfSignal && isEventWait(w) && !r.paused && w !== signal && <Button size="sm" variant="outline" data-testid="send-other-signal" onClick={() => setDialog({ action: 'signal', ability: 'wfSignal', waitId: w.waitId })}><IconSend />Send signal</Button>}
              </li>
            })}</ul>
</CardContent></Card>}

        </div>
        <div className="grid min-w-0 grid-cols-1 gap-6 xl:sticky xl:top-20">
          <Card><CardHeader><CardTitle>Timeline</CardTitle></CardHeader><CardContent>{tab !== 'history' && retryHistory}<Timeline key={r.runId} steps={timeline(run, items, history)} /></CardContent></Card>
          <Card data-testid="lineage"><CardHeader><CardTitle className="text-base">Related runs</CardTitle></CardHeader><CardContent>
            <ul className="grid gap-1.5 text-sm">{[['Parent', run.lineage.parentRunId], ['Previous in chain', run.lineage.predecessorRunId], ['Continued as', run.lineage.successorRunId], ['Source', run.lineage.sourceRunId]]
              .filter(([, id]) => id).map(([label, id]) => <li key={label} className="flex justify-between gap-2"><span className="text-muted-foreground">{label}{label === 'Source' && run.lineage.sourceKind ? ` (${run.lineage.sourceKind})` : ''}</span><NameLink href={`${base}/workflows/${id}`}>open</NameLink></li>)}
              {!run.lineage.parentRunId && !run.lineage.predecessorRunId && !run.lineage.successorRunId && !run.lineage.sourceRunId && <li className="text-muted-foreground">None you can see.</li>}</ul>
            {run.lineage.chainDepth > 0 && <p className="mt-2 text-xs text-muted-foreground">Chain depth {run.lineage.chainDepth}</p>}</CardContent></Card>
          {can.audit && <Card><CardHeader><CardTitle>Audit</CardTitle>
            {!audit && !retryAudit && <CardAction><Button size="sm" variant="outline" data-testid="load-audit" disabled={showAudit} onClick={() => setShowAudit(true)}>{showAudit ? 'Loading…' : 'Show audit'}</Button></CardAction>}</CardHeader>
            {retryAudit && <CardContent>{retryAudit}</CardContent>}
            {audit && <CardContent><ol data-testid="audit" className="grid animate-page-in gap-3">{(audit.items ?? []).map((e) => (
              <li key={e.auditId} className="grid gap-0.5 rounded-lg border p-3 text-sm"><span><span className="font-medium">{e.operation}</span> by {e.actorDisplay ?? e.actorSubject}</span>
<span className="text-xs text-muted-foreground">{time(e.occurredAt)}</span></li>))}
              {(audit.items ?? []).length === 0 && <li className="text-sm text-muted-foreground">No audit rows for this run.</li>}</ol></CardContent>}</Card>}
        </div>
      </div>
      </details>
      {/* Discard the editor and any pending reveal when the source input becomes unavailable. */}
      {!revoked && dialog?.action && <ActionDialog key={canLoadInput} canLoadInput={canLoadInput}
        onCloseAutoFocus={dialog.fromMenu ? returnToMenu : undefined}
        action={dialog.action} stopBefore={dialog.stopBefore} run={run} waitId={dialog.waitId} command={command} onClose={() => setDialog(null)} />}
      {!expired && !revoked && dialog?.reveal && <RevealDialog onCloseAutoFocus={returnToMenu} reveal={dialog.reveal} run={run} onClose={() => setDialog(null)} />}
    </Layout>
    </StepNavigation>
  )
}
