import type { PageProps } from '@inertiajs/core'
import type { ResolvedComponent } from '@inertiajs/react'
import type { ComponentType } from 'react'

export interface DocModule {
  default: ComponentType<{ components?: Record<string, unknown> }>
}

const pages = import.meta.glob<ResolvedComponent>('../pages/**/*.tsx', { import: 'default' })
const articles = import.meta.glob<DocModule>('/content/docs/**/*.mdx')
const articlePath = (slug: string) => `/content/docs/${slug.replace(/^\/|\/$/g, '')}.mdx`

// Cache static modules by file so Show can render synchronously from each request's own slug.
const loaded = new Map<string, DocModule>()
export const getDocModule = (slug: string) => loaded.get(articlePath(slug))

export async function resolvePage(name: string, page?: { props: PageProps }) {
  const loadPage = pages[`../pages/${name}.tsx`]
  if (!loadPage) throw new Error(`Page not found: ${name}`)

  const slug = page?.props.slug
  if (name !== 'Docs/Show' || typeof slug !== 'string') return loadPage()

  const path = articlePath(slug)
  const loadArticle = articles[path]
  if (!loadArticle || loaded.has(path)) return loadPage()

  const [component, article] = await Promise.all([loadPage(), loadArticle()])
  loaded.set(path, article)
  return component
}
