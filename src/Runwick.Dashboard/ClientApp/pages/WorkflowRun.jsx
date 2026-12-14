import { Link, router, usePage } from '@inertiajs/react'
import {
  IconAlertTriangle, IconBan, IconCheck, IconChevronDown, IconCircleDashed, IconClockPlay, IconEye, IconGitFork, IconHourglass, IconListDetails, IconLoader2, IconPlayerPause,
  IconPlayerPlay, IconRefresh, IconSend, IconSettingsAutomation, IconSitemap, IconTable, IconTimeline, IconUserBolt,
} from '@tabler/icons-react'
import { useEffect, useState } from 'react'
import { BarList } from '../components/charts'
import { Kpi, KpiStrip } from '../components/kpis'
import { duration, relative, Timeline } from '../components/timeline'
import { Badge } from '../components/ui/badge'
import { Button } from '../components/ui/button'
import { Card, CardAction, CardContent, CardHeader, CardTitle } from '../components/ui/card'
import { Tabs, TabsContent, TabsList, TabsTrigger } from '../components/ui/tabs'
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '../components/ui/table'
import { ActionDialog, isClosed, isEventWait, RevealDialog, StepGraph, StepTable, WAIT_LABEL, Waterfall } from '../components/workflow'
import { CommandBar, Copyable, Layout, NameLink, StateBadge, TableCard, time, useCommand, usePoll, useSkeleton } from '../lib'

const Field = ({ label, children, testId }) => <div className="grid min-w-0 grid-cols-1 gap-1"><dt className="text-xs text-muted-foreground">{label}</dt><dd data-testid={testId} className="min-w-0 text-sm break-words">{children ?? '—'}</dd></div>

const GAPS = {
  activation_latency_not_recorded: 'The time between a signal or timer and the body starting again (queueing, claiming and replay) is not recorded, so it appears as “other”.',
  inherited_steps_timed_in_source_generation: 'Steps inherited from an earlier generation were timed when they first ran, not in this generation.',
  overlapping_intervals: 'Parallel steps and waits overlap, so the parts add up to more than the elapsed time.',
}

