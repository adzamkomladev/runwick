// Generates the small navigation manifest and the lazy search index from MDX frontmatter.
// Runs before `vite` and `vite build`; no MDX module is imported just to render the sidebar.
import fs from 'node:fs/promises'
import path from 'node:path'
import GithubSlugger from 'github-slugger'
import YAML from 'yaml'

const root = path.resolve(import.meta.dirname, '..')
const docsRoot = path.join(root, 'content', 'docs')
const output = path.join(root, 'ClientApp', 'lib')

const sectionOrder = [
  'Get started',
  'Jobs',
  'Workflows',
  'Stores',
  'Operations',
  'Reference',
]

const stripMarkdown = (value) =>
  value
    .replace(/\[([^\]]+)\]\([^)]*\)/g, '$1')
    .replace(/!\[([^\]]*)\]\([^)]*\)/g, '$1')
    .replace(/[`*_~]/g, '')
    .replace(/<[^>]+>/g, '')
    .replace(/\s+/g, ' ')
    .trim()

// Keep the worked examples available in search and plain-text exports.
const diagrams = {
  '<LeaseTimeline />': 'A 60-second lease gives the worker 50 seconds of authority. A confirmed renewal at 15 seconds moves the worker deadline to 65 seconds and store expiry to 75 seconds. A lost reply moves only store expiry. With no renewal, neither deadline moves.',
  '<OfferTimeline />': 'At 300 ms, two offers wait at the producer and one job runs. Zero jobs are due, three are outstanding and the oldest offer is 300 ms old. At 400 ms, one job is complete, one is due and one waits at the producer. All three finish by 800 ms.',
  '<LimitTimeline />': 'Six two-second jobs finish in 2 seconds without limits, 6 seconds at two at once, 7 seconds with three starts per five seconds, or 9 seconds with both limits. With both, jobs start at 0, 0, 2, 5, 5 and 7 seconds.',
  '<RunwickFlow start="job" />': 'Dispatch → save the job → confirm the write → claim a lease → run the handler → confirm completion.',
  '<RunwickFlow start="retry" />': 'After a timeout, the next worker retries with the same idempotency key. The payment provider can then recognize the original charge.',
  '<RunwickFlow start="after" />': 'Crash before the checkpoint → the step may run again. The same two requests yield one charge if the provider honors the key and two if it ignores it. Crash after the checkpoint → replay reads the saved result.',
  '<RunwickFlow start="approval" />': 'Charge → wait for approval → ship parcels in parallel. On timeout, this example refunds the charge instead.',
  '<RunwickFlow start="outbox" />': 'Commit the business change and outbox row together → relay the job → mark delivery after the destination confirms it.',
  '<MissedSchedule />': 'For three missed hourly ticks, RunOnce queues one job, Skip queues none and CatchUp queues three in order.',
  '<StopExample />': 'A stop requested before ship holds the label until Resume. If ship already started, the label prints and the run stops before notify. Resume then sends the tracking email without printing another label.',
  '<RunExample />': 'Charge saved → order approved → parcel 1 shipped → parcel 2 failed. After checking the carrier and correcting the address, retry parcel 2. The charge and parcel 1 results are reused.',
}

const cleanBody = (source) =>
  source
    .replace(/^---\r?\n[\s\S]*?\r?\n---\r?\n/, '')
    .replace(/```[\s\S]*?```/g, ' ')
    .replace(/<[^>]+>/g, ' ')
    .replace(/[#>*_`|]/g, ' ')
    .replace(/\[([^\]]+)\]\([^)]*\)/g, '$1')
    .replace(/\s+/g, ' ')
    .trim()

