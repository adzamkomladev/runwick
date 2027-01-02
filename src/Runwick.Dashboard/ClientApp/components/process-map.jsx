import { StepLink } from './step-link'
import { IconCheck, IconCircleDashed, IconClock, IconAlertTriangle, IconStack2 } from '@tabler/icons-react'
import { memo, useEffect, useRef, useState } from 'react'
import { duration } from './timeline'
import { buildGraph, isClosed, WAIT_LABEL } from './workflow'

// Draw the recorded edges against the boxes after text wrapping and responsive layout.
// Missing predecessors on another page never get a guessed connection.
function Edges({ board, columns, dashed = false }) {
  const [lines, setLines] = useState([])
  useEffect(() => {
    const root = board.current
    const draw = () => {
      const area = root.getBoundingClientRect()
      const boxes = new Map([...root.querySelectorAll('[data-node]')].map(el => [el.dataset.node, el.getBoundingClientRect()]))
      const paths = []
      for (const column of columns) for (const node of column) {
        const to = boxes.get(node.id)
        for (const dep of node.after) {
          const from = boxes.get(dep.id)
          if (!from || !to) continue
          const across = from.right < to.left && from.bottom > to.top
          const x = (across ? from.right : from.left + from.width / 2) - area.left
          const y = (across ? from.top + from.height / 2 : from.bottom) - area.top
          const u = (across ? to.left : to.left + to.width / 2) - area.left
          const v = (across ? to.top + to.height / 2 : to.top) - area.top
          const mid = across ? (x + u) / 2 : (y + v) / 2
          paths.push(across ? `M${x} ${y} C${mid} ${y} ${mid} ${v} ${u} ${v}` : `M${x} ${y} C${x} ${mid} ${u} ${mid} ${u} ${v}`)
        }
      }
      setLines(paths)
    }
    const observer = new ResizeObserver(draw)
    observer.observe(root)
    root.querySelectorAll('[data-node]').forEach(el => observer.observe(el))
    draw()
    return () => observer.disconnect()
  }, [board, columns])
  return <svg data-testid={dashed ? 'pattern-lines' : 'map-lines'} strokeDasharray={dashed ? '5 5' : undefined} aria-hidden className="pointer-events-none absolute inset-0 size-full text-primary/55" fill="none" stroke="currentColor" strokeWidth="2">
    {lines.map((d, i) => <path key={i} d={d} />)}
  </svg>
}

function StepBox({ child, url, selected, waitAction }) {
  const s = child.step
  if (s.wait) {
    const w = s.wait
    const name = w.eventName ?? WAIT_LABEL[w.kind] ?? w.kind
    if (w.state) return <div data-testid="map-closed-wait" className="grid gap-1.5 rounded-xl border bg-card p-3">
      <b className="wrap-anywhere">{name}</b>
      <span className="flex items-center gap-1"><IconClock aria-hidden className="size-4" />{w.state.replaceAll('_', ' ')}</span>
      {w.resolvedAt && <span className="text-xs text-muted-foreground">{duration(Date.parse(w.resolvedAt) - Date.parse(w.createdAt))}</span>}
    </div>
    const action = waitAction?.(w)
    const Box = action ? 'button' : 'div'
    return <Box data-testid="map-wait" onClick={action?.open} className="relative grid w-full gap-1.5 rounded-xl border border-primary bg-accent p-3 text-left focus-visible:ring-2 focus-visible:ring-ring">
      <b className="wrap-anywhere">{name}</b>
      <span className="flex items-center gap-1"><IconClock aria-hidden className="size-4" />Waiting</span>
      <span className="text-xs">{w.dueAt ? 'Until ' + new Date(w.dueAt).toLocaleString() : 'No deadline'}</span>
      {action && <span className="font-medium underline underline-offset-4">{action.label}</span>}
    </Box>
  }
  const failed = s.state === 'failed'
  const succeeded = s.state === 'succeeded'
  const Icon = failed ? IconAlertTriangle : succeeded ? IconCheck : IconCircleDashed
  const tone = failed ? 'text-destructive' : succeeded ? 'text-primary' : 'text-muted-foreground'
  return <StepLink href={url + '/steps/' + encodeURIComponent(s.stepId)} data-testid="map-step"
    aria-current={selected === s.stepId ? 'step' : undefined}
    className="grid min-w-0 gap-1.5 rounded-xl border bg-card p-3 text-left shadow-sm transition-colors hover:border-primary focus-visible:ring-2 focus-visible:ring-ring aria-[current=step]:ring-2 aria-[current=step]:ring-primary">
    <span className="font-semibold wrap-anywhere">{child.label}<span className="sr-only whitespace-pre">, </span></span>
    <span className={`flex items-center gap-1 ${tone}`}><Icon className="size-4" aria-hidden />{s.state}<span className="sr-only whitespace-pre">, </span></span>
    <span className="text-xs text-muted-foreground">{s.kind}{s.completedAt && ' · ' + duration(Date.parse(s.completedAt) - Date.parse(s.createdAt))}</span>
  </StepLink>
}

