import { Link, router, usePage } from '@inertiajs/react'
import {
  IconAlertTriangle, IconArrowDown, IconArrowRight, IconArrowUp, IconArrowsSort, IconBell, IconBolt, IconCalendarTime, IconCheck, IconChevronDown, IconChevronRight,
  IconCopy, IconDatabase, IconDeviceDesktop, IconFilter, IconGauge, IconHistory, IconLayoutDashboard, IconListDetails, IconPlayerPlay, IconLoader2, IconLogout,
  IconMoon, IconPlayerPause, IconRoute, IconSelector, IconServer2, IconSettings, IconStack2, IconStack3, IconSun, IconTrash, IconVersions, IconGitCompare, IconX,
} from '@tabler/icons-react'
import { createContext, use, useEffect, useLayoutEffect, useRef, useState, useSyncExternalStore } from 'react'
import { NOTIFICATIONS, PLACEHOLDERS } from './components/placeholders'
import {
  AlertDialog, AlertDialogCancel, AlertDialogContent, AlertDialogDescription, AlertDialogFooter, AlertDialogHeader, AlertDialogTitle,
} from './components/ui/alert-dialog'
import { Badge } from './components/ui/badge'
import { Button } from './components/ui/button'
import { Card } from './components/ui/card'
import {
  DropdownMenu, DropdownMenuContent, DropdownMenuItem, DropdownMenuRadioGroup, DropdownMenuRadioItem, DropdownMenuSegment, DropdownMenuSeparator, DropdownMenuTrigger,
} from './components/ui/dropdown-menu'
import { useQueryNav } from './components/date-range'
import { Combobox } from './components/ui/combobox'
import { Input } from './components/ui/input'
import { Label } from './components/ui/label'
import { Choice } from './components/ui/select'
import { Sidebar, SidebarContent, SidebarFooter, SidebarGroup, SidebarHeader, SidebarMenuButton, SidebarProvider, SidebarTrigger, useSidebar } from './components/ui/sidebar'
import { Sheet, SheetContent, SheetDescription, SheetFooter, SheetHeader, SheetTitle, SheetTrigger } from './components/ui/sheet'
import { TableHead } from './components/ui/table'
import { dismissToast, toast } from './components/ui/toast'
import { Tooltip, TooltipContent, TooltipTrigger } from './components/ui/tooltip'
import { cn } from './components/ui/utils'
import { createPolling } from './polling'

// The antiforgery token is in the HTML <meta>, never in page props, so it never enters history state.
export const csrf = () => document.querySelector('meta[name="runwick-csrf"]')?.content ?? ''

// Controls and reveals in flight on this page: polls wait so a refreshed revision cannot change under a submitted command.
let acting = 0

const { poll, afterPolls } = createPolling(router, () => acting > 0)

/** True while the tab is hidden (polls pause then). */
const useHidden = () => useSyncExternalStore((l) => {
  document.addEventListener('visibilitychange', l)
  return () => document.removeEventListener('visibilitychange', l)
}, () => document.hidden)

// ---- Polling interval: the viewer's choice (21 §4.1), kept in this browser; 0 = off. -----------------------------------------

const POLL_KEY = 'runwick-dashboard-poll'
export const POLL_CHOICES = [[5, '5 s'], [30, '30 s'], [60, '1 min'], [180, '3 min'], [900, '15 min'], [3600, '1 h'], [0, 'Off']]
const pollListeners = new Set()
let pollChoice = (() => {
  try {
    const v = localStorage.getItem(POLL_KEY)
    return v != null && POLL_CHOICES.some(([s]) => String(s) === v) ? Number(v) : 5
  } catch { return 5 }
})()
export const usePollChoice = () => useSyncExternalStore((l) => { pollListeners.add(l); return () => pollListeners.delete(l) }, () => pollChoice)
export const setPollChoice = (seconds) => {
  pollChoice = seconds
  try { localStorage.setItem(POLL_KEY, String(seconds)) } catch { /* not remembered */ }
  pollListeners.forEach((l) => l())
}
const pollText = (s) => (s ? `Every ${pollLabel(s)}` : 'Off (paused)')
export const pollLabel = (seconds) => POLL_CHOICES.find(([s]) => s === seconds)?.[1] ?? `${seconds} s`

/**
 * Polls the page's list props (21 §4.1): a partial reload of `only`, first page only (no cursor in the URL), one request in
 * flight, paused while the tab is hidden (one poll on becoming visible), and the interval doubles to 60 s on failure.
 * `floor` is the page's shortest interval; the viewer's choice applies above it (Off stops polling).
 * Returns the interval in seconds, 0 when polling is off, or null when this page does not poll now.
 */
export function usePoll(only, floor, onPolling) {
  const { url, component } = usePage()
  const key = only.join(',')
  const skeleton = useSkeleton()
  const choice = usePollChoice()
  const polls = !skeleton && !!floor && !!key && !new URL(url, window.location.href).searchParams.has('cursor')
  const seconds = polls && choice ? Math.max(choice, floor, 5) : 0
  useEffect(() => {
    if (!seconds) return undefined
    return poll(seconds, {
      only: key.split(','),
      // Reset only merge props. A reset forces Inertia.Net to resend even unchanged values.
      reset: component === 'Runs' ? ['jobs'] : [],
      onPolling,
    })
  }, [url, component, key, seconds, onPolling])
  return polls ? seconds : null
}

const RESULT_TOAST = 'command-result'

/**
 * One control at a time (21 §5): confirm, then post with a fresh command ID. Every result is a toast: applied, rejected, unknown
 * (with Resend: the same command ID and body, so it is applied at most once), no answer (Try again) and bulk results.
 */
