import { router } from '@inertiajs/react'
import { IconArrowDownRight, IconArrowUpRight, IconMinus } from '@tabler/icons-react'
import { useState } from 'react'
import { duration } from '../components/timeline'
import { Button } from '../components/ui/button'
import { Card, CardContent, CardHeader, CardTitle } from '../components/ui/card'
import { Input } from '../components/ui/input'
import { Label } from '../components/ui/label'
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '../components/ui/table'
import { postJson } from '../components/workflow'
import { Layout, NameLink, StateBadge, usePoll } from '../lib'

const pct = (v) => (v == null ? '—' : `${(v * 100).toFixed(1)}%`)
const ms = (v) => (v == null ? '—' : duration(v))
const local = (iso) => (iso ? new Date(iso).toISOString().slice(0, 16) : '')

/** An unchanged, better or worse figure, in words and an arrow as well as colour. */
function Delta({ label, value, percent, format, lowerIsBetter }) {
  const none = value == null || Math.abs(value) < 1e-9
  const better = lowerIsBetter ? value < 0 : value > 0
  const Icon = none ? IconMinus : value > 0 ? IconArrowUpRight : IconArrowDownRight
  return <div data-testid={`delta-${label}`} className="grid gap-0.5 rounded-lg border p-3"><span className="text-xs text-muted-foreground">{label}</span>
    <span className="flex items-center gap-1 text-lg font-semibold tabular-nums"><Icon className="size-4" aria-hidden />{value == null ? '—' : `${value > 0 ? '+' : ''}${format(value)}`}</span>
    <span className="text-xs text-muted-foreground">{none ? 'no change' : better ? 'better' : 'worse'}{percent != null && !none && ` (${percent > 0 ? '+' : ''}${percent.toFixed(1)}%)`}</span></div>
}

function Side({ title, figures, base, testId }) {
  // An attribute filter never goes into a link (no business value in a URL): the list page filters by attribute in its own card.
  const { attributes, ...drill } = figures.drillDown ?? {}
  const q = Object.entries(drill).filter(([, v]) => v != null && v !== '').map(([k, v]) => `${k}=${encodeURIComponent(v)}`).join('&')
  return (
    <Card data-testid={testId}><CardHeader><CardTitle className="flex items-center justify-between text-base">{title}<NameLink href={`${base}/workflows?${q}`} testId={`${testId}-drill`}>{attributes ? 'Show these runs, without the attribute filter' : 'Show these runs'}</NameLink></CardTitle></CardHeader>
      <CardContent className="grid gap-4"><dl className="grid grid-cols-2 gap-3 text-sm">
        <div><dt className="text-xs text-muted-foreground">Runs</dt><dd className="text-lg font-semibold tabular-nums" data-testid={`${testId}-runs`}>{figures.runs.toLocaleString()}</dd></div>
        <div><dt className="text-xs text-muted-foreground">Read for durations</dt><dd className="tabular-nums">{figures.sampled.toLocaleString()} ({pct(figures.coverage)})</dd></div>
        <div><dt className="text-xs text-muted-foreground">Completion rate</dt><dd className="tabular-nums">{pct(figures.completionRate)}</dd></div>
        <div><dt className="text-xs text-muted-foreground">Duration p50 / p95</dt><dd className="tabular-nums">{ms(figures.durationP50Ms)} / {ms(figures.durationP95Ms)}</dd></div>
        <div><dt className="text-xs text-muted-foreground">Still open</dt><dd className="tabular-nums">{(figures.live ?? 0).toLocaleString()}</dd></div>
        <div><dt className="text-xs text-muted-foreground">Completed durations read</dt><dd className="tabular-nums">{(figures.durations ?? 0).toLocaleString()}</dd></div></dl>
        <ul className="flex flex-wrap gap-1.5">{Object.entries(figures.states).map(([s, n]) => <li key={s}><StateBadge state={s}>{s.replaceAll('_', ' ')}: {n.toLocaleString()}</StateBadge></li>)}</ul>
        {Object.keys(figures.attentionCodes).length > 0 && <ul className="grid gap-0.5 text-xs">{Object.entries(figures.attentionCodes).map(([c, n]) => <li key={c}><code>{c}</code>: {n}</li>)}</ul>}
        {figures.coverage < 1 && figures.runs > 0 && <p className="text-xs text-muted-foreground">Durations come from the newest {figures.sampled.toLocaleString()} completed runs of {figures.runs.toLocaleString()}.</p>}
      </CardContent></Card>
  )
}

const NOTES = { a_insufficient_samples: 'Side A has fewer than 5 completed runs: its percentiles are withheld.', b_insufficient_samples: 'Side B has fewer than 5 completed runs: its percentiles are withheld.',
  unequal_coverage: 'The two sides read durations from different shares of their runs.' }