/** What the run is doing now, in the words an operator needs: waiting for input, paused, due, queued, running or stuck. */
function nextLine(run, now) {
  const r = run.run
  const waits = run.openWaits
  if (r.state === 'needs_attention') return `Needs an operator${r.attentionCode ? `: ${r.attentionCode}` : ''}. Open the failing step to retry it, supply its result or rerun.`
  if (r.state === 'waiting') {
    const sleep = waits.find((w) => w.kind === 'sleep' && w.dueAt)
    const late = sleep && Date.parse(sleep.dueAt) < now - 5000
    const base = late ? `A wake is overdue since ${time(sleep.dueAt)}; no worker or scheduler has resumed it.`
      : sleep ? `Sleeping until ${time(sleep.dueAt)}, which is expected.`
        : waits.length > 0 ? `Waiting for input: ${waits.map((w) => w.eventName ?? w.kind).join(', ')}.` : 'Waiting.'
    return r.paused ? `${base} The run is paused, so anything that arrives is kept until it is resumed.` : base
  }
  if (r.state === 'ready') return r.paused ? 'Ready to run, but paused.' : 'Queued for a worker slot. If it stays here, check that a live worker can run this version (Definitions).'
  if (r.state === 'running') return 'A worker is running the body now.'
  if (r.abandonReason) return `Stopping: ${r.abandonReason.replaceAll('_', ' ')}.`
  return `Ended as ${r.state.replaceAll('_', ' ')}.`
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

function useLoadMore(steps, generation) {
  const { url, props: { notice } } = usePage()
  const skeleton = useSkeleton()
  const [state, setState] = useState({ url, more: false, loading: false })
  useEffect(() => setState({ url, more: false, loading: false }), [url])
  // A direct visit already has page one. Remove the rejected cursor from
  // the current history entry so later polls and Load more use that page.
  useEffect(() => {
    if (!skeleton && !state.loading && notice === 'invalid_cursor' && new URL(url, window.location.href).searchParams.has('cursor')) {
      router.replace({ url: firstPage(url), preserveState: true, preserveScroll: true })
    }
  }, [url, notice, skeleton, state.loading])
  const load = () => {
    setState((x) => ({ ...x, loading: true }))
    let moved = false
    // A cursor belongs to one generation: after a rerun the server refuses it and answers no rows (notice invalid_cursor), so nothing
    // of the new generation is appended to the old list; the list and the run are then read again together and replace what is shown.
    // The run and steps are separate reads: a rerun between them shows in either signal.
    router.reload({ only: ['steps', 'run', 'notice'], data: { cursor: steps.next }, preserveUrl: true, preserveScroll: true,
      onSuccess: (page) => {
        moved = page.props.run?.run?.generation !== generation || page.props.notice === 'invalid_cursor'
        if (moved) router.get(firstPage(url), {}, { only: ['steps', 'run', 'notice'], reset: ['steps'], replace: true, preserveScroll: true })
      },
      onFinish: () => setState((x) => ({ ...x, more: !moved, loading: false })) })
  }
  return { more: state.url === url && state.more, loading: state.loading, load }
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

export default function WorkflowRun({ base, can, run, steps: pageSteps, analysis: pageAnalysis, history: pageHistory, audit }) {
  const r = run.run
  const expired = !!run.detailExpiredAt || r.detailExpired || pageSteps.expired
  // Polls replace only the head and steps. Once retention marks the run,
  // discard the deferred views even if Inertia still has their old props.
  const steps = expired ? { expired: true } : pageSteps
  const analysis = expired ? { expired: true } : pageAnalysis
  const history = expired ? { expired: true } : pageHistory
  const more = useLoadMore(steps, r.generation)
  // A poll resets the merged steps. Don't append a cursor page while
  // that reset is in flight, or start a reset while waiting for the page.
  const [polling, setPolling] = useState(false)
  const live = usePoll(['run', 'steps'], more.more || more.loading ? 0 : 5, setPolling)
  const command = useCommand()
  const [dialog, setDialog] = useState(null)
  const canLoadInput = dialog?.action === 'edit-and-rerun' && !expired && can.wfRevealPayload
  const [tab, setTab] = useState('overview')
  const [view, setView] = useState('bars')
  const [selected, setSelected] = useState(null)
  const url = `${base}/workflows/${r.runId}`
  const allowed = (a, ability) => run.allowedActions.includes(a) && can[ability]
  const items = steps.items ?? []
  const failed = items.filter((s) => s.state === 'failed')
  // The timeline wants the operator history; it is read once, then kept (a poll does not reload it).
  // Not from a skeleton: drawn inside another page during a slow visit, a reload would ask that page for a prop it does not have (403).
  const skeleton = useSkeleton()
  useEffect(() => { if (!skeleton && history === undefined && !expired) router.reload({ only: ['history'], preserveScroll: true, preserveState: true }) }, [skeleton, history, expired, r.runId])
  useEffect(() => { if (!skeleton && tab !== 'overview' && tab !== 'history' && analysis === undefined && !expired) router.reload({ only: ['analysis'], preserveScroll: true, preserveState: true }) }, [skeleton, tab, analysis, expired])
  const now = Date.now()
  const show = (id) => { setSelected(id); setTab('waterfall') }
  const reveal = (target, title, error = false) => setDialog({ reveal: { target, title, error } })
  const buttons = [['pause', IconPlayerPause, 'wfPause'], ['resume', IconPlayerPlay, 'wfResume'], ['wake', IconClockPlay, 'wfWake'], ['cancel', IconBan, 'wfCancel'],
    ['edit-and-rerun', IconRefresh, 'wfEditAndRerun'], ['compensate', IconSettingsAutomation, 'wfCompensate']]
  const labels = { pause: 'Pause', resume: 'Resume', wake: 'Wake', cancel: 'Cancel', 'edit-and-rerun': 'Edit and rerun', compensate: 'Compensate' }
  return (
    <Layout live={live}
      heading={<span className="flex min-w-0 items-center gap-3"><span data-testid="run-name" className="truncate">{r.name}</span><StateBadge state={r.state} key={r.state} className="animate-page-in" />{r.paused && <StateBadge state="paused" />}</span>}
      description={<Copyable value={r.runId} label="Copy run ID"><code className="text-xs">{r.runId}</code></Copyable>}
      actions={<>
        {buttons.filter(([a, , ability]) => allowed(a, ability)).map(([a, Icon]) => (
          <Button key={a} size="sm" variant="outline" data-testid={`action-${a}`} onClick={() => setDialog({ action: a })}><Icon />{labels[a]}</Button>))}
        {can.wfRevealPayload && !expired && <Button size="sm" variant="secondary" data-testid="reveal-input" onClick={() => reveal('input', 'Input')}><IconEye />Input</Button>}
        {can.wfRevealPayload && !expired && run.hasResult && <Button size="sm" variant="secondary" data-testid="reveal-result" onClick={() => reveal('result', 'Result')}><IconEye />Result</Button>}
        {can.wfRevealError && !expired && run.hasError && <Button size="sm" variant="secondary" data-testid="reveal-run-error" onClick={() => reveal('error', 'Error', true)}><IconEye />Error</Button>}
      </>}>
      <CommandBar command={command} />
      {expired && <p className="flex items-center gap-2 rounded-lg border border-warning/40 bg-warning/5 p-3 text-sm" data-testid="detail-expired"><IconAlertTriangle className="size-4 text-warning" />
        The detail of this run expired {time(run.detailExpiredAt)}: its steps, history and values are gone. Its identity, state and times remain.</p>}
      <p data-testid="next" className="rounded-lg border bg-card p-3 text-sm">{nextLine(run, now)}</p>
      {r.state === 'needs_attention' && failed.length > 0 && <Card className="border-chocolate-500/40" data-testid="failed-steps"><CardHeader><CardTitle className="text-base">Failed steps</CardTitle></CardHeader>
        <CardContent><ul className="grid gap-2">{failed.map((s) => <li key={s.stepId} className="flex flex-wrap items-center justify-between gap-2 text-sm">
          <span><b className="font-medium">{s.name}</b> <code className="text-xs">{s.errorCode}</code> <span className="text-xs text-muted-foreground">after {s.attempts} attempts</span></span>
          <Button asChild size="sm" variant="outline"><Link href={`${url}/steps/${encodeURIComponent(s.stepId)}`} data-testid="failed-step-link">Choose a way forward</Link></Button></li>)}</ul></CardContent></Card>}
      <div className="grid grid-cols-1 items-start gap-6 xl:grid-cols-[minmax(0,1fr)_24rem]">
        <div className="grid min-w-0 grid-cols-1 gap-6">
          <Card><CardContent><dl className="grid grid-cols-1 gap-5 sm:grid-cols-2 lg:grid-cols-4">
            <Field label="Business ID"><Copyable value={run.businessId} label="Copy business ID"><span data-testid="business-id">{run.businessId}</span></Copyable></Field>
            <Field label="Version" testId="run-version">{r.version}</Field>
            <Field label="Queue"><span data-testid="run-queue">{r.queue}</span></Field>
            <Field label="State"><span data-testid="run-state">{r.state}</span></Field>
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
                {can.wfSignal && isEventWait(w) && !r.paused && <Button size="sm" variant="outline" data-testid="send-signal" onClick={() => setDialog({ action: 'signal', waitId: w.waitId })}><IconSend />Send signal</Button>}
              </li>
            })}</ul>
</CardContent></Card>}
          <Tabs value={tab} onValueChange={setTab}>
            <TabsList data-testid="tabs" className="max-w-full justify-start overflow-x-auto"><TabsTrigger value="overview"><IconListDetails />Steps</TabsTrigger><TabsTrigger value="waterfall"><IconTimeline />Waterfall</TabsTrigger>
              <TabsTrigger value="bottlenecks"><IconHourglass />Bottlenecks</TabsTrigger><TabsTrigger value="history"><IconUserBolt />History</TabsTrigger></TabsList>
            <TabsContent value="overview">
              {steps.expired ? <p className="p-6 text-sm text-muted-foreground">Steps are no longer kept for this run.</p> : <TableCard empty={items.length === 0 && (isClosed(r.state) ? 'No steps were recorded.' : 'No steps yet: they appear as the handler runs.')}
                pager={steps.next && <div className="flex justify-center border-t pt-3"><Button variant="outline" size="sm" data-testid="load-more" onClick={more.load} disabled={more.loading || polling}>
                  {more.loading ? <IconLoader2 className="animate-spin" /> : <IconChevronDown />}Load more steps</Button></div>}>
                {items.length > 0 && <StepTable run={run} steps={items} />}</TableCard>}
            </TabsContent>
            <TabsContent value="waterfall">
              <Card><CardHeader className="flex flex-wrap justify-between"><CardTitle className="text-base">Waterfall</CardTitle>
                <CardAction><div className="flex flex-wrap gap-1" role="group" aria-label="View">{[['bars', IconTimeline, 'Bars'], ['graph', IconSitemap, 'Graph'], ['table', IconTable, 'Table']].map(([k, Icon, label]) => (
                  <Button key={k} size="sm" variant={view === k ? 'secondary' : 'ghost'} aria-pressed={view === k} data-testid={`view-${k}`} onClick={() => setView(k)}><Icon />{label}</Button>))}</div></CardAction></CardHeader>
                <CardContent className="grid grid-cols-1 gap-4">
                  {steps.expired ? <p className="text-sm text-muted-foreground">Steps are no longer kept for this run.</p>
                    : view === 'bars' ? <Waterfall run={run} steps={items} analysis={analysis?.delays ? analysis : null} selected={selected} />
                      : view === 'graph' ? <StepGraph run={run} steps={items} selected={selected} /> : <StepTable run={run} steps={items} />}
                  {steps.next && <p className="text-xs text-muted-foreground">Showing the first {items.length} steps. <Button variant="link" className="h-auto p-0 text-xs" onClick={more.load} disabled={more.loading || polling}>Load more</Button></p>}
                  {view === 'graph' && <p className="text-xs text-muted-foreground">Each step sits one column after the latest step whose result the handler had when it called it (recorded, never guessed from timing); a dependency through a wait or child is followed to the steps before it. Keyed steps with the same dependencies ran as one fan-out and share a box. A run without recorded dependencies shows the order the handler reached its steps.</p>}
                </CardContent></Card>
            </TabsContent>
            <TabsContent value="bottlenecks"><Bottlenecks analysis={analysis} onShow={show} /></TabsContent>
            <TabsContent value="history">
              <TableCard empty={history?.expired ? 'Operator history is no longer kept for this run.' : (history?.items ?? []).length === 0 && (history === undefined ? 'Loading…' : 'No operator commands on this run.')}>
                {(history?.items ?? []).length > 0 && <Table data-testid="history"><TableHeader><TableRow className="hover:bg-transparent"><TableHead>When</TableHead><TableHead>Command</TableHead><TableHead>By</TableHead><TableHead>Effect</TableHead><TableHead>Revision</TableHead><TableHead>New run</TableHead></TableRow></TableHeader>
                  <TableBody>{history.items.map((h) => <TableRow key={h.commandId} data-testid="history-row"><TableCell className="whitespace-nowrap text-muted-foreground">{time(h.occurredAt)}</TableCell><TableCell>{h.operation.replace(/^Workflow/, '')}</TableCell>
                    <TableCell>{h.actorDisplay ?? h.actorSubject}</TableCell><TableCell>{h.effect?.replaceAll('_', ' ') ?? '—'}</TableCell><TableCell className="tabular-nums">{h.expectedRevision} → {h.resultingRevision}</TableCell>
                    <TableCell>{h.newRunId ? <NameLink href={`${base}/workflows/${h.newRunId}`}>open</NameLink> : '—'}</TableCell></TableRow>)}</TableBody></Table>}</TableCard>
            </TabsContent>
          </Tabs>
        </div>
        <div className="grid min-w-0 grid-cols-1 gap-6 xl:sticky xl:top-20">
          <Card><CardHeader><CardTitle>Timeline</CardTitle></CardHeader><CardContent><Timeline key={r.runId} steps={timeline(run, items, history)} /></CardContent></Card>
          <Card data-testid="lineage"><CardHeader><CardTitle className="text-base">Related runs</CardTitle></CardHeader><CardContent>
            <ul className="grid gap-1.5 text-sm">{[['Parent', run.lineage.parentRunId], ['Previous in chain', run.lineage.predecessorRunId], ['Continued as', run.lineage.successorRunId], ['Source', run.lineage.sourceRunId]]
              .filter(([, id]) => id).map(([label, id]) => <li key={label} className="flex justify-between gap-2"><span className="text-muted-foreground">{label}{label === 'Source' && run.lineage.sourceKind ? ` (${run.lineage.sourceKind})` : ''}</span><NameLink href={`${base}/workflows/${id}`}>open</NameLink></li>)}
              {!run.lineage.parentRunId && !run.lineage.predecessorRunId && !run.lineage.successorRunId && !run.lineage.sourceRunId && <li className="text-muted-foreground">None you can see.</li>}</ul>
            {run.lineage.chainDepth > 0 && <p className="mt-2 text-xs text-muted-foreground">Chain depth {run.lineage.chainDepth}</p>}</CardContent></Card>
          {can.audit && <Card><CardHeader><CardTitle>Audit</CardTitle>
            {!audit && <CardAction><Button size="sm" variant="outline" data-testid="load-audit" onClick={() => router.reload({ only: ['audit'] })}>Show audit</Button></CardAction>}</CardHeader>
            {audit && <CardContent><ol data-testid="audit" className="grid animate-page-in gap-3">{(audit.items ?? []).map((e) => (
              <li key={e.auditId} className="grid gap-0.5 rounded-lg border p-3 text-sm"><span><span className="font-medium">{e.operation}</span> by {e.actorDisplay ?? e.actorSubject}</span>
<span className="text-xs text-muted-foreground">{time(e.occurredAt)}</span></li>))}
              {(audit.items ?? []).length === 0 && <li className="text-sm text-muted-foreground">No audit rows for this run.</li>}</ol></CardContent>}</Card>}
        </div>
      </div>
      {/* Discard the editor and any pending reveal when the source input becomes unavailable. */}
      {dialog?.action && <ActionDialog key={canLoadInput} canLoadInput={canLoadInput}
        action={dialog.action} run={run} waitId={dialog.waitId} command={command} onClose={() => setDialog(null)} />}
      {!expired && dialog?.reveal && <RevealDialog reveal={dialog.reveal} run={run} onClose={() => setDialog(null)} />}
    </Layout>
  )
}