export function useCommand() {
  const [state, setState] = useState(null)
  const [result, setResult] = useState(null)
  const send = (s) => {
    // The button that sent it shows a check or a cross for a moment; `after` lets a sheet close once it is applied.
    const settle = (ok) => {
      const mark = { url: s.url, ok }
      setResult(mark)
      setTimeout(() => setResult((r) => (r === mark ? null : r)), 1200)
      s.after?.(ok)
    }
    acting++
    dismissToast(RESULT_TOAST)
    setState({ ...s, status: 'sending' })
    const resend = (label) => ({ label, testId: 'again', onClick: () => send(s) })
    const failed = (code) => toast({ id: RESULT_TOAST, variant: 'error', testId: 'failed', duration: Infinity, title: `${s.label}: no answer`,
      description: <>Code <code data-testid="failed-code">{code}</code>. Nothing is known to have changed.</>, action: resend('Try again') })
    afterPolls().then(() => router.post(s.url, s.body, {
      headers: { 'X-Runwick-Csrf': csrf(), 'X-Runwick-Command-Id': s.commandId },
      preserveScroll: true,
      onSuccess: (page) => {
        const o = page.props.outcome
        settle(!o || (!!o.items && o.items.every((i) => !i.code)))
        if (!o) {
          toast({ id: RESULT_TOAST, variant: 'success', testId: 'done', title: s.label, description: s.done === 'done' ? 'Applied.' : s.done })
        } else if (o.items) {
          const bad = o.items.filter((i) => i.code)
          toast({ id: RESULT_TOAST, variant: bad.length ? 'warning' : 'success', testId: 'bulk', duration: bad.length ? Infinity : undefined, title: s.label,
            description: <span data-testid="bulk-summary">{o.items.length - bad.length} applied{bad.length > 0 && <>, {bad.length} not: {[...new Set(bad.map((i) => i.code))].map((c) => <code key={c} className="mr-1">{c}</code>)}</>}</span> })
        } else if (o.code === 'outcome_unknown') {
          toast({ id: RESULT_TOAST, variant: 'warning', testId: 'unknown', duration: Infinity, title: `${s.label}: result not known yet`,
            description: 'It may still be applied. Resend sends the same command, which is applied at most once.', action: resend('Resend') })
        } else if (['store_unavailable', 'query_budget_exceeded', 'busy'].includes(o.code)) {
          failed(o.code)
        } else {
          toast({ id: RESULT_TOAST, variant: 'error', testId: 'rejected', title: `${s.label}: not applied`,
            description: <>Code <code>{o.code}</code>{o.actualRevision != null && <> (now at revision {o.actualRevision})</>}. The page shows the current state.</> })
        }
        setState(null)
      },
      onHttpException: (response) => { settle(false); failed(response.data?.code ?? `http_${response.status}`); setState(null); return false },
      onNetworkError: () => { settle(false); failed('no_answer'); setState(null); return false },
      onFinish: () => { acting-- },
    }))
  }
  return {
    state,
    ask: (label, url, body, done = 'done') => setState({ label, url, body, done, status: 'confirm' }),
    /** Sends at once, without the confirm dialog (a form in a sheet is its own confirmation). */
    run: (label, url, body, done = 'done', after, commandId = crypto.randomUUID()) => send({ label, url, body, done, after, commandId }),
    confirm: () => send({ ...state, commandId: crypto.randomUUID() }),
    close: () => setState(null),
    bulk: (label, url, items, reason) =>
      send({ label, url, body: { items: items.map((i) => ({ ...i, commandId: crypto.randomUUID() })), reason }, done: 'done', commandId: '' }),
    /** True while this URL's command is being sent: the button that started it shows a spinner. */
    busy: (url) => state?.status === 'sending' && state.url === url,
    /** 'ok' or 'failed' for a moment after this URL's command is answered, else null. */
    result: (url) => (result?.url === url ? (result.ok ? 'ok' : 'failed') : null),
  }
}

/**
 * A button that asks for a control: a spinner while it is being sent, then a check or a cross for a moment. `pair` is the URL of
 * the twin this button replaces once applied (Pause and Resume), so the result shows on whichever of the two is on screen.
 */
export function CommandButton({ command, url, pair, onClick, icon: Icon, children, ...props }) {
  const busy = command.busy(url)
  const result = !busy && (command.result(url) || (pair && command.result(pair)))
  return (
    <Button size="sm" variant="outline" onClick={onClick} aria-busy={busy || undefined} data-result={result || undefined} {...props} disabled={busy || props.disabled}>
      {busy ? <IconLoader2 className="animate-spin" />
        : result === 'ok' ? <IconCheck key="ok" className="text-success animate-in zoom-in-50 duration-200" />
          : result === 'failed' ? <IconX key="failed" className="text-destructive animate-in zoom-in-50 duration-200" />
            : Icon && <Icon />}
      {children}
    </Button>
  )
}

/** The confirm dialog. Results arrive as toasts (useCommand). */
export function CommandBar({ command }) {
  const s = command.state
  return (
    <AlertDialog open={s?.status === 'confirm'} onOpenChange={(open) => { if (!open) command.close() }}>
      <AlertDialogContent>
        <AlertDialogHeader>
          <AlertDialogTitle>{s?.label}</AlertDialogTitle>
          <AlertDialogDescription>Checked against the revision this page shows.</AlertDialogDescription>
        </AlertDialogHeader>
        <AlertDialogFooter>
          <AlertDialogCancel>Back</AlertDialogCancel>
          <Button data-testid="confirm" onClick={command.confirm}>Confirm</Button>
        </AlertDialogFooter>
      </AlertDialogContent>
    </AlertDialog>
  )
}

/** A reveal (21 §5.1): plain fetch, the value kept in component state only and cleared on navigation. */
export function useReveal() {
  const [value, setValue] = useState(null)
  const [loading, setLoading] = useState(null)
  useEffect(() => {
    // Cleared by a real visit (another page, or a command's POST and its 303), never by a poll: polls are partial GET reloads, and
    // clearing on every 'success' hid a revealed value at the next poll.
    let real = false
    const off = [
      router.on('start', (e) => { const v = e.detail.visit; if (v.method !== 'get' || !v.only?.length) real = true }),
      router.on('success', () => { if (real) { real = false; setValue(null) } }),
    ]
    return () => off.forEach((f) => f())
  }, [])
  const reveal = async (key, url) => {
    acting++
    setLoading(key)
    try {
      const response = await fetch(url, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json', Accept: 'application/json', 'X-Runwick-Csrf': csrf() },
        body: '{}',
        credentials: 'same-origin',
        cache: 'no-store',
      })
      const body = await response.json().catch(() => ({}))
      setValue({ key, ok: response.ok, text: response.ok ? JSON.stringify(body, null, 2)
        : response.status === 410 ? 'detail expired' : `${body.code ?? 'error'} (${response.status})` })
    } catch {
      setValue({ key, ok: false, text: 'no answer' })
    } finally {
      acting--
      setLoading(null)
    }
  }
  return { value, reveal, loading, clear: () => setValue(null) }
}

