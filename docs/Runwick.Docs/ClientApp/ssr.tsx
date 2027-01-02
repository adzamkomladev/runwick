import '@fontsource-variable/space-grotesk'
import '@fontsource-variable/geist-mono'
import './app.css'
import type { PageProps } from '@inertiajs/core'
import { createInertiaApp } from '@inertiajs/react'
import createServer from '@inertiajs/react/server'
import { renderToString } from 'react-dom/server'
import { resolvePage } from './lib/page-content'

// Inertia.Net assigns the port when it launches Bun.
const renderer = createInertiaApp<PageProps>({ resolve: resolvePage })
createServer(async (page) => {
  const render = await renderer
  if (!render) throw new Error('Inertia did not initialize the SSR renderer')
  return render(page, renderToString)
}, {
  host: '127.0.0.1',
  port: Number(process.env.INERTIA_SSR_PORT ?? 13715),
})
