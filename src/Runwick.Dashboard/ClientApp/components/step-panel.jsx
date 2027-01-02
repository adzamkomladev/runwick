import { StepLink } from './step-link'
import { IconArrowLeft, IconEye, IconGitFork, IconPlayerPlay, IconRefresh, IconPencil } from '@tabler/icons-react'
import { useEffect, useRef, useState } from 'react'
import { duration } from './timeline'
import { Button } from './ui/button'
import { Card, CardContent, CardHeader, CardTitle } from './ui/card'
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from './ui/table'
import { bytes } from './usage'
import { ActionDialog, RevealDialog, stepLabel } from './workflow'
import { Copyable, StateBadge, TableCard, time, useSkeleton } from '../lib'

const Field = ({ label, children, testId }) => <div className="grid min-w-0 grid-cols-1 gap-1"><dt className="text-xs text-muted-foreground">{label}</dt><dd data-testid={testId} className="min-w-0 text-sm break-words">{children ?? '—'}</dd></div>

function focusBack(link) {
  link.focus({ preventScroll: true })
  link.scrollIntoView({ block: 'nearest' })
}

/** One step (24 §18.6): is a retry safe, and what else can be done. Values and error text only through an audited reveal. */
export function StepPanel({ url, can, run, detail, command, back }) {
  const skeleton = useSkeleton()
  const [dialog, setDialog] = useState(null)
  const revoked = !!dialog && !can[dialog.ability]
  const revokedDialog = useRef(null)
  useEffect(() => {
    if (!skeleton && revoked) {
      revokedDialog.current = dialog
      setDialog(null)
    }
  }, [skeleton, revoked, dialog])
  useEffect(() => {
    if (!skeleton) focusBack(back.current)
  }, [skeleton, back])
  // A grant change removes the trigger. Wait until the modal releases its
  // focus trap before moving focus and accepting Escape on the panel.
  const restoreAfterRevocation = event => {
    if (revokedDialog.current !== dialog || !back.current) return
    revokedDialog.current = null
    event.preventDefault()
    focusBack(back.current)
  }
  const r = run.run
  const s = detail.step
  const allowed = (a, ability) => run.allowedActions.includes(a) && can[ability]
  const retry = run.openWaits.find((w) => w.kind === 'retry')
  const buttons = [['retry', IconRefresh, 'wfRetry', s.state === 'failed'], ['supply-result', IconPencil, 'wfSupplyResult', s.state === 'failed'],
    ['rerun', IconPlayerPlay, 'wfRerun', s.kind === 'step'], ['fork', IconGitFork, 'wfFork', s.kind === 'step']]
  const labels = { retry: 'Retry', 'supply-result': 'Supply result', rerun: 'Rerun from here', fork: 'Fork' }
  const reveal = (error) => setDialog({ ability: error ? 'wfRevealError' : 'wfRevealPayload', reveal: { target: 'step', stepId: s.stepId, error, title: error ? 'Step error' : 'Step result' } })
  return (
    <aside aria-label="Step details" data-testid="step-panel"
      className="grid min-w-0 grid-cols-1 gap-4 rounded-xl border bg-card p-4 xl:sticky xl:top-16 xl:order-last xl:max-h-[calc(100dvh-5rem)] xl:overflow-y-auto">
      <StepLink ref={back} href={url} data-testid="back-to-run" className="inline-flex w-fit items-center gap-2 rounded-sm text-sm hover:underline focus-visible:ring-2 focus-visible:ring-ring">
        <IconArrowLeft className="size-4" />Back to run
      </StepLink>
      <div className="grid gap-3">
        <h2 className="flex min-w-0 items-center gap-3 text-lg font-semibold">
          <span data-testid="step-name" className="wrap-anywhere">{stepLabel(s)}</span>
          <span className="sr-only whitespace-pre">, </span>
          <StateBadge state={s.state} />
        </h2>
        <Copyable value={s.stepId} label="Copy step ID"><code className="text-xs">{s.stepId}</code></Copyable>
        <div className="flex flex-wrap gap-2">
          {buttons.filter(([a, , ability, fits]) => fits && allowed(a, ability)).map(([a, Icon, ability]) => <Button key={a} size="sm" variant="outline" data-testid={`action-${a}`} onClick={() => setDialog({ action: a, ability })}><Icon />{labels[a]}</Button>)}
          {can.wfRevealPayload && s.hasResult && <Button size="sm" variant="secondary" data-testid="reveal-step" onClick={() => reveal(false)}><IconEye />Result</Button>}
          {can.wfRevealError && s.errorCode && <Button size="sm" variant="secondary" data-testid="reveal-step-error" onClick={() => reveal(true)}><IconEye />Error</Button>}
        </div>
      </div>
      {s.state === 'failed' && <Card data-testid="retry-advice"><CardContent className="grid gap-1 text-sm">
        <p><b className="font-medium">Is a retry safe?</b> A retry keeps this step’s effect identity, so a system that already received the request sees the same request again. Rerun and fork give new work a new identity, so an effect can happen twice.</p>
        {retry?.dueAt && <p className="text-muted-foreground">The next automatic attempt is due {time(retry.dueAt)}.</p>}</CardContent></Card>}
      <Card><CardContent><dl className="grid grid-cols-1 gap-5 sm:grid-cols-2">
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
      {!revoked && dialog?.action && <ActionDialog action={dialog.action} run={run} step={s} command={command} onCloseAutoFocus={restoreAfterRevocation} onClose={() => setDialog(null)} />}
      {!revoked && dialog?.reveal && <RevealDialog reveal={dialog.reveal} run={run} onCloseAutoFocus={restoreAfterRevocation} onClose={() => setDialog(null)} />}
    </aside>
  )
}