/** A revealed value: formatted text (never HTML), with copy and hide. */
export function Revealed({ value, testId, onHide, title }) {
  return (
    <div className="grid animate-page-in gap-2 rounded-lg border bg-muted/40 p-3">
      <div className="flex items-center gap-2 text-xs font-medium text-muted-foreground">
        <span className="flex-1">{title}{!value.ok && ' (not shown)'}</span>
        {value.ok && <CopyButton value={value.text} label={`Copy ${title.toLowerCase()}`} />}
        <Button size="icon-sm" variant="ghost" onClick={onHide} aria-label={`Hide ${title.toLowerCase()}`}><IconX /></Button>
      </div>
      <pre data-testid={testId} className={cn('max-h-96 overflow-auto font-mono text-xs break-all whitespace-pre-wrap', !value.ok && 'text-destructive')}>{value.text}</pre>
    </div>
  )
}

// ---- Theme: light, dark or the system setting; the choice is kept in this browser only. -------------------------------------

const THEME_KEY = 'runwick-dashboard-theme'
const themeListeners = new Set()
const readTheme = () => { try { return localStorage.getItem(THEME_KEY) ?? 'system' } catch { return 'system' } }
const darkQuery = window.matchMedia('(prefers-color-scheme: dark)')
export function applyTheme() {
  const theme = readTheme()
  document.documentElement.classList.toggle('dark', theme === 'dark' || (theme === 'system' && darkQuery.matches))
}
darkQuery.addEventListener('change', applyTheme)
function setTheme(theme) {
  try { localStorage.setItem(THEME_KEY, theme) } catch { /* private mode: the choice lasts until reload */ }
  applyTheme()
  themeListeners.forEach((l) => l())
}

const THEMES = [['light', 'Light', IconSun], ['system', 'System', IconDeviceDesktop], ['dark', 'Dark', IconMoon]]

// ---- Notifications: recent failures, scaling changes and paused queues since the last look (unread state in this browser). ----

const SEEN_KEY = 'runwick-dashboard-seen'
const readSeen = () => { try { return JSON.parse(localStorage.getItem(SEEN_KEY)) ?? {} } catch { return {} } }

const notificationItems = (n) => [
  ...(n?.failed ?? []).map((f) => ({ key: `f${f.jobId}`, kind: 'failed', at: f.at, title: f.jobName, text: `failed on ${f.queue}`, href: `/runs/${f.jobId}` })),
  ...(n?.scaling ?? []).map((e) => ({ key: `s${e.eventId}`, kind: 'scaling', at: e.at, title: e.pool, text: `target ${e.oldTarget} → ${e.newTarget}`, href: '/scaling' })),
  ...(n?.paused ?? []).map((q) => ({ key: `p${q.name}@${q.revision}`, kind: 'paused', at: null, title: q.name, text: 'queue paused', href: '/queues' })),
  ...(n?.attention ?? []).map((w) => ({ key: `w${w.runId}`, kind: 'attention', at: w.at, title: w.name,
    text: w.cleanupState === 'failed' ? `cleanup ran out of retries on ${w.queue}` : `needs attention on ${w.queue}`, href: `/workflows/${w.runId}` })),
].sort((a, b) => (b.at ? Date.parse(b.at) : Infinity) - (a.at ? Date.parse(a.at) : Infinity))

function useNotifications() {
  const { props: { notifications: n }, rescuedProps } = usePage()
  const choice = usePollChoice()
  useEffect(() => { // the prop is deferred and kept for a minute; refresh it while the tab is visible, at most each minute
    if (!choice) return undefined
    return poll(Math.max(choice, 60), { only: ['notifications'], notifications: true })
  }, [choice])
  const [seen, setSeen] = useState(readSeen)
  const at = seen.at ? Date.parse(seen.at) : 0
  const items = notificationItems(n)
  const unread = (i) => (i.at ? Date.parse(i.at) > at : !(seen.paused ?? []).includes(i.key))
  const markSeen = () => {
    const next = { at: new Date().toISOString(), paused: items.filter((i) => i.kind === 'paused').map((i) => i.key) }
    try { localStorage.setItem(SEEN_KEY, JSON.stringify(next)) } catch { /* not remembered */ }
    setSeen(next)
  }
  return { loaded: n !== undefined || !!rescuedProps?.includes('notifications'), items, unread, count: items.filter(unread).length, markSeen }
}

const KIND = { failed: [IconAlertTriangle, 'text-destructive'], scaling: [IconGauge, 'text-primary'], paused: [IconPlayerPause, 'text-warning'], attention: [IconRoute, 'text-destructive'] }

/** The notifications list, in a sheet opened from the account menu; closing it marks everything seen. */
function NotificationsSheet({ open, onOpenChange, notes }) {
  const { base } = usePage().props
  const { loaded, items, unread, markSeen } = notes
  return (
    <Sheet open={open} onOpenChange={(o) => { onOpenChange(o); if (!o) markSeen() }}>
      <SheetContent side="right" className="gap-0 p-0" data-testid="notifications-panel">
        <SheetHeader className="border-b"><SheetTitle>Notifications</SheetTitle><SheetDescription>The last 24 hours</SheetDescription></SheetHeader>
        {!loaded ? <SkeletonScope><NotificationList items={notificationItems(NOTIFICATIONS)} base={base} unread={() => false} /></SkeletonScope>
          : items.length === 0 ? <p className="px-3 py-12 text-center text-sm text-muted-foreground">Nothing new.</p>
            : <div className="fade-y min-h-0 flex-1 overflow-y-auto animate-page-in"><NotificationList items={items} base={base} unread={unread} onPick={() => onOpenChange(false)} /></div>}
      </SheetContent>
    </Sheet>
  )
}

function NotificationList({ items, base, unread, onPick }) {
  return (
    <ul className="p-2">{items.map((i) => {
      const [Icon, tone] = KIND[i.kind]
      return (
        <li key={i.key}>
          <Link href={base + i.href} onClick={onPick} className="flex items-start gap-3 rounded-md px-2.5 py-2.5 text-sm press outline-none hover:bg-accent focus-visible:ring-[3px] focus-visible:ring-ring/50">
            <Icon aria-hidden className={cn('mt-0.5 size-4 shrink-0', tone)} />
            <span className="grid min-w-0 flex-1"><span className="truncate font-medium">{i.title}</span><span className="text-xs text-muted-foreground">{i.text}{i.at && <> · {relativeTime(i.at)}</>}</span></span>
            {unread(i) && <span aria-label="new" className="mt-1.5 size-1.5 shrink-0 rounded-full bg-highlight ring-2 ring-highlight/30" />}
          </Link>
        </li>
      )
    })}</ul>
  )
}