const CHANGE = { same: 'same', new: 'new in B', removed: 'removed in B', contract_changed: 'result type changed' }

/** Steps aligned by name across the newest completed runs of each side; a keyed step's keys are grouped, never shown. */
function StepAlignment({ steps }) {
  return (
    <Card data-testid="compare-steps"><CardHeader><CardTitle className="text-base">Steps</CardTitle></CardHeader>
      <CardContent className="grid gap-3">{steps.length === 0 ? <p className="text-sm text-muted-foreground">No completed run with its detail kept on either side.</p>
        : <Table><TableHeader><TableRow className="hover:bg-transparent"><TableHead>Step</TableHead><TableHead className="text-right">Runs A / B</TableHead>
          <TableHead className="text-right">Median try time A / B</TableHead><TableHead>Change</TableHead></TableRow></TableHeader>
          <TableBody>{steps.map((s) => (
            <TableRow key={`${s.kind}/${s.name}`} data-testid="compare-step"><TableCell className="max-w-72 truncate font-medium">{s.name}{s.kind !== 'step' && <span className="ml-1.5 text-xs text-muted-foreground">{s.kind}</span>}</TableCell>
              <TableCell className="text-right tabular-nums">{s.aRuns} / {s.bRuns}</TableCell>
              <TableCell className="text-right tabular-nums">{ms(s.aP50Ms)} / {ms(s.bP50Ms)}</TableCell>
              <TableCell>{s.change === 'same' ? <span className="text-xs text-muted-foreground">same</span> : <StateBadge state={s.change === 'removed' || s.change === 'contract_changed' ? 'failed' : 'waiting'}>{CHANGE[s.change] ?? s.change}</StateBadge>}</TableCell></TableRow>))}
          </TableBody></Table>}
        <p className="text-xs text-muted-foreground">From up to 20 of the newest completed runs per side. Medians need 5 runs. A difference here is not a cause.</p></CardContent></Card>
  )
}

