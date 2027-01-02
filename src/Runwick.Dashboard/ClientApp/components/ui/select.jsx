import { IconChevronDown } from '@tabler/icons-react'
import { DropdownMenu, DropdownMenuContent, DropdownMenuRadioGroup, DropdownMenuRadioItem, DropdownMenuTrigger } from './dropdown-menu'
import { cn } from './utils'

// A radio menu keeps keyboard selection without injecting a viewport style under the dashboard CSP.
export function Choice({ value, onValueChange, options, keyOf = String, label = String, className, ...trigger }) {
  const selected = options.find((option) => keyOf(option) === String(value))
  return (
    <DropdownMenu>
      <DropdownMenuTrigger {...trigger} disabled={!options.length} className={cn(
        'group/select flex h-9 w-full min-w-0 items-center justify-between gap-2 rounded-md border border-input bg-card px-3 text-sm shadow-xs outline-none focus-visible:ring-[3px] focus-visible:ring-ring/50 disabled:opacity-50',
        className)}>
        <span className="truncate">{selected === undefined ? 'Choose…' : label(selected)}</span>
        <IconChevronDown aria-hidden className="size-4 shrink-0 opacity-50 transition-transform group-data-[state=open]/select:rotate-180" />
      </DropdownMenuTrigger>
      <DropdownMenuContent align="start" className="max-h-(--radix-dropdown-menu-content-available-height) min-w-(--radix-dropdown-menu-trigger-width) overflow-y-auto">
        <DropdownMenuRadioGroup value={String(value)} onValueChange={onValueChange}>
          {options.map((option) => <DropdownMenuRadioItem key={keyOf(option)} value={keyOf(option)} className="wrap-anywhere">{label(option)}</DropdownMenuRadioItem>)}
        </DropdownMenuRadioGroup>
      </DropdownMenuContent>
    </DropdownMenu>
  )
}

const policies = { skipPaused: 'skip paused occurrences', runOnce: 'run once', catchUp: 'catch up' }

export function ResumePolicy(props) {
  return <Choice {...props} options={Object.keys(policies)} label={(key) => policies[key]} />
}