const relativeTime = (iso) => {
  const s = Math.max(0, (Date.now() - Date.parse(iso)) / 1000)
  return s < 60 ? 'just now' : s < 3600 ? `${Math.round(s / 60)} min ago` : `${Math.round(s / 3600)} h ago`
}

// ---- Layout -----------------------------------------------------------------------------------------------------------------

const PAGES_BY_KEY = {
  overview: ['overview', 'Overview', '/overview', IconLayoutDashboard, ['Overview']],
  store: ['store', 'Store', '/store', IconDatabase, ['Store']],
  runs: ['runs', 'Runs', '', IconPlayerPlay, ['Runs', 'Run']],
  jobs: ['jobs', 'Jobs', '/jobs', IconListDetails, ['Jobs', 'Job']],
  queues: ['queues', 'Queues', '/queues', IconStack2, ['Queues', 'Queue']],
  workers: ['workers', 'Workers', '/workers', IconServer2, ['Workers', 'Worker']],
  pools: ['pools', 'Pools', '/pools', IconStack3, ['Pools', 'Pool']],
  schedules: ['schedules', 'Schedules', '/schedules', IconCalendarTime, ['Schedules', 'Schedule']],
  scaling: ['scaling', 'Scaling', '/scaling', IconGauge, ['Scaling']],
  workflows: ['workflows', 'Workflows', '/workflows', IconRoute, ['Workflows', 'WorkflowRun']],
  workflowDefinitions: ['workflowDefinitions', 'Definitions', '/workflows/definitions', IconVersions, ['WorkflowDefinitions']],
  workflowCompare: ['workflowCompare', 'Compare', '/workflows/compare', IconGitCompare, ['WorkflowCompare']],
  audit: ['audit', 'Audit', '/audit', IconHistory, ['Audit']],
  retention: ['retention', 'Retention', '/retention', IconTrash, ['Retention']],
  settings: ['settings', 'Settings', '/settings', IconSettings, ['Settings']],
}
const PRIMARY = ['overview', 'workflows', 'jobs', 'queues', 'schedules', 'workers']
const SYSTEM = ['store', 'pools', 'scaling', 'audit', 'retention', 'settings']
const SECTIONS = { jobs: ['jobs', 'runs'], workflows: ['workflows', 'workflowDefinitions', 'workflowCompare'] }
const TITLES = Object.fromEntries(Object.values(PAGES_BY_KEY).flatMap(([, label, , , pages]) => pages.map((c) => [c, label])))
const matches = (key, component) => PAGES_BY_KEY[key][4].includes(component)

function SectionTabs({ component }) {
  const { base, can } = usePage().props
  const section = Object.values(SECTIONS).find((keys) => keys.some((key) => matches(key, component)))
  if (!section) return null
  return (
    <nav aria-label="Section" className="flex gap-4 border-b text-sm">
      {section.filter((key) => can[key]).map((key) => {
        const [, label, path] = PAGES_BY_KEY[key]
        return <Link key={key} href={base + path} data-testid={`tab-${key}`} aria-current={matches(key, component) ? 'page' : undefined}
          className="border-b-2 border-transparent pb-2 text-muted-foreground hover:text-foreground aria-[current]:border-primary aria-[current]:text-foreground">{label}</Link>
      })}
    </nav>
  )
}

function Nav({ target }) {
  const { component: current, props: { base, can } } = usePage()
  const component = target ?? current
  const [open, setOpen] = useState(() => SYSTEM.some((key) => matches(key, current)))
  const links = (keys) => keys.filter((key) => can[key]).map((key) => {
    const [, label, path, Icon] = PAGES_BY_KEY[key]
    return (
      <SidebarMenuButton key={key} asChild active={(SECTIONS[key] ?? [key]).some((k) => matches(k, component))} tooltip={label}>
        <Link href={base + path} prefetch cacheFor="10s" data-testid={`nav-${key}`}><Icon aria-hidden /><span>{label}</span></Link>
      </SidebarMenuButton>
    )
  })
  return (
    <nav data-testid="nav" aria-label="Dashboard" className="grid gap-3">
      <SidebarGroup>{links(PRIMARY)}</SidebarGroup>
      {SYSTEM.some((key) => can[key]) && <div className="border-t pt-2">
        <SidebarGroup>
          <SidebarMenuButton tooltip="System" data-testid="system" aria-expanded={open} aria-label="System" onClick={() => setOpen(!open)}>
            <IconChevronDown aria-hidden className={open ? '' : '-rotate-90'} /><span>System</span>
          </SidebarMenuButton>
          {open && links(SYSTEM)}
        </SidebarGroup>
      </div>}
    </nav>
  )
}

function Brand() {
  const { title } = usePage().props
  return (
    <div className="flex h-9 items-center gap-2.5 px-0.5">
      <span className="grid size-8 shrink-0 place-items-center rounded-lg bg-midnight-violet-950 text-highlight ring-1 ring-midnight-violet-800 dark:bg-highlight dark:text-midnight-violet-950 dark:ring-0">
        <IconBolt className="size-4.5" aria-hidden />
      </span>
      <span className="whitespace-nowrap font-semibold tracking-tight transition-opacity duration-150 group-data-[sidebar=collapsed]/sidebar:opacity-0" data-testid="title">{title}</span>
    </div>
  )
}

const Avatar = ({ name, className }) => (
  <span aria-hidden className={cn('grid size-8 shrink-0 place-items-center rounded-lg bg-primary/15 text-xs font-semibold text-primary dark:bg-primary/20', className)}>{initials(name)}</span>
)

/**
 * The footer: one account button (who is signed in) that opens a menu with notifications, settings, the theme switch and
 * sign out. In the icon rail only the avatar shows; a dot on it says there are unread notifications.
 */