/** Compare (24 §18.4): two versions or two periods of one workflow, side by side, with their steps aligned by name. */
export default function WorkflowCompare({ base, types, comparison: unfiltered, query }) {
  const live = usePoll(['comparison'], 30)
  // An attribute filter (one or two pairs) is posted in a body, never put in the URL; its comparison is kept here, not in a prop.
  const [attrs, setAttrs] = useState([{ key: '', value: '' }, { key: '', value: '' }])
  const [filtered, setFiltered] = useState(null)
  const setAttr = (i, k) => (e) => setAttrs((ps) => ps.map((p, j) => (j === i ? { ...p, [k]: e.target.value } : p)))
  const attributes = Object.fromEntries(attrs.filter((p) => p.key.trim()).map((p) => [p.key.trim(), p.value]))
  const comparison = filtered?.data ?? (filtered ? null : unfiltered)
  const names = [...new Set(types.map((t) => t.name))]
  const [form, setForm] = useState({ name: query.name ?? names[0] ?? '', queue: query.queue ?? '', state: query.state ?? '', aVersion: query.aVersion ?? '', aFrom: local(query.aFrom), aTo: local(query.aTo), bVersion: query.bVersion ?? '', bFrom: local(query.bFrom), bTo: local(query.bTo) })
  const set = (k) => (e) => setForm((f) => ({ ...f, [k]: e.target.value }))
  const versions = types.filter((t) => t.name === form.name).map((t) => t.version).sort((a, b) => a - b)
  const go = (e) => {
    e.preventDefault()
    const iso = (v) => (v ? new Date(v).toISOString() : null)
    const data = Object.fromEntries(Object.entries({ ...form, aFrom: iso(form.aFrom), aTo: iso(form.aTo), bFrom: iso(form.bFrom), bTo: iso(form.bTo) }).filter(([, v]) => v))
    if (Object.keys(attributes).length === 0) {
      setFiltered(null)
      router.get(`${base}/workflows/compare`, data, { preserveScroll: true })
      return
    }
    setFiltered({ status: 'loading' })
    postJson(`${base}/workflows:compare?${new URLSearchParams(data)}`, { attributes })
      .then((r) => setFiltered(r.ok ? { status: 'ok', data: r.data } : { status: 'error', code: r.data?.code ?? `http_${r.status}` }))
  }
  const side = (p, title) => (
    <fieldset className="grid gap-3 rounded-lg border p-3"><legend className="px-1 text-sm font-medium">{title}</legend>
      <div className="grid gap-1.5"><Label htmlFor={`cmp-${p}v`}>Version</Label>
        <select id={`cmp-${p}v`} data-testid={`${p}-version`} className="h-9 rounded-md border border-input bg-card px-3 text-sm" value={form[`${p}Version`]} onChange={set(`${p}Version`)}>
          <option value="">Any</option>{versions.map((v) => <option key={v} value={v}>{v}</option>)}</select></div>
      <div className="grid gap-1.5"><Label htmlFor={`cmp-${p}f`}>Started from</Label><Input id={`cmp-${p}f`} type="datetime-local" value={form[`${p}From`]} onChange={set(`${p}From`)} /></div>
      <div className="grid gap-1.5"><Label htmlFor={`cmp-${p}t`}>Started until</Label><Input id={`cmp-${p}t`} type="datetime-local" value={form[`${p}To`]} onChange={set(`${p}To`)} /></div></fieldset>
  )
  return (
    <Layout heading="Compare" live={comparison && !filtered ? live : null} description="What changed between two versions or two periods of one workflow">
      <Card><CardContent><form onSubmit={go} className="grid gap-4">
        <div className="grid gap-4 sm:grid-cols-3">
          <div className="grid gap-1.5"><Label htmlFor="cmp-name">Workflow</Label>
            <select id="cmp-name" data-testid="compare-name" className="h-9 rounded-md border border-input bg-card px-3 text-sm" value={form.name} onChange={set('name')}>{names.map((n) => <option key={n} value={n}>{n}</option>)}</select></div>
          <div className="grid gap-1.5"><Label htmlFor="cmp-queue">Queue (optional)</Label><Input id="cmp-queue" value={form.queue} onChange={set('queue')} /></div>
          <div className="grid gap-1.5"><Label htmlFor="cmp-state">State (optional)</Label><Input id="cmp-state" value={form.state} onChange={set('state')} /></div></div>
        <div className="grid gap-4 md:grid-cols-2">{side('a', 'Side A')}{side('b', 'Side B')}</div>
        <fieldset className="grid gap-3 rounded-lg border p-3 sm:grid-cols-4"><legend className="px-1 text-sm font-medium">Attributes (optional, both sides)</legend>
          {attrs.map((p, i) => <div key={i} className="contents">
            <div className="grid gap-1.5"><Label htmlFor={`cmp-ak${i}`}>Attribute name {i + 1}</Label><Input id={`cmp-ak${i}`} data-testid={`compare-attr-key-${i}`} autoComplete="off" value={p.key} onChange={setAttr(i, 'key')} /></div>
            <div className="grid gap-1.5"><Label htmlFor={`cmp-av${i}`}>Value {i + 1}</Label><Input id={`cmp-av${i}`} data-testid={`compare-attr-value-${i}`} autoComplete="off" value={p.value} onChange={setAttr(i, 'value')} /></div></div>)}</fieldset>
        <div><Button type="submit" data-testid="compare-go" disabled={!form.name || filtered?.status === 'loading'}>Compare</Button></div></form></CardContent></Card>
      {filtered?.status === 'error' && <p className="text-sm text-destructive" data-testid="compare-attr-error">The filter was not accepted: <code>{filtered.code}</code></p>}
      {filtered?.data && <p className="text-sm text-muted-foreground" data-testid="compare-attr-note">Only runs with the attributes given. Compare again without them to see all runs.</p>}
      {!filtered && query.name && !comparison && <p className="text-sm text-muted-foreground" data-testid="compare-none">That comparison was not accepted. Check the dates and versions.</p>}
      {comparison && <div className="grid gap-6">
        <div className="grid gap-4 sm:grid-cols-3"><Delta label="completion rate" value={comparison.completionRateDelta} format={(v) => `${(v * 100).toFixed(1)} pt`} />
          <Delta label="p50 duration" value={comparison.durationP50DeltaMs} percent={comparison.durationP50DeltaPercent} format={(v) => duration(Math.abs(v))} lowerIsBetter />
          <Delta label="p95 duration" value={comparison.durationP95DeltaMs} percent={comparison.durationP95DeltaPercent} format={(v) => duration(Math.abs(v))} lowerIsBetter /></div>
        <div className="grid gap-6 lg:grid-cols-2"><Side title="Side A" figures={comparison.a} base={base} testId="side-a" /><Side title="Side B" figures={comparison.b} base={base} testId="side-b" /></div>
        {(comparison.notes ?? []).length > 0 && <ul className="grid gap-1 text-sm text-muted-foreground" data-testid="compare-notes">{comparison.notes.map((n) => <li key={n}>{NOTES[n] ?? n}</li>)}</ul>}
        {comparison.steps && <StepAlignment steps={comparison.steps} />}
        <p className="text-xs text-muted-foreground">Read at {new Date(comparison.observedAt).toLocaleTimeString()}. Counts are exact; durations are of completed runs only.</p></div>}
    </Layout>
  )
}
