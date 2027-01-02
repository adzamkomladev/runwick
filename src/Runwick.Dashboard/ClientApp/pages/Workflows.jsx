import { Choice } from '../components/ui/select'
import { Link, usePage } from '@inertiajs/react'
import { IconAlertTriangle, IconBan, IconClockExclamation, IconHourglass, IconLoader2, IconPlayerPause, IconPlayerPlay, IconPlus, IconRefresh, IconRoute, IconSearch } from '@tabler/icons-react'
import { useEffect, useRef, useState } from 'react'
import { DateRangePicker } from '../components/date-range'
import { Kpi, KpiStrip } from '../components/kpis'
import { StatusDot } from '../components/status'
import { duration, relative } from '../components/timeline'
import { Button } from '../components/ui/button'
import { Card, CardContent, CardHeader, CardTitle } from '../components/ui/card'
import { Checkbox } from '../components/ui/checkbox'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '../components/ui/dialog'
import { Input } from '../components/ui/input'
import { Label } from '../components/ui/label'
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '../components/ui/table'
import { Textarea } from '../components/ui/textarea'
import { Tooltip, TooltipContent, TooltipTrigger } from '../components/ui/tooltip'
import { cn } from '../components/ui/utils'
import { parseJson, postJson, RUN_STATES, WAIT_KINDS } from '../components/workflow'
import { CommandBar, Copyable, FilterSheet, flash, Layout, NameLink, OpenButton, Pager, StateBadge, TableCard, time, useChanged, useCommand, usePoll, useSort } from '../lib'

// A wake more than a minute late, as the overdue gauge counts it (24 §19.2): a long sleep that is not yet due is normal.
const GRACE_MS = 60_000
export const overdue = (w, now) => w.state === 'waiting' && !!w.dueAt && Date.parse(w.dueAt) < now - GRACE_MS

const count = (stats, pick) => (stats?.cells ?? []).filter(pick).reduce((t, c) => t + c.runs, 0)
const oldest = (stats, pick) => Math.max(0, ...(stats?.cells ?? []).filter(pick).map((c) => c.oldestAgeSeconds))

function StateChips({ query, needs }) {
  const { url } = usePage()
  const href = (state) => {
    const u = new URL(url, window.location.href)
    u.searchParams.delete('cursor')
    u.searchParams.delete('overdue')
    if (state) u.searchParams.set('state', state); else u.searchParams.delete('state')
    return u.pathname + u.search
  }
  const late = (() => {
    const u = new URL(url, window.location.href)
    u.searchParams.delete('cursor')
    u.searchParams.delete('state')
    u.searchParams.set('overdue', '1')
    return u.pathname + u.search
  })()
  const lateOn = query.overdue === '1' || query.overdue === 'true'
  return (
    <nav aria-label="Filter by state" className="flex flex-wrap gap-1.5">
      {[null, ...RUN_STATES].map((st) => {
        const on = !lateOn && (query.state ?? null) === st
        return (
          <Link key={st ?? 'all'} href={href(st)} aria-current={on ? 'true' : undefined} data-testid={`state-${st ?? 'all'}`}
            className={cn('inline-flex h-7 items-center gap-1.5 rounded-full border px-3 text-xs font-medium press outline-none focus-visible:ring-[3px] focus-visible:ring-ring/50',
              on ? 'border-primary bg-primary text-primary-foreground shadow-sm' : 'bg-card text-muted-foreground hover:border-foreground/20 hover:text-foreground')}>
            {st && <StatusDot state={st} />}{(st ?? 'All').replaceAll('_', ' ')}
          </Link>
        )
      })}
      <Link href={late} aria-current={lateOn ? 'true' : undefined} data-testid="state-overdue"
        className={cn('inline-flex h-7 items-center gap-1.5 rounded-full border px-3 text-xs font-medium press outline-none focus-visible:ring-[3px] focus-visible:ring-ring/50',
          lateOn ? 'border-primary bg-primary text-primary-foreground shadow-sm' : 'bg-card text-muted-foreground hover:border-foreground/20 hover:text-foreground')}>
        <IconClockExclamation className="size-3.5" aria-hidden />overdue wake</Link>
      {needs > 0 && query.state !== 'needs_attention' && <Button asChild size="sm" variant="outline" data-testid="needs-attention">
        <Link href={href('needs_attention')}><IconAlertTriangle />Needs attention{!query.waitKind && ` (${needs})`}</Link></Button>}
    </nav>
  )
}