function Footer() {
  const { user, userDetail, signOut, can, base } = usePage().props
  const { open, mobile } = useSidebar()
  const theme = useSyncExternalStore((l) => { themeListeners.add(l); return () => themeListeners.delete(l) }, readTheme)
  const notes = useNotifications()
  const [sheet, setSheet] = useState(false)
  const sheetNext = useRef(false) // open the sheet only once the menu has closed, so the two modal layers never overlap
  const rail = !open && !mobile
  return (
    <>
      <DropdownMenu>
        <DropdownMenuTrigger asChild>
          <button type="button" data-testid="account" aria-label={notes.count ? `Account, ${notes.count} new notifications` : 'Account'}
            className={cn('flex w-full min-w-0 items-center gap-2.5 rounded-lg bg-sidebar-accent/60 p-1.5 text-left outline-none ring-1 ring-sidebar-border press hover:bg-sidebar-accent focus-visible:ring-[3px] focus-visible:ring-ring/50 data-[state=open]:bg-sidebar-accent', rail && 'justify-center bg-transparent p-1 ring-0')}>
            <span className="relative">
              <Avatar name={user} />
              {notes.count > 0 && <span data-testid="unread" className="absolute -top-1 -right-1 size-2.5 rounded-full bg-highlight ring-2 ring-sidebar" />}
            </span>
            <span className={cn('grid min-w-0 flex-1 leading-tight', rail && 'sr-only')}>
              <span className="truncate text-sm font-medium" data-testid="user">{user}</span>
              {userDetail && <span className="truncate text-xs text-muted-foreground">{userDetail}</span>}
            </span>
            {!rail && <IconSelector aria-hidden className="size-4 shrink-0 text-muted-foreground" />}
          </button>
        </DropdownMenuTrigger>
        <DropdownMenuContent side={mobile ? 'top' : 'right'} align="end" sideOffset={mobile ? 6 : 10} className="w-64 rounded-xl p-0 shadow-lg" data-testid="account-menu"
          onCloseAutoFocus={(e) => { if (sheetNext.current) { sheetNext.current = false; e.preventDefault(); setSheet(true) } }}>
          <div className="flex items-center gap-2.5 p-2.5">
            <Avatar name={user} />
            <span className="grid min-w-0 leading-tight"><span className="truncate text-sm font-semibold">{user}</span>
              {userDetail && <span className="truncate text-xs text-muted-foreground">{userDetail}</span>}</span>
          </div>
          <DropdownMenuSeparator className="mx-0 my-0" />
          <div className="p-1">
            <DropdownMenuItem data-testid="notifications" onSelect={() => { sheetNext.current = true }}>
              <IconBell />Notifications
              {notes.count > 0 && <span className="ml-auto grid h-5 min-w-5 place-items-center rounded-full bg-highlight px-1.5 text-[0.6875rem] font-semibold text-highlight-foreground tabular-nums">{notes.count > 9 ? '9+' : notes.count}</span>}
            </DropdownMenuItem>
            {can.settings && <DropdownMenuItem asChild><Link href={`${base}/settings`} data-testid="account-settings"><IconSettings />Settings</Link></DropdownMenuItem>}
          </div>
          <DropdownMenuSeparator className="mx-0 my-0" />
          <div className="flex items-center justify-between gap-2 py-1.5 pr-1.5 pl-3">
            <span className="text-sm">Theme</span>
            <DropdownMenuRadioGroup value={theme} onValueChange={setTheme} aria-label="Theme" className="flex items-center gap-0.5 rounded-full bg-muted p-0.5" data-testid="theme">
              {THEMES.map(([v, label, I]) => <DropdownMenuSegment key={v} value={v} aria-label={label} title={label} data-testid={`theme-${v}`} onSelect={(e) => e.preventDefault()}><I /></DropdownMenuSegment>)}
            </DropdownMenuRadioGroup>
          </div>
          {signOut && <>
            <DropdownMenuSeparator className="mx-0 my-0" />
            <form method="post" action={signOut} className="p-1">
              <DropdownMenuItem asChild><button type="submit" className="w-full" data-testid="sign-out"><IconLogout />Log out</button></DropdownMenuItem>
            </form>
          </>}
        </DropdownMenuContent>
      </DropdownMenu>
      <NotificationsSheet open={sheet} onOpenChange={setSheet} notes={notes} />
    </>
  )
}

/**
 * The Live pill and the polling interval beside it: "Live · 5 s" with a pulsing dot while the page polls, "Paused" while the tab
 * is hidden, "Off" when the viewer turned polling off; nothing when the page does not poll now.
 */
function LiveIndicator({ seconds }) {
  const hidden = useHidden()
  const choice = usePollChoice()
  if (seconds == null) return null
  const on = seconds > 0 && !hidden
  return (
    <div className="flex items-center gap-1.5">
      <Tooltip>
        <TooltipTrigger asChild>
          <span tabIndex={0} data-testid="live" className="inline-flex h-7 items-center gap-2 rounded-full border bg-card px-2.5 text-xs font-medium text-muted-foreground outline-none focus-visible:ring-[3px] focus-visible:ring-ring/50">
            <span className={cn('size-2 rounded-full', on ? 'animate-live bg-highlight' : 'bg-muted-foreground/50')} />
            {!seconds ? 'Off' : hidden ? 'Paused' : <span>Live <span className="tabular-nums text-muted-foreground/80">· {pollLabel(seconds)}{seconds !== choice && <span data-testid="live-min"> min</span>}</span></span>}
          </span>
        </TooltipTrigger>
        <TooltipContent>{!seconds ? 'Polling is off; reload the page to refresh.' : hidden ? 'Polling pauses while this tab is hidden.'
          : `Refreshes every ${pollLabel(seconds)}${seconds !== choice ? ' (this page\'s shortest interval)' : ''}; this is not a push channel.`}</TooltipContent>
      </Tooltip>
      {/* A menu, not a Select: Radix Select renders a hidden native <select> on first render, and WebKit (bug 322934) reports a
          style-src-attr CSP violation each time a <select> is created, so a Select in the layout flagged every page. */}
      <DropdownMenu>
        <DropdownMenuTrigger aria-label="Polling interval" data-testid="poll-interval" className="group/select flex h-7 items-center gap-1 whitespace-nowrap rounded-full border border-input bg-card px-2.5 text-xs shadow-xs outline-none focus-visible:border-ring focus-visible:ring-[3px] focus-visible:ring-ring/50">
          {pollText(choice)}<IconChevronDown aria-hidden className="size-4 opacity-50 transition-transform duration-200 group-data-[state=open]/select:rotate-180" />
        </DropdownMenuTrigger>
        <DropdownMenuContent align="end">
          <DropdownMenuRadioGroup value={String(choice)} onValueChange={(v) => setPollChoice(Number(v))}>
            {POLL_CHOICES.map(([s]) => <DropdownMenuRadioItem key={s} value={String(s)} data-testid={`poll-${s}`}>{pollText(s)}</DropdownMenuRadioItem>)}
          </DropdownMenuRadioGroup>
        </DropdownMenuContent>
      </DropdownMenu>
    </div>
  )
}