// A renewal reports names and IDs only. A body can finish between the run and step reads.
export function liveSteps(run, items) {
  if (run.run.state !== 'running') return []
  return Object.entries(run.runningSteps ?? {}).filter(([id]) => !items.some(s => s.stepId === id && s.state !== 'pending'))
}

function ParallelSteps({ node, selected, url, waitAction }) {
  const failed = node.children.filter(c => c.step.state === 'failed').length
  const containsSelection = node.children.some(c => c.step.stepId === selected)
  const group = useRef(null)
  useEffect(() => {
    // Deep links open their group. Returning to the map must leave the
    // selected link visible for keyboard focus.
    if (containsSelection) group.current.open = true
  }, [containsSelection, selected])
  return <details ref={group} className="min-w-0 rounded-xl border bg-card p-3">
    <summary className="cursor-pointer wrap-anywhere" data-testid="parallel-summary">
      <IconStack2 aria-hidden className="mr-1 inline size-4" />{node.label} × {node.children.length}
      {failed > 0 && <span className="block font-medium text-destructive">{failed} failed</span>}
    </summary>
    <div className="mt-2 grid max-h-80 gap-2 overflow-y-auto p-1">
      {node.children.map(c => <StepBox key={c.id} child={c} url={url} selected={selected} waitAction={waitAction} />)}
    </div>
  </details>
}

// Clock-only polls reuse the held run and step props. Keep the existing layout
// and ResizeObserver until map data, permissions or selection change.
export const ProcessMap = memo(function ProcessMap({ run, items, url, selected, more, waitAction }) {
  const board = useRef(null)
  const activity = liveSteps(run, items)
  const history = run.waitHistory
  const waits = [...(history?.waits ?? []), ...run.openWaits]
  const nodes = [...items.filter(s => !activity.some(([id]) => id === s.stepId)), ...waits.map(wait => ({
    stepId: wait.waitId, name: wait.eventName ?? wait.kind, state: wait.state ?? 'waiting', dependsOn: wait.dependsOn, wait,
  }))].map(s => history?.dependencies[s.stepId] ? { ...s, dependsOn: history.dependencies[s.stepId] } : s)
  const recorded = buildGraph(nodes, 4)
  const columns = recorded ?? nodes.map(s => [{ id: s.stepId, after: [], children: [{ id: s.stepId, label: s.name, step: s }] }])
  const closed = isClosed(run.run.state)
  if (closed && recorded && !more) {
    const predecessors = new Set(recorded.flat().flatMap(n => n.after))
    columns.push([{ id: 'end', end: true, after: recorded.flat().filter(n => !predecessors.has(n)) }])
  }
  return <section aria-label="Run map" data-testid="process-map" className="@container min-w-0 overflow-hidden rounded-xl border bg-muted/30 text-sm">
    <div ref={board} className="relative flex flex-col items-center justify-center gap-7 p-5 @2xl:flex-row @2xl:flex-wrap">
      <Edges board={board} columns={columns} />
      {columns.map(col => <div key={col[0].id} className={`relative grid w-full min-w-0 gap-3 @2xl:w-40 ${col.length === 2 ? '@min-[18rem]:grid-cols-2 @2xl:grid-cols-1' : ''}`}>
        {col.map(n => <div key={n.id} data-node={n.id} className="grid min-w-0 gap-2">
          {n.end ? <span data-testid="map-end" className="rounded-full border bg-card px-4 py-2 text-center font-medium">{run.run.state}</span> : n.group ?
            <ParallelSteps node={n} url={url} selected={selected} waitAction={waitAction} />
            : n.children.map(c => <StepBox key={c.id} child={c} url={url} selected={selected} waitAction={waitAction} />)}
        </div>)}
      </div>)}
      {activity.length > 0 && <div className="relative grid w-full min-w-0 gap-2 @2xl:w-44">
        {activity.map(([id, name]) => <div data-testid="map-running" key={id} className="grid gap-1.5 rounded-xl border-2 border-primary bg-accent p-3">
          <b className="wrap-anywhere">{name}</b>
          <span className="flex items-center gap-2 text-primary"><span aria-hidden className="size-2 rounded-full bg-primary motion-safe:animate-pulse" />Running</span>
          <span className="text-xs text-muted-foreground">At last lease renewal</span>
        </div>)}
      </div>}
      {more && <span className="relative text-muted-foreground">More steps below</span>}
      {closed && !recorded && !more && <span className="relative rounded-full border bg-card px-4 py-2 font-medium">{run.run.state}</span>}
      {!items.length && !activity.length && !waits.length && !isClosed(run.run.state) && <span>No steps recorded yet.</span>}
    </div>
    {!recorded && items.length > 1 && <p className="px-5 pb-4 text-xs text-muted-foreground">Shown in recorded order. Dependency links are unavailable.</p>}
  </section>
})