/** A business ID is unique within one workflow name. Attribute searches have their own form and cursor. */
function Lookup({ base, types }) {
  const names = [...new Set(types.map((t) => t.name))]
  const [name, setName] = useState(names[0] ?? '')
  const [businessId, setBusinessId] = useState('')
  const [result, setResult] = useState(null)
  const ready = name && businessId.trim() && result?.status !== 'loading'
  const search = async (e) => {
    e.preventDefault()
    if (!ready) return
    const pending = { status: 'loading' }
    setResult(pending)
    const r = await postJson(`${base}/workflows:lookup`, { name, businessId: businessId.trim() })
    // Editing either field invalidates this lookup, even if its answer is still in flight.
    setResult(current => current !== pending ? current : r.ok
      ? { status: 'ok', items: r.data.items }
      : { status: 'error', code: r.data?.code ?? `http_${r.status}` })
  }
  return (
    <Card data-testid="lookup">
      <CardContent className="grid gap-4">
        <form onSubmit={search} className="flex flex-wrap items-end gap-3">
          <div className="grid min-w-0 flex-1 gap-1.5"><Label htmlFor="lk-business" className="wrap-anywhere">Business ID{name && ` for ${name}`}</Label>
            <Input id="lk-business" data-testid="lookup-business" disabled={!name} placeholder={name ? 'Find a run' : 'No workflows available'}
              autoComplete="off" value={businessId} onChange={(e) => { setBusinessId(e.target.value); setResult(null) }} /></div>
          <Button type="submit" data-testid="lookup-go" disabled={!ready}>{result?.status === 'loading' ? <IconLoader2 className="animate-spin" /> : <IconSearch />}Find</Button>
        </form>
        {result?.status === 'error' && <p className="text-sm text-destructive" data-testid="lookup-error">Not found or not allowed: <code>{result.code}</code></p>}
        {result?.status === 'ok' && (result.items.length === 0
          ? <p className="text-sm text-muted-foreground" data-testid="lookup-empty">No run matches. The search covers only the queues you can see.</p>
          : <ul className="grid gap-2" data-testid="lookup-results">{result.items.map((w) => (
            <li key={w.runId} className="flex flex-wrap items-center justify-between gap-2 rounded-lg border p-2.5 text-sm">
              <NameLink href={`${base}/workflows/${w.runId}`} testId="lookup-link">{w.name} <span className="font-normal text-muted-foreground">v{w.version}</span></NameLink>
              <span className="flex items-center gap-2"><StateBadge state={w.state} /><span className="text-xs text-muted-foreground">{time(w.createdAt)}</span></span>
            </li>))}</ul>)}
        <details>
          <summary className="cursor-pointer text-sm font-medium">Workflow and attributes</summary>
          <div className="mt-3 grid min-w-0 gap-4">
            <div className="grid min-w-0 gap-1.5 sm:max-w-sm"><Label htmlFor="lk-name">Workflow for business ID</Label>
              <Choice id="lk-name" data-testid="lookup-name" value={name} options={names} onValueChange={value => { setName(value); setResult(null) }} /></div>
            <AttributeFilter base={base} />
          </div>
        </details>
      </CardContent>
    </Card>
  )
}