const initials = (name) => (name ?? '?').trim().split(/\s+/).slice(0, 2).map((w) => [...w][0] ?? '').join('').toUpperCase()

// ---- Skeletons: the real page rendered with stand-in props, every text run drawn as a bar (app.css .skeleton) --------------------

const SkeletonContext = createContext(false)
/** True inside a skeleton: pages and hooks skip side effects (polling) there. */
export const useSkeleton = () => use(SkeletonContext)

let PAGES = {}
/** The page components by name (app.jsx), so a navigation can draw the target page's skeleton. */
export const registerPages = (pages) => { PAGES = pages }

// The props each page last rendered with, in this tab's memory only: a revisit's skeleton then has the same rows and sizes. One
// visit's props replace the previous visit's; within a visit, props that arrive later (deferred, on demand) are added.
const lastProps = {}
const remember = (component, url, props) => {
  const defined = Object.fromEntries(Object.entries(props).filter(([, v]) => v !== undefined))
  const prev = lastProps[component]
  lastProps[component] = prev?.url === url ? { ...prev.props, ...defined } : defined
  lastProps[component] = { url, props: lastProps[component] }
}
/** Stand-in props for a page: its last props in this tab, else a placeholder of the right shape. */
export const standIn = (component, shared) => ({ ...shared, ...PLACEHOLDERS[component]?.(), ...lastProps[component]?.props })

/** Wraps stand-in content: inert, hidden from assistive tech (one "Loading" label instead), drawn as a skeleton. */
export function SkeletonScope({ className, children }) {
  return (
    <div className={cn('skeleton', className)} data-skeleton aria-busy="true">
      <span className="sr-only">Loading</span>
      <div inert aria-hidden="true" className="contents"><SkeletonContext value>{children}</SkeletonContext></div>
    </div>
  )
}

const ROUTES = [[/^\/workflows\/?$/, 'Workflows'], [/^\/workflows\/definitions$/, 'WorkflowDefinitions'], [/^\/workflows\/compare$/, 'WorkflowCompare'],
  [/^\/workflows\/[^/]+(?:\/steps\/[^/]+)?$/, 'WorkflowRun'], [/^\/?$/, 'Runs'], [/^\/runs\/?$/, 'Runs'], [/^\/runs\/[^/]+$/, 'Run'], [/^\/jobs\/?$/, 'Jobs'], [/^\/jobs\/[^/]+$/, 'Job'], [/^\/overview$/, 'Overview'], [/^\/queues$/, 'Queues'], [/^\/workers$/, 'Workers'],
  [/^\/queues\/[^/]+$/, 'Queue'], [/^\/workers\/[^/]+$/, 'Worker'], [/^\/pools$/, 'Pools'], [/^\/pools\/[^/]+$/, 'Pool'], [/^\/schedules\/[^/]+$/, 'Schedule'],
  [/^\/schedules$/, 'Schedules'], [/^\/scaling$/, 'Scaling'], [/^\/audit$/, 'Audit'], [/^\/retention$/, 'Retention'], [/^\/settings$/, 'Settings'], [/^\/store$/, 'Store']]

/** The page a slow page visit is going to: set 150 ms after the visit starts (not polls, controls or partial reloads) until it ends. */
function useNavigatingTo(base) {
  const [target, setTarget] = useState(null)
  useEffect(() => {
    let timer = 0
    const navigation = (v) => v.method === 'get' && !v.async && !v.only?.length
    const off = [
      router.on('start', (e) => {
        const v = e.detail.visit
        if (!navigation(v)) return
        clearTimeout(timer)
        const path = v.url.pathname.startsWith(base) ? v.url.pathname.slice(base.length) : null
        const name = path != null && ROUTES.find(([re]) => re.test(path))?.[1]
        if (name) timer = setTimeout(() => setTarget(name), 150)
      }),
      // A poll or deferred prop can finish while the full visit is still pending.
      router.on('finish', (e) => {
        if (!navigation(e.detail.visit)) return
        clearTimeout(timer)
        setTarget(null)
      }),
    ]
    return () => { clearTimeout(timer); off.forEach((f) => f()) }
  }, [base])
  return target
}

const LiveContext = createContext(null)

export function Layout(props) {
  const setLive = use(LiveContext)
  const skeleton = useSkeleton()
  useLayoutEffect(() => {
    if (!skeleton) setLive(props.live)
  }, [setLive, skeleton, props.live])
  return <LayoutBody {...props} />
}

// Inertia keeps this frame mounted while swapping page components. Only the
// page below the header is replaced, including during slow navigation.
export function DashboardFrame({ children }) {
  const { component, url, props: pageProps } = usePage()
  const [live, setLive] = useState(null)
  useEffect(() => { remember(component, url, pageProps) }, [component, url, pageProps])
  const target = useNavigatingTo(pageProps.base)
  const Target = target && PAGES[target]
  return (
    <SidebarProvider>
      <Sidebar label="Dashboard">
        <SidebarHeader><Brand /></SidebarHeader>
        <SidebarContent data-testid="nav-scroll"><Nav target={target} /></SidebarContent>
        <SidebarFooter><Footer /></SidebarFooter>
      </Sidebar>
      <div className="flex min-w-0 flex-1 flex-col">
        <header className="sticky top-0 z-30 flex h-14 items-center gap-2 border-b bg-background/80 px-3 backdrop-blur-md md:px-5">
          <SidebarTrigger />
          <span aria-hidden className="h-5 w-px bg-border" />
          <p className="min-w-0 truncate text-sm text-muted-foreground"><span className="hidden sm:inline">Runwick / </span><span className="font-medium text-foreground">{TITLES[target ?? component] ?? component}</span></p>
          <div className="flex-1" />
          <LiveIndicator seconds={target ? null : live} />
        </header>
        <main className="mx-auto grid w-full max-w-[96rem] min-w-0 flex-1 grid-cols-[minmax(0,1fr)] content-start gap-6 p-4 md:p-6">
          <SectionTabs component={target ?? component} />
          <LiveContext value={setLive}>{Target ? <SkeletonScope className="grid min-w-0 grid-cols-1 gap-6"><Target {...standIn(target, pageProps)} /></SkeletonScope>
            : <div key={component} className="grid min-w-0 grid-cols-1 animate-page-in gap-6">{children}</div>}</LiveContext>
        </main>
      </div>
    </SidebarProvider>
  )
}