function headingsOf(source) {
  const body = source.replace(/^---\r?\n[\s\S]*?\r?\n---\r?\n/, '')
  const lines = body.split(/\r?\n/)
  const headings = []
  const slugger = new GithubSlugger()
  let fence

  for (const line of lines) {
    const fenceMatch = line.match(/^\s*(`{3,}|~{3,})/)
    if (fenceMatch) {
      if (!fence) fence = fenceMatch[1][0]
      else if (line.trimStart().startsWith(fence.repeat(3))) fence = undefined
      continue
    }
    if (fence) continue

    const match = line.match(/^(##|###)\s+(.+?)\s*#*\s*$/)
    if (!match) continue

    const text = stripMarkdown(match[2])
    headings.push({ id: slugger.slug(text), text, depth: match[1].length })
  }

  return headings
}

async function walk(directory) {
  const entries = await fs.readdir(directory, { withFileTypes: true })
  const files = []
  for (const entry of entries) {
    const full = path.join(directory, entry.name)
    if (entry.isDirectory()) files.push(...(await walk(full)))
    else if (entry.name.endsWith('.mdx')) files.push(full)
  }
  return files
}

const files = await walk(docsRoot)
const pages = []
const search = []
const sourceBySlug = new Map()

for (const file of files) {
  const source = await fs.readFile(file, 'utf8')
  const match = source.match(/^---\r?\n([\s\S]*?)\r?\n---\r?\n/)
  const frontmatter = match ? YAML.parse(match[1]) : {}
  const slug = path.relative(docsRoot, file).replaceAll('\\', '/').replace(/\.mdx$/, '')
  const headings = headingsOf(source)

  if (!frontmatter.title || !frontmatter.section || !Number.isFinite(frontmatter.order)) {
    throw new Error(`${path.relative(root, file)} must define title, section and a numeric order in frontmatter`)
  }

  const page = {
    slug,
    url: `/docs/${slug}`,
    title: frontmatter.title,
    description: frontmatter.description ?? '',
    section: frontmatter.section,
    order: frontmatter.order,
    headings,
  }

  pages.push(page)
  const text = source
    .replace(/<picture>\s*(?:<source [^>]+>\s*)*<img src="([^"]+)" alt="([^"]*)"[^>]*>\s*<\/picture>/g, '![$2]($1)')
    .replace(/^<[^>]+>$/gm, tag => diagrams[tag] ?? tag)
  sourceBySlug.set(slug, text.replace(/^---\r?\n[\s\S]*?\r?\n---\r?\n/, '').trim())
  search.push({
    id: slug,
    title: page.title,
    description: page.description,
    section: page.section,
    url: page.url,
    headings: headings.map((heading) => heading.text),
    body: cleanBody(text),
  })
}

pages.sort((a, b) => {
  const section = sectionOrder.indexOf(a.section) - sectionOrder.indexOf(b.section)
  return section || a.order - b.order || a.title.localeCompare(b.title)
})

await fs.mkdir(output, { recursive: true })
await fs.writeFile(path.join(output, 'generated-nav.json'), `${JSON.stringify({ pages }, null, 2)}\n`)
await fs.writeFile(path.join(output, 'generated-search.json'), `${JSON.stringify(search, null, 2)}\n`)

// llms.txt (https://llmstxt.org) and the full plain-text docs for coding agents.
const siteUrl = 'https://runwick.temtem.dev'
const summary = 'Runwick is a background-job library for .NET 10. An app writes a job to a store (PostgreSQL, SQLite or Redis) and a worker, in the same process or another, runs its handler. Delivery is at-least-once; schedules, retries, rate limits, uniqueness, a transactional outbox, a management API, a dashboard and a CLI are included.'
const llmsIndex = [
  '# Runwick',
  '',
  `> ${summary}`,
  '',
  `Full documentation as one file: ${siteUrl}/llms-full.txt. Agent conventions: ${siteUrl}/docs/ai-agents.`,
  '',
  ...sectionOrder.flatMap((section) => {
    const inSection = pages.filter((page) => page.section === section)
    if (inSection.length === 0) return []
    return [`## ${section}`, '', ...inSection.map((page) => `- [${page.title}](${siteUrl}/docs/${page.slug}): ${page.description}`), '']
  }),
].join('\n')
const llmsFull = [
  '# Runwick documentation',
  '',
  `> ${summary}`,
  '',
  ...pages.flatMap((page) => ['---', '', `# ${page.title}`, '', `URL: ${siteUrl}/docs/${page.slug}`, '', page.description ? `> ${page.description}\n` : '', sourceBySlug.get(page.slug), '']),
].join('\n')
const publicRoot = path.join(root, 'wwwroot')
await fs.mkdir(publicRoot, { recursive: true })
await fs.writeFile(path.join(publicRoot, 'llms.txt'), `${llmsIndex.trimEnd()}\n`)
await fs.writeFile(path.join(publicRoot, 'llms-full.txt'), `${llmsFull.trimEnd()}\n`)

console.log(`docs: ${pages.length} pages`)
