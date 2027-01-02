import { http } from '@inertiajs/core'

// Inertia.Net held props. Share immutable references with the current page only.
const maxHeader = 4096
const maxEntries = 64
const maxBytes = 16 * 1024 * 1024
const tagPattern = /^([\w$-]+)=([\w-]{16})(?::([\w-]{16}))?$/

export function setupPollProps() {
  const client = http.getClient()
  let current
  const clear = () => { current = undefined }
  globalThis.window?.addEventListener('popstate', clear)
  globalThis.window?.addEventListener('pagehide', clear)

  http.setClient({
    async request(config) {
      const { headers, signal } = config
      if (!headers?.['X-Inertia']) return client.request(config)
      const location = globalThis.location
      if (config.method !== 'get' || (location && new URL(config.url, location.href).origin !== location.origin)) {
        clear()
        return client.request(config)
      }

      // Full visits can seed the first poll, but never send values across a visit or filter change.
      const component = headers['X-Inertia-Partial-Component']
      const version = headers['X-Inertia-Version']
      const key = name => JSON.stringify([config.url, config.params, name, version])
      if (!component || headers['X-Inertia-Reset'] || current?.key !== key(component)) {
        current = { key: key(component), values: new Map(), sequence: 0, committed: 0 }
      }
      const scope = current
      const request = ++scope.sequence
      const except = headers['X-Inertia-Partial-Except']?.split(',').map(name => name.trim())
      const only = headers['X-Inertia-Partial-Data']?.split(',').map(name => name.trim()).filter(name => !except?.includes(name))
      const sent = new Map()
      let tags = ''
      for (const [name, item] of scope.values) {
        if (except?.includes(name) || (only && !only.includes(name))) continue
        const part = (tags ? ',' : '') + name + '=' + item.tag
        if (tags.length + part.length > maxHeader) break
        tags += part
        sent.set(name, item)
      }

      const response = await client.request({
        ...config, headers: { ...headers, 'X-Inertia-Held-Props': tags || 'none' },
      })
      const header = response.headers['x-inertia-prop-tags']
      if (!isPage(response) || (!header && !sent.size && !only?.includes('workflowRows') && !only?.includes('pattern'))) return response
      const active = () => scope === current && request > scope.committed && !signal?.aborted
      try {
        const page = JSON.parse(response.data)
        const updates = header ? restore(header, page.props, sent) : new Map()
        if (page.component === component) checkComplete(page, sent, only, header)
        if (active()) {
          scope.committed = request
          if (page.clearHistory || (component && component !== page.component) || (page.version || undefined) !== version) {
            clear()
          } else {
            scope.key = key(page.component)
            for (const name of sent.keys()) {
              if (!updates.has(name) && Object.hasOwn(page.props, name)) scope.values.delete(name)
            }
            remember(scope.values, updates)
          }
        }
        return header || page.rescuedProps?.includes('pattern') ? { ...response, data: page } : response
      } catch (error) {
        if (!active()) throw error
        // Discard the whole batch and ask once for complete selected props without negotiation.
        clear()
        const retry = await client.request(config)
        if (isPage(retry)) {
          const page = JSON.parse(retry.data)
          if (page.component === component) {
            checkComplete(page, sent, only)
            if (page.rescuedProps?.includes('pattern')) return { ...retry, data: page }
          }
        }
        return retry
      }
    },
  })
}

function isPage(response) {
  return response.headers['x-inertia'] && (response.status == null || response.status === 200)
}

// A proxy can drop all or part of the tags. Never pass an unexpanded delta or
// assume an omitted selected prop still matches the currently rendered page.
function checkComplete({ component, props, rescuedProps }, sent, only, header) {
  if (!props || typeof props !== 'object' || Array.isArray(props)) throw new Error('Invalid Inertia props')
  // An unavailable example cannot confirm that examples from the previous grants are still visible.
  if (rescuedProps?.includes('pattern')) props.pattern = null
  const legacyRows = Array.isArray(props.workflows?.items)
  if (only?.includes('workflowRows') && !legacyRows && !Array.isArray(props.workflowRows)) {
    throw new Error('Missing workflow rows')
  }
  for (const [name, old] of sent) {
    if (name === 'workflowRows' && legacyRows) continue
    if (!Object.hasOwn(props, name)) {
      if (!header || only?.includes(name)) throw new Error('Missing Inertia reload prop')
    } else if (Array.isArray(old.value) && !Array.isArray(props[name])) {
      // Definitions keeps Workflows.Read access when Capacity.Read is revoked.
      if (component === 'WorkflowDefinitions' && name === 'workers' && props[name] === null) continue
      throw new Error('Invalid Inertia list')
    }
  }
}

function remember(values, updates) {
  for (const [name, item] of updates) {
    values.delete(name)
    if (item.bytes <= maxBytes) values.set(name, item)
  }
  let bytes = 0
  for (const item of values.values()) bytes += item.bytes
  for (const [name, item] of values) {
    if (values.size <= maxEntries && bytes <= maxBytes) break
    values.delete(name)
    bytes -= item.bytes
  }
}

function restore(header, props, sent) {
  if (header.length > maxHeader) throw new Error('Oversized Inertia tags')
  const updates = new Map()
  for (const entry of header.split(',')) {
    const match = tagPattern.exec(entry)
    if (!match || updates.size >= maxEntries) throw new Error('Invalid Inertia tag')
    const [, name, tag, base] = match
    if (updates.has(name) || name === '__proto__') throw new Error('Invalid Inertia prop')
    if (base || !Object.hasOwn(props, name)) {
      const old = sent.get(name)
      if (old?.tag !== (base || tag)) throw new Error('Missing Inertia reload base')
      if (!base) {
        props[name] = old.value
        updates.set(name, old)
        continue
      }
      const item = restoreRows(old.value, props[name])
      props[name] = item.value
      updates.set(name, { tag, ...item })
    } else {
      const value = props[name]
      updates.set(name, { tag, value, bytes: JSON.stringify(value).length * 2 })
    }
  }
  return updates
}

// Pairs are [old offset, length]. Offset -1 consumes the next rows from the response.
function restoreRows(previous, { from, rows }) {
  if (!Array.isArray(previous) || !Array.isArray(from) || from.length % 2 || !Array.isArray(rows)) {
    throw new Error('Invalid Inertia row changes')
  }
  const value = []
  let next = 0, bytes = 4
  for (let i = 0; i < from.length; i += 2) {
    const start = from[i], count = from[i + 1]
    if (!Number.isSafeInteger(start) || !Number.isSafeInteger(count) || count < 1 || start < -1 ||
        value.length + count > maxBytes / 8 || (start === -1 ? next + count > rows.length : start + count > previous.length)) {
      throw new Error('Invalid Inertia row range')
    }
    for (let j = 0; j < count; j++) {
      const row = start === -1 ? rows[next++] : previous[start + j]
      // Count while expanding so repeated references cannot produce an unbounded JSON string.
      bytes += (value.length ? 2 : 0) + JSON.stringify(row).length * 2
      if (bytes > maxBytes) throw new Error('Oversized Inertia list')
      value.push(row)
    }
  }
  if (next !== rows.length) throw new Error('Unused Inertia rows')
  return { value, bytes }
}
