// Keeps the C# code blocks on the Workflows pages identical to compiled code.
//
// The code lives in samples/**/*.cs between `#region Name` and `#endregion`. A page asks for it with an MDX comment right above a
// csharp fence:
//
//   {/* snippet: StepForms */}
//   ```csharp
//   ```
//
// `bun scripts/sync-snippets.mjs` rewrites each fence from its region. `bun scripts/sync-snippets.mjs --check` changes nothing and
// fails if a fence differs, a region is missing, or a csharp fence on a Workflows page has no marker (so no uncompiled C# slips in).
// The compile check is `dotnet build samples/Runwick.Docs.Snippets`.
import fs from 'node:fs/promises'
import path from 'node:path'

const root = path.resolve(import.meta.dirname, '..')
const repo = path.resolve(root, '..', '..')
const check = process.argv.includes('--check')

async function* walk(dir) {
  for (const entry of await fs.readdir(dir, { withFileTypes: true })) {
    if (entry.name === 'bin' || entry.name === 'obj' || entry.name === 'node_modules') continue
    const full = path.join(dir, entry.name)
    if (entry.isDirectory()) yield* walk(full)
    else yield full
  }
}

const regions = new Map()
for await (const file of walk(path.join(repo, 'samples'))) {
  if (!file.endsWith('.cs')) continue
  let name = null
  let lines = []
  for (const line of (await fs.readFile(file, 'utf8')).split(/\r?\n/)) {
    const start = line.match(/^\s*#region\s+(\S+)\s*$/)
    if (start) {
      name = start[1]
      lines = []
    } else if (/^\s*#endregion/.test(line) && name) {
      if (regions.has(name)) throw new Error(`Region ${name} is defined twice.`)
      const indent = Math.min(...lines.filter((l) => l.trim()).map((l) => l.match(/^ */)[0].length))
      regions.set(name, lines.map((l) => l.slice(indent).trimEnd()).join('\n').replace(/^\n+|\n+$/g, ''))
      name = null
    } else if (name) {
      lines.push(line)
    }
  }
}

const docs = path.join(root, 'content', 'docs')
const problems = []
let changed = 0
for (const file of (await fs.readdir(docs)).filter((f) => f.endsWith('.mdx'))) {
  const full = path.join(docs, file)
  const source = await fs.readFile(full, 'utf8')
  const isWorkflowPage = /^section:\s*Workflows\s*$/m.test(source)
  // Walk the lines: a marker applies to the csharp fence on the next line.
  let result = ''
  const lines = source.split('\n')
  for (let i = 0; i < lines.length; i++) {
    const marker = lines[i].match(/^\{\/\*\s*snippet:\s*(\S+)\s*\*\/\}\s*$/)
    if (marker && lines[i + 1]?.startsWith('```csharp')) {
      const code = regions.get(marker[1])
      if (code === undefined) {
        problems.push(`${file}: no region named ${marker[1]}`)
        result += lines[i] + '\n'
        continue
      }
      let end = i + 2
      while (end < lines.length && !lines[end].startsWith('```')) end++
      const current = lines.slice(i + 2, end).join('\n')
      if (current !== code) {
        if (check) problems.push(`${file}: block for ${marker[1]} is out of date`)
        changed++
      }
      result += `${lines[i]}\n${lines[i + 1]}\n${code}\n${lines[end]}${end < lines.length - 1 ? '\n' : ''}`
      i = end
    } else {
      if (isWorkflowPage && lines[i].startsWith('```csharp') && !/^\{\/\*\s*snippet:/.test(lines[i - 1] ?? '')) {
        problems.push(`${file}:${i + 1}: csharp block without a snippet marker`)
      }
      result += lines[i] + (i < lines.length - 1 ? '\n' : '')
    }
  }
  if (!check && result !== source) await fs.writeFile(full, result)
}

if (problems.length) {
  console.error(problems.join('\n'))
  process.exit(1)
}
console.log(check ? 'Snippets match their compiled regions.' : `Synced snippets (${changed} block(s) updated).`)