/** The page itself: heading, actions, notice and content. The same markup for the page and for its skeleton. */
function LayoutBody({ heading, description, actions, children }) {
  const { notice } = usePage().props
  const skeleton = useSkeleton()
  return (
    <>
      <div className="flex flex-wrap items-end justify-between gap-3">
        <div className="grid min-w-0 grid-cols-1 gap-1">
          <h1 className="truncate text-2xl font-semibold tracking-tight">{heading}</h1>
          {description && <p className="text-sm text-muted-foreground">{description}</p>}
        </div>
        {actions && <div className="flex flex-wrap items-center gap-2">{actions}</div>}
      </div>
      {notice && !skeleton && <p className="flex items-center gap-2 rounded-lg border border-warning/40 bg-warning/5 p-3 text-sm" data-testid="notice">
        <IconAlertTriangle className="size-4 shrink-0 text-warning" />
        {notice === 'invalid_cursor' ? 'That page link expired or is not valid; showing the first page.' : <span>The filter was not accepted: <code>{notice}</code></span>}
      </p>}
      {children}
    </>
  )
}

// ---- Small pieces used by the pages ---------------------------------------------------------------------------------------------

export const time = (value) => (value ? new Date(value).toLocaleString() : '—')

/** "as of …" and the Next link: keyset pages, no totals (16 §2). */
export function Pager({ page, cursorParam = 'cursor', cursorFrom }) {
  const { url } = usePage()
  const next = () => {
    const u = new URL(url, window.location.href)
    // Keep the server timestamp verbatim. JS Date would truncate the cursor's sub-millisecond ticks.
    if (cursorFrom) {
      u.searchParams.delete('range')
      u.searchParams.delete('to')
      u.searchParams.set('from', cursorFrom)
    }
    u.searchParams.set(cursorParam, page.next)
    return u.pathname + u.search
  }
  return (
    <div className="flex items-center justify-between gap-3 border-t px-4 pt-3 text-xs text-muted-foreground">
      <span data-testid="observed">as of {new Date(page.observedAt).toLocaleTimeString()}</span>
      {page.next && <Button asChild size="sm" variant="outline">
        <Link href={next()} data-testid="next" className="group">Next <IconArrowRight className="transition-transform group-hover:translate-x-0.5" /></Link>
      </Button>}
    </div>
  )
}

/**
 * Filters in a side sheet (21 §4.2): a "Filters" button showing how many are set, and a sheet with one control per field.
 * A field is { name, label, options?, free? }: options make it a select (or, with `free`, a searchable combobox that also takes
 * typed text); none makes it a text field. Apply visits the page with the set fields as the query (other query values, such as
 * the date range, are kept); Clear removes them all.
 */
export function FilterSheet({ fields, values }) {
  const go = useQueryNav()
  const [open, setOpen] = useState(false)
  const [draft, setDraft] = useState({})
  const count = fields.filter((f) => values?.[f.name]).length
  const set = (name, v) => setDraft((d) => ({ ...d, [name]: v }))
  const apply = (e) => {
    e.preventDefault()
    setOpen(false)
    go(Object.fromEntries(fields.map((f) => [f.name, draft[f.name] && draft[f.name] !== 'any' ? draft[f.name] : null])))
  }
  return (
    <Sheet open={open} onOpenChange={(o) => { setOpen(o); if (o) setDraft(Object.fromEntries(fields.map((f) => [f.name, values?.[f.name] ?? '']))) }}>
      <div className="flex items-center gap-1">
        <SheetTrigger asChild>
          <Button variant="outline" size="sm" data-testid="filters"><IconFilter />Filters{count > 0 && <Badge variant="default" className="h-5 min-w-5 justify-center rounded-full px-1">{count}</Badge>}</Button>
        </SheetTrigger>
        {count > 0 && <Button variant="ghost" size="icon-sm" aria-label="Clear filters" data-testid="clear-filters" onClick={() => go(Object.fromEntries(fields.map((f) => [f.name, null])))}><IconX /></Button>}
      </div>
      <SheetContent data-testid="filter-sheet">
        <SheetHeader><SheetTitle>Filters</SheetTitle><SheetDescription className="sr-only">Narrow the list</SheetDescription></SheetHeader>
        <form onSubmit={apply} className="flex min-h-0 flex-1 flex-col">
          <div className="fade-y grid flex-1 content-start gap-4 overflow-y-auto px-5">
            {fields.map((f) => (
              <div key={f.name} className="grid gap-1.5">
                <Label htmlFor={`filter-${f.name}`}>{f.label}</Label>
                {f.options && f.free
                  ? <Combobox id={`filter-${f.name}`} label={f.label} value={draft[f.name] ?? ''} onChange={(v) => set(f.name, v)} options={f.options} free />
                  : f.options
                    ? <Choice id={`filter-${f.name}`} data-testid={`filter-${f.name}`} className="w-full"
                      value={draft[f.name] || 'any'} onValueChange={(v) => set(f.name, v)} options={['any', ...f.options]} label={(o) => o === 'any' ? 'Any' : o} />
                    : <Input id={`filter-${f.name}`} data-testid={`filter-${f.name}`} value={draft[f.name] ?? ''} placeholder="Any" onChange={(e) => set(f.name, e.target.value)} />}
              </div>
            ))}
          </div>
          <SheetFooter>
            <Button type="button" variant="ghost" onClick={() => setDraft(Object.fromEntries(fields.map((f) => [f.name, ''])))}>Reset</Button>
            <Button type="submit" data-testid="apply-filters">Apply</Button>
          </SheetFooter>
        </form>
      </SheetContent>
    </Sheet>
  )
}

/** Sorts the rows of the current page in the browser (pages come from the server in their own order; this never fetches). */
export function useSort(items, initial = null) {
  const [sort, setSort] = useState(initial)
  const rows = !sort ? items : [...items].sort((a, b) => {
    const x = sort.get(a), y = sort.get(b)
    const c = x == null ? 1 : y == null ? -1 : typeof x === 'number' ? x - y : String(x).localeCompare(String(y))
    return sort.desc ? -c : c
  })
  const head = (key, label, get, className) => {
    const on = sort?.key === key
    const Icon = !on ? IconArrowsSort : sort.desc ? IconArrowDown : IconArrowUp
    return (
      <TableHead className={className} aria-sort={on ? (sort.desc ? 'descending' : 'ascending') : undefined}>
        <button type="button" className="group -mx-1 inline-flex items-center gap-1 rounded px-1 uppercase press outline-none hover:text-foreground focus-visible:ring-[3px] focus-visible:ring-ring/50"
          onClick={() => setSort(on && sort.desc ? null : { key, get, desc: on })}>
          {label}<Icon className={cn('size-3.5 transition-opacity', on ? 'opacity-100' : 'opacity-0 group-hover:opacity-60 group-focus-visible:opacity-60')} />
        </button>
      </TableHead>
    )
  }
  return [rows, head]
}