/** Lists runs by one or two attributes under the page's other filters. The pairs are sent in the body of a POST, never in a URL. */
function AttributeFilter({ base }) {
  const [pairs, setPairs] = useState([{ key: '', value: '' }, { key: '', value: '' }])
  const [result, setResult] = useState(null)
  const set = (i, k) => (e) => {
    setResult(null) // A cursor belongs to the submitted pairs.
    setPairs((ps) => ps.map((p, j) => (j === i ? { ...p, [k]: e.target.value } : p)))
  }
  const attributes = Object.fromEntries(pairs.filter((p) => p.key.trim()).map((p) => [p.key.trim(), p.value]))
  const load = async (cursor) => {
    setResult((prev) => ({ ...prev, status: 'loading' }))
    const query = new URLSearchParams(window.location.search)
    query.delete('cursor') // The list and the attribute search have separate pages.
    const r = await postJson(`${base}/workflows:filter?${query}`, { attributes, cursor, cursorFrom: cursor ? result.cursorFrom : undefined })
    setResult((prev) => (r.ok
      ? { status: 'ok', items: [...(cursor ? prev?.items ?? [] : []), ...r.data.workflows.items],
        next: r.data.workflows.next, cursorFrom: r.data.cursorFrom, total: r.data.matchingTotal }
      : { status: 'error', code: r.data?.code ?? `http_${r.status}` }))
  }
  return (
    <Card data-testid="attribute-filter">
      <CardHeader><CardTitle className="flex items-center gap-2 text-base"><IconSearch className="size-4 text-muted-foreground" aria-hidden />Filter by attribute</CardTitle></CardHeader>
      <CardContent className="grid gap-4">
        <form onSubmit={(e) => { e.preventDefault(); load(null) }} className="grid items-end gap-3 sm:grid-cols-2 lg:grid-cols-[1fr_1fr_1fr_1fr_auto]">
          {pairs.map((p, i) => <div key={i} className="contents">
            <div className="grid gap-1.5"><Label htmlFor={`af-key-${i}`}>Attribute name {i + 1}</Label><Input id={`af-key-${i}`} data-testid={`attr-key-${i}`} disabled={result?.status === 'loading'} autoComplete="off" value={p.key} onChange={set(i, 'key')} /></div>
            <div className="grid gap-1.5"><Label htmlFor={`af-value-${i}`}>Value {i + 1}</Label><Input id={`af-value-${i}`} data-testid={`attr-value-${i}`} disabled={result?.status === 'loading'} autoComplete="off" value={p.value} onChange={set(i, 'value')} /></div></div>)}
          <Button type="submit" data-testid="attr-go" disabled={result?.status === 'loading' || Object.keys(attributes).length === 0}>{result?.status === 'loading' ? <IconLoader2 className="animate-spin" /> : <IconSearch />}Filter</Button>
        </form>
        <p className="text-xs text-muted-foreground">Also applies the page's other filters. A run must carry every attribute given.</p>
        {result?.status === 'error' && <p className="text-sm text-destructive" data-testid="attr-error">The filter was not accepted: <code>{result.code}</code></p>}
        {result?.items && (result.items.length === 0
          ? <p className="text-sm text-muted-foreground" data-testid="attr-empty">No run matches. The filter covers only the queues you can see.</p>
          : <><p className="text-sm" data-testid="attr-total">{result.total == null
            ? `Showing ${result.items.length.toLocaleString()} matching runs`
            : `${result.total.toLocaleString()} matching runs`}</p>
            <ul className="grid gap-2" data-testid="attr-results">{result.items.map((w) => (
              <li key={w.runId} className="flex flex-wrap items-center justify-between gap-2 rounded-lg border p-2.5 text-sm">
                <NameLink href={`${base}/workflows/${w.runId}`} testId="attr-link">{w.name} <span className="font-normal text-muted-foreground">v{w.version}</span></NameLink>
                <span className="flex items-center gap-2"><StateBadge state={w.state} /><span className="text-xs text-muted-foreground">{time(w.createdAt)}</span></span>
              </li>))}</ul>
            {result.next && <Button variant="outline" size="sm" data-testid="attr-more" disabled={result.status === 'loading'} onClick={() => load(result.next)}>Load more</Button>}</>)}
      </CardContent>
    </Card>
  )
}

