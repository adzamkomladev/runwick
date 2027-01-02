import '@fontsource-variable/space-grotesk'
import '@fontsource-variable/geist-mono'
import './app.css'
import { createInertiaApp } from '@inertiajs/react'
import { resolvePage } from './lib/page-content'

createInertiaApp({
  resolve: resolvePage,
  progress: { color: 'var(--primary)', delay: 150 },
  // Page visits crossfade the article; app.css keeps the shell still and honours reduced motion.
  defaults: { visitOptions: (_href, options) => ({ viewTransition: true, ...options }) },
})
