import { createInertiaApp, router } from '@inertiajs/react'
import { createRoot } from 'react-dom/client'
import { Toaster } from './components/ui/toast'
import { TooltipProvider } from './components/ui/tooltip'
import { applyTheme, DashboardFrame, registerPages } from './lib'
import { setupPollProps } from './poll-props'
import './app.css'

const pages = import.meta.glob('./pages/*.jsx', { eager: true })

for (const { default: Page } of Object.values(pages)) Page.layout = DashboardFrame
registerPages(Object.fromEntries(Object.entries(pages).map(([path, m]) => [path.slice(8, -4), m.default])))
applyTheme() // before the first render, so a dark theme never flashes light

// An Inertia request that fails at the network level (in practice: aborted because the page is unloading, which WebKit reports as an
// error, not an abort) would otherwise surface as an unhandled HttpNetworkError. Polls and commands handle their own; this covers
// the rest (deferred props, prefetches, page visits), which leave the page as it was.
router.on('networkError', () => false)

setupPollProps()

createInertiaApp({
  resolve: (name) => pages[`./pages/${name}.jsx`],
  setup: ({ el, App, props }) => createRoot(el).render(
    <TooltipProvider>
      <App {...props} />
      <Toaster />
    </TooltipProvider>,
  ),
  progress: false, // the progress bar injects an inline <style>; the dashboard CSP allows none
})