function StartDialog({ types, command, identity, onClose }) {
  const { base } = usePage().props
  const startable = types.filter((t) => t.registered)
  const names = [...new Set(startable.map((t) => t.name))]
  const [name, setName] = useState(names[0] ?? '')
  const versions = startable.filter((t) => t.name === name).map((t) => t.version).sort((a, b) => b - a)
  const [version, setVersion] = useState('')
  const [text, setText] = useState('{}')
  const [businessId, setBusinessId] = useState('')
  const parsed = parseJson(text)
  const chosen = version === '' ? versions[0] : Number(version)
  const url = `${base}/workflows:start`
  // Without a business ID the command ID names the run: an unchanged start sent again (its answer lost) keeps it, so it finds the same
  // run. The identity lives on the page, not in this dialog, so closing and reopening the dialog does not lose it; it ends once applied.
  const submit = () => {
    const body = { name, version: chosen, input: parsed.value, businessId: businessId.trim() || undefined }
    const json = JSON.stringify(body)
    if (identity.current?.json !== json) identity.current = { json, id: crypto.randomUUID() }
    command.run('Start workflow', url, body, 'The run was started.', (ok) => { if (ok) { identity.current = null; onClose() } }, identity.current.id)
  }
  return (
    <Dialog open onOpenChange={(open) => { if (!open) onClose() }}>
      <DialogContent data-testid="dialog-start" className="max-h-[90vh] overflow-y-auto">
        <DialogHeader><DialogTitle>Start a workflow</DialogTitle><DialogDescription>Starts the registered code with the input you give. With a business ID, starting twice reuses the run.</DialogDescription></DialogHeader>
        {names.length === 0 ? <p className="text-sm text-muted-foreground">No workflow is registered in this process.</p> : <div className="grid gap-4">
          <div className="grid gap-1.5"><Label htmlFor="st-name">Workflow</Label>
            <Choice id="st-name" data-testid="start-name" value={name} onValueChange={(n) => { setName(n); setVersion('') }} options={names} /></div>
          <div className="grid gap-1.5"><Label htmlFor="st-version">Version</Label>
            <Choice id="st-version" value={chosen ?? ''} onValueChange={setVersion} options={versions} /></div>
          <div className="grid gap-1.5"><Label htmlFor="st-input">Input (JSON)</Label>
            <Textarea id="st-input" data-testid="start-input" rows={6} spellCheck={false} autoComplete="off" className="font-mono text-xs" value={text} onChange={(e) => setText(e.target.value)} />
            {!parsed.ok && <p className="text-xs text-destructive">Not valid JSON: {parsed.error}</p>}</div>
          <div className="grid gap-1.5"><Label htmlFor="st-business">Business ID (optional)</Label>
            <Input id="st-business" data-testid="start-business" value={businessId} onChange={(e) => setBusinessId(e.target.value)} /></div>
        </div>}
        <DialogFooter><Button variant="outline" onClick={onClose}>Back</Button>
          <Button data-testid="submit" disabled={!parsed.ok || !name || command.busy(url)} onClick={submit}>{command.busy(url) && <IconLoader2 className="animate-spin" />}Start</Button></DialogFooter>
      </DialogContent>
    </Dialog>
  )
}

const BULK = { pause: ['Pause', IconPlayerPause], resume: ['Resume', IconPlayerPlay], cancel: ['Cancel', IconBan], retry: ['Retry', IconRefresh] }

