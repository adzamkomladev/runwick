// bun run build: type-check, build the client bundle, then the SSR bundle.
// Set INERTIA_SSR=0 for a client-only build; `process.execPath` is Bun here.
import { mkdirSync, rmSync, writeFileSync } from 'node:fs'
import { spawnSync } from 'node:child_process'
import { prefetchReport } from '@inertia-dotnet/client/vite'

const run = (...args) => {
  const { status } = spawnSync(process.execPath, args, { stdio: 'inherit' })
  if (status !== 0) process.exit(status ?? 1)
}

run('node_modules/typescript/bin/tsc', '--noEmit')
run('node_modules/vite/bin/vite.js', 'build')

// Report the extra bytes from Home, then the remaining cost once the reader
// has followed its primary link. Shared files can appear in several rows.
const entry = 'ClientApp/app.tsx'
const report = {
  home: prefetchReport({ loaded: [entry, 'ClientApp/pages/Home.tsx'] }),
  quickStart: prefetchReport({ loaded: [entry, 'ClientApp/pages/Docs/Show.tsx', 'content/docs/quick-start.mdx'] }),
}
mkdirSync('artifacts', { recursive: true })
writeFileSync('artifacts/prefetch.json', JSON.stringify(report, null, 2) + '\n')

if (process.env.INERTIA_SSR === '0') {
  rmSync('ssr', { recursive: true, force: true })
} else {
  run('node_modules/vite/bin/vite.js', 'build', '--ssr')
}