export const ExpectedSteps = memo(function ExpectedSteps({ pattern, items = [], running = [], onStop, stopBefore }) {
  const board = useRef(null)
  if (!pattern) return null
  const remaining = pattern.steps.filter(s => !running.some(([, name]) => name === s.name) && !items.some(item => item.name === s.name && item.kind === s.kind))
  const id = s => JSON.stringify([s.kind, s.name])
  const nodes = remaining.map(s => ({ ...s, stepId: id(s), dependsOn: (s.after ?? []).map(id) }))
  const graph = buildGraph(nodes) ?? []
  const columns = graph.length === 1 ? graph[0].map(n => [n]) : graph
  return <section className="@container grid min-w-0 gap-3 text-sm" data-testid="expected-steps">
    <p className="text-muted-foreground">{pattern.runs
      ? `Possible steps from ${pattern.runs} recent completed ${pattern.runs === 1 ? 'run' : 'runs'} of ${pattern.name} v${pattern.version}. The path may change.`
      : 'No complete step history available for this version yet.'}</p>
    {columns.length > 0 && <div ref={board} className="relative flex flex-col items-center gap-6 @2xl:flex-row @2xl:flex-wrap">
      <Edges board={board} columns={columns} dashed />
      {columns.map(col => <div key={col[0].id} className="relative grid w-full min-w-0 gap-3 @2xl:w-44">
        {col.map(n => {
          const s = n.children[0].step
          return <div key={n.id} data-node={n.id} className="grid min-w-0 gap-1 rounded-xl border border-dashed border-muted-foreground/60 bg-card p-3">
            <b className="font-medium wrap-anywhere">{s.name}</b>
            <span className="text-xs text-muted-foreground">{s.seen} of {pattern.runs} runs · usually {duration(s.usualMs)}</span>
            {s.kind === 'step' && (stopBefore === s.name
              ? <span className="font-medium">Will stop here</span>
              : onStop && s.name.trim() && s.name.length <= 256 && !/\p{Cc}/u.test(s.name) &&
                <button type="button" className="mt-1 text-left text-xs font-medium text-primary underline underline-offset-4"
                data-testid="stop-before" onClick={() => onStop(s.name)}>Stop before this step<span className="sr-only">, {s.name}</span></button>)}
            {n.after.length > 0 && <span className="sr-only">After {n.after.map(d => d.label).join(', ')}</span>}
          </div>
        })}
      </div>)}
    </div>}
  </section>
})