/** A bulk action over the selected runs: the preview per item, one reason, and the outcome of each item afterwards. */
function BulkDialog({ action, runs, command, onClose }) {
  const { base, outcome } = usePage().props
  const [label] = BULK[action]
  const [reason, setReason] = useState('')
  const [preview, setPreview] = useState({ status: 'idle' })
  const [sent, setSent] = useState(null)
  const url = `${base}/workflows:bulk`
  const names = Object.fromEntries(runs.map((w) => [w.runId, w.name]))
  const load = async () => {
    setPreview({ status: 'loading' })
    const r = await postJson(`${base}/workflows:preview`, { action: 'bulk', items: runs.map((w) => ({ runId: w.runId, action, expectedRevision: w.revision, expectedGeneration: w.generation })) })
    setPreview(r.ok ? { status: 'ready', items: r.data.items } : { status: 'error', code: r.data?.code ?? `http_${r.status}` })
  }
  const items = preview.items ?? []
  const okItems = items.filter((i) => i.status === 'visible' && i.blockers.length === 0)
  const results = sent ? outcome?.items : null
  const unresolved = results ? sent.filter((s) => results.find((x) => x.runId === s.runId)?.code) : []
  // Items keep their command IDs, so sending the unresolved ones again applies each at most once.
  const send = (list) => {
    const body = { items: list, reason: reason.trim() || undefined }
    setSent(sent ?? list)
    command.run(`${label} ${list.length} runs`, url, body, 'done', (ok) => { if (ok) onClose() })
  }
  // A retry names the failed step the check found for each run; a run with none or several reports step_required and is left out.
  const first = () => send(okItems.map((i) => ({ runId: i.runId, action, commandId: crypto.randomUUID(), expectedRevision: i.revision, expectedGeneration: i.generation,
    stepId: action === 'retry' ? i.stepId : undefined })))
  return (
    <Dialog open onOpenChange={(open) => { if (!open) onClose() }}>
      <DialogContent data-testid="dialog-bulk" className="max-h-[90vh] max-w-2xl overflow-y-auto">
        <DialogHeader><DialogTitle>{label} {runs.length} runs</DialogTitle><DialogDescription>Each run is checked against the revision shown here and recorded on its own. Runs you cannot act on are reported, not hidden.</DialogDescription></DialogHeader>
        {preview.status === 'idle' && <Button data-testid="bulk-preview" variant="outline" onClick={load}>Check the selection</Button>}
        {preview.status === 'loading' && <p className="flex items-center gap-2 text-sm text-muted-foreground"><IconLoader2 className="size-4 animate-spin" />Checking…</p>}
        {preview.status === 'error' && <p className="text-sm text-destructive">The check failed: <code>{preview.code}</code></p>}
        {preview.status === 'ready' && <Table data-testid="bulk-items">
          <TableHeader><TableRow className="hover:bg-transparent"><TableHead>Run</TableHead><TableHead>Now</TableHead><TableHead>Result</TableHead></TableRow></TableHeader>
          <TableBody>{items.map((i) => {
            const done = results?.find((x) => x.runId === i.runId)
            return <TableRow key={i.runId} data-testid="bulk-item"><TableCell className="max-w-48 truncate">{names[i.runId] ?? i.runId}</TableCell>
              <TableCell>{i.state ? <StateBadge state={i.state} /> : '—'}</TableCell>
              <TableCell>{done ? <span data-testid="bulk-outcome"><StateBadge state={done.status} />{done.code && done.code !== done.status && <code className="ml-1.5 text-xs">{done.code}</code>}</span>
                : i.status !== 'visible' ? <StateBadge state={i.status} /> : i.blockers.length > 0 ? <code className="text-xs">{i.blockers.join(', ')}</code> : <span className="text-xs text-muted-foreground">ready</span>}</TableCell></TableRow>
          })}</TableBody></Table>}
        {preview.status === 'ready' && !results && <div className="grid gap-1.5"><Label htmlFor="bk-reason">Reason (optional)</Label><Input id="bk-reason" maxLength={500} value={reason} onChange={(e) => setReason(e.target.value)} /></div>}
        <DialogFooter>
          <Button variant="outline" onClick={onClose}>{results ? 'Close' : 'Back'}</Button>
          {results && unresolved.length > 0 && <Button data-testid="bulk-retry" onClick={() => send(unresolved)}>Retry the {unresolved.length} unresolved</Button>}
          {!results && <Button data-testid="submit" disabled={okItems.length === 0 || command.busy(url)} onClick={first}>{command.busy(url) && <IconLoader2 className="animate-spin" />}{label} {okItems.length}</Button>}
        </DialogFooter>
      </DialogContent>
    </Dialog>
  )
}

