import { ExpectedSteps } from '../components/process-map'
import { Link } from '@inertiajs/react'
import { IconAlertTriangle, IconVersions } from '@tabler/icons-react'
import { Kpi, KpiStrip } from '../components/kpis'
import { duration } from '../components/timeline'
import { Badge } from '../components/ui/badge'
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '../components/ui/table'
import { Layout, StateBadge, TableCard, usePoll } from '../lib'

const LIVE = ['ready', 'running'], OPEN = ['ready', 'running', 'waiting', 'needs_attention']

/** Definitions (24 §18.3): can version 1 be retired? Counts per version, the live workers that can run it, and a warning when none can. */
export default function WorkflowDefinitions({ base, types, stats, workers, pattern }) {
  const poll = ['types', 'stats', 'workers']
  if (pattern != null) poll.push('pattern')
  const live = usePoll(poll, 10)
  const sum = (t, states, key = (c) => c.state) => stats.cells.filter((c) => c.name === t.name && c.version === t.version && states.includes(key(c))).reduce((n, c) => n + c.runs, 0)
  const oldest = (t) => Math.max(0, ...stats.cells.filter((c) => c.name === t.name && c.version === t.version && OPEN.includes(c.state)).map((c) => c.oldestAgeSeconds))
  const capable = (t) => workers?.filter((w) => w.status !== 'draining' && (w.workflows ?? []).some((x) => x.name === t.name && x.version === t.version)) ?? null
  const rows = [...types].sort((a, b) => a.name.localeCompare(b.name) || b.version - a.version)
  const stranded = rows.filter((t) => workers && t.activeRuns > 0 && capable(t).length === 0)
  return (
    <Layout heading="Definitions" live={live}>
      <KpiStrip label="Definition stats">
        <Kpi icon={IconVersions} testId="kpi-versions" label="Versions" value={rows.length} foot={`${new Set(rows.map((t) => t.name)).size} workflows`} />
        <Kpi testId="kpi-live-runs" label="Live runs" value={rows.reduce((n, t) => n + t.activeRuns, 0)} foot="Not yet ended" />
        <Kpi testId="kpi-stranded" icon={IconAlertTriangle} label="Without a worker" value={workers ? stranded.length : '—'} foot={workers ? 'Versions with live runs and no capable worker' : 'Needs Capacity.Read'} color="text-chart-3" />
        <Kpi testId="kpi-attention" label="Needing attention" value={stats.cells.filter((c) => c.state === 'needs_attention').reduce((n, c) => n + c.runs, 0)} foot="Across all versions" />
      </KpiStrip>
      {stranded.map((t) => <p key={`${t.name}@${t.version}`} role="alert" data-testid="no-worker" className="flex items-center gap-2 rounded-lg border border-warning/40 bg-warning/5 p-3 text-sm">
        <IconAlertTriangle className="size-4 shrink-0 text-warning" aria-hidden /><span><b className="font-medium">{t.name}</b> version {t.version} has {t.activeRuns} live runs pinned to it and no live worker can run it. They stay parked until a worker with this version starts.</span></p>)}
      <ExpectedSteps pattern={pattern} />
      <TableCard empty={rows.length === 0 && 'No workflow is registered or stored.'}>
        {rows.length > 0 && <Table data-testid="definitions">
          <TableHeader><TableRow className="hover:bg-transparent"><TableHead>Workflow</TableHead><TableHead>Version</TableHead><TableHead>Queue</TableHead><TableHead className="text-right">Live</TableHead><TableHead className="text-right">Waiting</TableHead>
            <TableHead className="text-right">Attention</TableHead><TableHead>Oldest open</TableHead><TableHead>Workers that can run it</TableHead><TableHead>Retire?</TableHead></TableRow></TableHeader>
          <TableBody>{rows.map((t) => {
            const c = capable(t)
            const link = (state) => `${base}/workflows?name=${encodeURIComponent(t.name)}&version=${t.version}${state ? `&state=${state}` : ''}`
            return <TableRow key={`${t.name}@${t.version}`} data-testid="definition-row">
              <TableCell className="font-medium"><Link href={link()} className="rounded-sm underline-offset-4 hover:underline">{t.name}</Link>
                <Link className="ml-3 text-xs text-primary underline" href={base + '/workflows/definitions?name=' + encodeURIComponent(t.name) + '&version=' + t.version} only={['pattern']} preserveState>View steps</Link></TableCell>
              <TableCell className="tabular-nums">{t.version}{t.newestRegistered && <Badge variant="info" className="ml-1.5">newest</Badge>}</TableCell>
              <TableCell className="text-muted-foreground">{t.queue ?? '—'}</TableCell>
              <TableCell className="text-right tabular-nums"><Link href={link('running')} className="hover:underline">{sum(t, LIVE)}</Link></TableCell>
              <TableCell className="text-right tabular-nums"><Link href={link('waiting')} className="hover:underline">{sum(t, ['waiting'])}</Link></TableCell>
              <TableCell className="text-right tabular-nums"><Link href={link('needs_attention')} className="hover:underline">{sum(t, ['needs_attention'])}</Link></TableCell>
              <TableCell className="tabular-nums">{oldest(t) ? duration(oldest(t) * 1000) : '—'}</TableCell>
              <TableCell data-testid="capable">{c === null ? <span className="text-xs text-muted-foreground">needs Capacity.Read</span>
                : c.length === 0 ? <StateBadge state="failed">none</StateBadge> : <span className="text-sm">{c.map((w) => w.hostName).join(', ')}</span>}</TableCell>
              <TableCell>{t.activeRuns === 0 ? <StateBadge state="succeeded">no live runs</StateBadge> : <span className="text-xs text-muted-foreground">{t.activeRuns} live</span>}</TableCell>
            </TableRow>
          })}</TableBody></Table>}
      </TableCard>
      <p className="text-xs text-muted-foreground">Versions are code: this page shows them and never edits them. Workers publish the versions they can run with their heartbeat.</p>
    </Layout>
  )
}
