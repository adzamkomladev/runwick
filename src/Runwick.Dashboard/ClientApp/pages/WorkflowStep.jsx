import { Link } from '@inertiajs/react'
import { IconArrowLeft, IconEye, IconGitFork, IconPlayerPlay, IconRefresh, IconPencil } from '@tabler/icons-react'
import { useState } from 'react'
import { duration } from '../components/timeline'
import { Button } from '../components/ui/button'
import { Card, CardContent, CardHeader, CardTitle } from '../components/ui/card'
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '../components/ui/table'
import { bytes } from '../components/usage'
import { ActionDialog, RevealDialog } from '../components/workflow'
import { CommandBar, Copyable, Layout, StateBadge, TableCard, time, useCommand, usePoll } from '../lib'

const Field = ({ label, children, testId }) => <div className="grid min-w-0 grid-cols-1 gap-1"><dt className="text-xs text-muted-foreground">{label}</dt><dd data-testid={testId} className="min-w-0 text-sm break-words">{children ?? '—'}</dd></div>

/** One step (24 §18.6): is a retry safe, and what else can be done. Values and error text only through an audited reveal. */
export default function WorkflowStep({ base, can, run, step: detail }) {
  const live = usePoll(['run', 'step'], 5)
  const command = useCommand()
  const [dialog, setDialog] = useState(null)
  const r = run.run
  const s = detail.step
  const url = `${base}/workflows/${r.runId}`
  const allowed = (a, ability) => run.allowedActions.includes(a) && can[ability]
  const retry = run.openWaits.find((w) => w.kind === 'retry')
  const buttons = [['retry', IconRefresh, 'wfRetry', s.state === 'failed'], ['supply-result', IconPencil, 'wfSupplyResult', s.state === 'failed'],
    ['rerun', IconPlayerPlay, 'wfRerun', s.kind === 'step'], ['fork', IconGitFork, 'wfFork', s.kind === 'step']]
  const labels = { retry: 'Retry', 'supply-result': 'Supply result', rerun: 'Rerun from here', fork: 'Fork' }
  const expired = !!run.detailExpiredAt || r.detailExpired
  const reveal = (error) => setDialog({ reveal: { target: 'step', stepId: s.stepId, error, title: error ? 'Step error' : 'Step result' } })
  return (
    <Layout live={live}
      heading={<span className="flex min-w-0 items-center gap-3"><span data-testid="step-name" className="truncate">{s.name}</span><StateBadge state={s.state} /></span>}
      description={<span className="flex flex-wrap items-center gap-2"><Button asChild variant="link" className="h-auto p-0 text-sm"><Link href={url} data-testid="back-to-run"><IconArrowLeft />{r.name}</Link></Button>
        <Copyable value={s.stepId} label="Copy step ID"><code className="text-xs">{s.stepId}</code></Copyable></span>}
      actions={<>
        {buttons.filter(([a, , ability, fits]) => fits && allowed(a, ability)).map(([a, Icon]) => <Button key={a} size="sm" variant="outline" data-testid={`action-${a}`} onClick={() => setDialog({ action: a })}><Icon />{labels[a]}</Button>)}
        {can.wfRevealPayload && s.hasResult && !expired && <Button size="sm" variant="secondary" data-testid="reveal-step" onClick={() => reveal(false)}><IconEye />Result</Button>}
        {can.wfRevealError && s.errorCode && !expired && <Button size="sm" variant="secondary" data-testid="reveal-step-error" onClick={() => reveal(true)}><IconEye />Error</Button>}
      </>}>
      <CommandBar command={command} />
      {s.state === 'failed' && <Card data-testid="retry-advice"><CardContent className="grid gap-1 text-sm">
        <p><b className="font-medium">Is a retry safe?</b> A retry keeps this step’s effect identity, so a system that already received the request sees the same request again. Rerun and fork give new work a new identity, so an effect can happen twice.</p>
        {retry?.dueAt && <p className="text-muted-foreground">The next automatic attempt is due {time(retry.dueAt)}.</p>}</CardContent></Card>}
      <Card><CardContent><dl className="grid grid-cols-1 gap-5 sm:grid-cols-2 lg:grid-cols-4">
        <Field label="Kind">{s.kind}</Field>
        <Field label="Position">#{s.ordinal}{s.keyed && <span className="text-muted-foreground"> · keyed, occurrence {s.occurrence}</span>}</Field>
        <Field label="Error code" testId="error-code">{s.errorCode ? <code className="text-xs">{s.errorCode}</code> : '—'}</Field>
        <Field label="Attempts">{s.attempts}</Field>
        <Field label="Generation">{s.generation}{s.inherited && <span className="text-muted-foreground"> (inherited, run is at {r.generation})</span>}</Field>
        <Field label="Result">{s.hasResult ? <span>kept{s.resultType && <> as <code className="text-xs">{s.resultType}</code></>}</span> : 'none'}</Field>
        <Field label="Started">{time(s.createdAt)}</Field>
        <Field label="Ended">{time(s.completedAt)}</Field>
      </dl>
        <p className="mt-4 text-xs text-muted-foreground">The retry policy is not recorded for steps, so it is not shown. Usage, where recorded, is the whole worker process's during the try (other work overlapping it counts too), never the step's alone.</p></CardContent></Card>
      <TableCard title="Attempts" empty={detail.attempts.length === 0 && 'No attempt recorded.'}>
        {detail.attempts.length > 0 && <Table data-testid="step-attempts"><TableHeader><TableRow className="hover:bg-transparent"><TableHead>#</TableHead><TableHead>Started</TableHead><TableHead>Ran for</TableHead><TableHead>Wait before</TableHead><TableHead>Outcome</TableHead><TableHead>Error code</TableHead><TableHead>Process usage</TableHead></TableRow></TableHeader>
          <TableBody>{detail.attempts.map((a, i) => <TableRow key={a.attempt} data-testid="attempt-row"><TableCell className="tabular-nums">{a.attempt}</TableCell>
            <TableCell className="whitespace-nowrap text-muted-foreground">{time(a.startedAt)}</TableCell><TableCell className="tabular-nums">{duration(Date.parse(a.endedAt) - Date.parse(a.startedAt))}</TableCell>
            <TableCell className="tabular-nums">{i === 0 ? '—' : duration(Date.parse(a.startedAt) - Date.parse(detail.attempts[i - 1].endedAt))}</TableCell>
            <TableCell><StateBadge state={a.outcome} /></TableCell><TableCell>{a.errorCode ? <code className="text-xs">{a.errorCode}</code> : '—'}</TableCell>
            <TableCell className="whitespace-nowrap text-xs text-muted-foreground" data-testid="attempt-usage">{a.usage ? <>CPU {duration(a.usage.processCpuMicroseconds / 1000)} · alloc {bytes(a.usage.processAllocatedBytes)} · peak {bytes(a.usage.workingSetPeakBytes)}{a.usage.overlappingAttempts > 0 && <> · {a.usage.overlappingAttempts} overlapping</>}</> : '—'}</TableCell></TableRow>)}</TableBody></Table>}
      </TableCard>
      <TableCard title="Earlier generations" description="Records an earlier generation replaced" empty={detail.superseded.length === 0 && 'Nothing was replaced.'}>
        {detail.superseded.length > 0 && <Table data-testid="superseded"><TableHeader><TableRow className="hover:bg-transparent"><TableHead>Generation</TableHead><TableHead>Record</TableHead><TableHead>State</TableHead><TableHead>Attempts</TableHead><TableHead>Replaced</TableHead></TableRow></TableHeader>
          <TableBody>{detail.superseded.map((x) => <TableRow key={`${x.kind}-${x.recordId}-${x.generation}`}><TableCell className="tabular-nums">{x.generation}</TableCell><TableCell>{x.kind}</TableCell>
            <TableCell>{x.state ? <StateBadge state={x.state} /> : '—'}</TableCell><TableCell className="tabular-nums">{x.attempts ?? '—'}</TableCell><TableCell className="whitespace-nowrap text-muted-foreground">{time(x.supersededAt)}</TableCell></TableRow>)}</TableBody></Table>}
      </TableCard>
      {dialog?.action && <ActionDialog action={dialog.action} run={run} step={s} command={command} onClose={() => setDialog(null)} />}
      {dialog?.reveal && <RevealDialog reveal={dialog.reveal} run={run} onClose={() => setDialog(null)} />}
    </Layout>
  )
}
