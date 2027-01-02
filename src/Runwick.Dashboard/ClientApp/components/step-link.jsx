import { Link } from '@inertiajs/react'
import { createContext, use } from 'react'

export const StepNavigation = createContext(null)

// Both URLs render WorkflowRun. Leave the merged cursor pages, analysis,
// history and mounted tab alone while changing the selected step.
export function StepLink({ href, onClick, className = '', ...props }) {
  const { query, opener, only } = use(StepNavigation)
  return <Link {...props} className={`scroll-mt-20 ${className}`} href={href + query} preserveScroll preserveState
    only={only}
    onClick={event => {
      if (href.includes('/steps/')) opener.current = event.currentTarget
      onClick?.(event)
    }} />
}