export default function Workflows({ base, can, workflows, workflowRows, stats, types, query }) {
  const live = usePoll(['workflows', 'workflowRows', 'stats', 'can'], 5)
  const items = workflows.items ?? workflowRows
  const command = useCommand()
  const [dialog, setDialog] = useState(null)
  const startIdentity = useRef(null) // an unanswered start's command ID, kept across dialog openings
  const [selected, setSelected] = useState({})
  const revoked = !!dialog && !(dialog.start ? can.wfStart : can.wfBulk)
  useEffect(() => {
    if (revoked) setDialog(null)
    if (!can.wfBulk) setSelected({})
  }, [revoked, can.wfBulk])
  const [rows, head] = useSort(items)
  const changed = useChanged(items, (w) => w.runId, (w) => w.state + w.revision)
  const chosen = items.filter((w) => selected[w.runId])
  const all = items.length > 0 && chosen.length === items.length
  const needs = count(stats, (c) => c.state === 'needs_attention')
  const active = count(stats, (c) => ['ready', 'running'].includes(c.state))
  const waiting = count(stats, (c) => c.state === 'waiting')
  const names = [...new Set(types.map((t) => t.name))]
  return (
    <Layout heading="Workflows" live={live} actions={<>
      {can.wfBulk && chosen.length > 0 && <>{Object.entries(BULK).map(([key, [label, Icon]]) => (
        <Button key={key} size="sm" variant="outline" data-testid={`bulk-${key}`} disabled={chosen.length > 100} onClick={() => setDialog({ bulk: key })}><Icon />{label} ({chosen.length})</Button>))}</>}
      {can.wfStart && <Button size="sm" data-testid="start" onClick={() => setDialog({ start: true })}><IconPlus />Start</Button>}
    </>}>
      <CommandBar command={command} />
      <Lookup base={base} types={types} />
      <KpiStrip label="Workflow stats">
        <Kpi testId="kpi-active" icon={IconRoute} label="In progress" value={active} foot={`oldest ${duration(oldest(stats, (c) => ['ready', 'running'].includes(c.state)) * 1000)}`} />
        <Kpi testId="kpi-waiting" icon={IconHourglass} label="Waiting" value={waiting} foot={`oldest ${duration(oldest(stats, (c) => c.state === 'waiting') * 1000)}, a long wait is normal`} />
        <Kpi testId="kpi-attention" icon={IconAlertTriangle} label="Needs attention" value={needs} foot="An operator can fix these" color="text-chart-3" />
        {stats?.overdue != null ? <Kpi testId="kpi-overdue" icon={IconClockExclamation} label="Overdue wakes" value={stats.overdue} foot="Waiting more than a minute past due" color={stats.overdue > 0 ? 'text-chart-3' : undefined} />
          : <Kpi testId="kpi-total" icon={IconRoute} label="Runs in view" value={stats?.total ?? 0} foot={`as of ${new Date(stats?.observedAt ?? Date.now()).toLocaleTimeString()}`} />}
      </KpiStrip>
      <div className="flex flex-wrap items-center justify-between gap-3">
        <StateChips query={query} needs={query.attentionCode
          ? count(stats, c => c.state === 'needs_attention' && c.attentionCode === query.attentionCode) : needs} />
        <div className="flex items-center gap-2"><DateRangePicker query={query} />
          <FilterSheet values={query} fields={[{ name: 'name', label: 'Workflow', options: names, free: true }, { name: 'version', label: 'Version' }, { name: 'queue', label: 'Queue' },
            { name: 'waitKind', label: 'Waiting on', options: WAIT_KINDS }, { name: 'attentionCode', label: 'Attention code' }]} /></div>
      </div>
      <TableCard pager={<Pager page={workflows} cursorFrom={workflows.cursorFrom} />} empty={items.length === 0 && 'No workflow runs match.'}>
        <Table data-testid="workflows">
          <TableHeader><TableRow className="hover:bg-transparent">
            {can.wfBulk && <TableHead className="w-10"><Checkbox aria-label="select all" checked={all} onCheckedChange={() => setSelected(all ? {} : Object.fromEntries(items.map((w) => [w.runId, true])))} /></TableHead>}
            {head('name', 'Workflow', (w) => w.name)}{head('version', 'Version', (w) => w.version, 'hidden sm:table-cell')}{head('queue', 'Queue', (w) => w.queue, 'hidden md:table-cell')}
            {head('state', 'State', (w) => w.state)}{head('created', 'Started', (w) => Date.parse(w.createdAt), 'hidden md:table-cell')}<TableHead className="w-10" />
          </TableRow></TableHeader>
          <TableBody>{rows.map((w) => (
            <TableRow key={w.runId} data-testid="workflow-row" className={flash(changed[w.runId])} data-state={selected[w.runId] ? 'selected' : undefined}>
              {can.wfBulk && <TableCell><Checkbox aria-label="select" checked={!!selected[w.runId]} onCheckedChange={() => setSelected((s) => ({ ...s, [w.runId]: !s[w.runId] }))} /></TableCell>}
              <TableCell className="max-w-80 font-medium"><Copyable value={w.name} label="Copy workflow name"><NameLink href={`${base}/workflows/${w.runId}`} testId="workflow-link">{w.name}</NameLink></Copyable></TableCell>
              <TableCell className="hidden tabular-nums sm:table-cell">{w.version}</TableCell>
              <TableCell className="hidden text-muted-foreground md:table-cell"><Copyable value={w.queue} label="Copy queue name" /></TableCell>
              <TableCell data-testid="workflow-state"><span className="inline-flex flex-wrap items-center gap-1.5"><StateBadge state={w.state} />
                {w.paused && <StateBadge state="paused" />}{w.abandonReason && <span className="text-xs text-warning">{w.abandonReason}</span>}
                {w.attentionCode && <code className="text-xs">{w.attentionCode}</code>}
                {overdue(w, Date.parse(workflows.observedAt)) && <span className="text-xs text-warning" data-testid="workflow-overdue">overdue since {relative(w.dueAt)}</span>}{w.cleanupState === 'failed' && <span className="text-xs text-destructive">cleanup failed</span>}</span></TableCell>
              <TableCell className="hidden whitespace-nowrap text-muted-foreground md:table-cell"><Tooltip><TooltipTrigger asChild><time dateTime={w.createdAt} className="cursor-default">{relative(w.createdAt)}</time></TooltipTrigger><TooltipContent>{time(w.createdAt)}</TooltipContent></Tooltip></TableCell>
              <TableCell className="text-right"><OpenButton href={`${base}/workflows/${w.runId}`} label={`Open run of ${w.name}`} testId="workflow-open" /></TableCell>
            </TableRow>))}</TableBody>
        </Table>
      </TableCard>
      {can.wfStart && dialog?.start && <StartDialog types={types} command={command} identity={startIdentity} onClose={() => setDialog(null)} />}
      {can.wfBulk && dialog?.bulk && <BulkDialog key={dialog.bulk} action={dialog.bulk} runs={chosen} command={command} onClose={() => { setDialog(null); setSelected({}) }} />}
    </Layout>
  )
}