/**
 * Keys whose value changed between two polls, for a short highlight. Each entry is a counter so a second change re-keys
 * the highlight and replays it.
 */
export function useChanged(items, key, value) {
  const prev = useRef(null)
  const [hot, setHot] = useState({})
  useEffect(() => {
    const seen = prev.current
    const now = Object.fromEntries(items.map((i) => [key(i), value(i)]))
    prev.current = now
    if (!seen) return
    const changed = Object.keys(now).filter((k) => k in seen && seen[k] !== now[k])
    if (!changed.length) return
    setHot((h) => ({ ...h, ...Object.fromEntries(changed.map((k) => [k, (h[k] ?? 0) + 1])) }))
    setTimeout(() => setHot((h) => Object.fromEntries(Object.entries(h).filter(([k]) => !changed.includes(k)))), 1700)
  }, [items]) // eslint-disable-line react-hooks/exhaustive-deps -- key and value are pure
  return hot
}

/** A name that opens its detail page: the name alone is the link (21 §4.8); a row is never a link. */
export function NameLink({ href, children, testId, className }) {
  return <Link href={href} data-testid={testId} className={cn('rounded-sm font-medium underline-offset-4 outline-none hover:underline focus-visible:ring-[3px] focus-visible:ring-ring/50', className)}>{children}</Link>
}

/** The control at a row's end that opens its detail page. */
export function OpenButton({ href, label, testId }) {
  return (
    <Button asChild variant="ghost" size="icon-sm" className="text-muted-foreground hover:text-foreground">
      <Link href={href} aria-label={label} data-testid={testId}><IconChevronRight /></Link>
    </Button>
  )
}

/** The flash class for a row that changed `n` times: alternating names restart it without remounting the row (so its pills crossfade). */
export const flash = (n) => (n ? (n % 2 ? 'animate-flash' : 'animate-flash-2') : undefined)

export { StatusBadge as StateBadge } from './components/status'

async function copy(value) {
  try {
    await navigator.clipboard.writeText(value)
    toast({ id: 'copied', variant: 'copied', testId: 'copied', title: 'Copied' })
    return true
  } catch { return false } // the browser refused; nothing to confirm
}

/** Copies a value; the icon turns into a check for a moment and a "Copied" toast shows (also read out). */
export function CopyButton({ value, label = 'Copy', className }) {
  const [copied, setCopied] = useState(false)
  if (!navigator.clipboard) return null
  const onClick = async (e) => {
    e.preventDefault()
    e.stopPropagation()
    if (await copy(value)) { setCopied(true); setTimeout(() => setCopied(false), 1200) }
  }
  return (
    <Tooltip>
      <TooltipTrigger asChild>
        <button type="button" onClick={onClick} aria-label={label} data-testid="copy"
          className={cn('inline-grid size-6 shrink-0 place-items-center rounded-md text-muted-foreground press outline-none hover:bg-accent hover:text-foreground focus-visible:ring-[3px] focus-visible:ring-ring/50', className)}>
          <span className="relative size-3.5">
            <IconCopy className={cn('absolute inset-0 size-3.5 transition-all duration-200', copied ? 'scale-50 opacity-0' : 'scale-100 opacity-100')} />
            <IconCheck className={cn('absolute inset-0 size-3.5 text-success transition-all duration-200', copied ? 'scale-100 opacity-100' : 'scale-50 opacity-0')} />
          </span>
        </button>
      </TooltipTrigger>
      <TooltipContent>{copied ? 'Copied' : label}</TooltipContent>
    </Tooltip>
  )
}

/** A value (ID, error code, queue or job name) with a copy button that appears on hover or keyboard focus. */
export function Copyable({ value, children, label, className }) {
  return (
    <span className={cn('group/copy inline-flex max-w-full min-w-0 items-center gap-1', className)}>
      <span className="min-w-0 truncate">{children ?? value}</span>
      <CopyButton value={String(value)} label={label ?? 'Copy'} className="opacity-0 transition-opacity group-hover/copy:opacity-100 focus-visible:opacity-100 pointer-coarse:opacity-100" />
    </span>
  )
}

const reducedMotion = window.matchMedia('(prefers-reduced-motion: reduce)')

/** A number that counts to its new value when a poll changes it (instantly with reduced motion). Non-numbers show as they are. */
export function AnimatedNumber({ value, more, className }) {
  const [shown, setShown] = useState(value)
  const from = useRef(value)
  useEffect(() => {
    if (typeof value !== 'number' || typeof from.current !== 'number' || reducedMotion.matches) {
      from.current = value
      setShown(value)
      return undefined
    }
    const start = performance.now(), a = from.current, b = value
    let frame = 0
    const step = (now) => {
      const t = Math.min((now - start) / 200, 1)
      const v = a + (b - a) * (1 - (1 - t) ** 3)
      from.current = v
      setShown(t < 1 ? v : b)
      if (t < 1) frame = requestAnimationFrame(step)
    }
    frame = requestAnimationFrame(step)
    return () => cancelAnimationFrame(frame)
  }, [value])
  return <span className={cn('tabular-nums', className)}>{typeof shown === 'number' ? Math.round(shown).toLocaleString() : shown}{more && '+'}</span>
}


/** A table inside a card, with an empty state and the pager underneath. */
export function TableCard({ children, empty, pager, toolbar, title, description }) {
  return (
    <Card className="gap-0 overflow-hidden py-0">
      {(title || toolbar) && <div className="flex flex-wrap items-end justify-between gap-3 border-b p-4">
        {title && <div className="grid gap-1"><h2 className="font-semibold leading-none">{title}</h2>
          {description && <p className="text-sm text-muted-foreground">{description}</p>}</div>}
        {toolbar}
      </div>}
      {children}
      {empty && <p className="grid place-items-center gap-1 px-4 py-10 text-center text-sm text-muted-foreground">{empty}</p>}
      {pager && <div className="pb-3">{pager}</div>}
    </Card>
  )
}
