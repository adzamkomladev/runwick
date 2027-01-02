import { hotFile } from '@inertia-dotnet/client/vite'
import inertia from '@inertiajs/vite'
import mdx from '@mdx-js/rollup'
import rehypeShiki from '@shikijs/rehype'
import tailwindcss from '@tailwindcss/vite'
import react from '@vitejs/plugin-react'
import rehypeSlug from 'rehype-slug'
import remarkFrontmatter from 'remark-frontmatter'
import remarkGfm from 'remark-gfm'
import remarkMdxFrontmatter from 'remark-mdx-frontmatter'
import { defineConfig } from 'vite'
import { runwickDark, runwickLight } from './code-themes.ts'

export default defineConfig(({ command, isSsrBuild }) => ({
  base: command === 'build' ? '/build/' : '/',
  publicDir: false,
  plugins: [
    mdx({
      remarkPlugins: [remarkGfm, remarkFrontmatter, [remarkMdxFrontmatter, { name: 'frontmatter' }]],
      rehypePlugins: [
        rehypeSlug,
        [
          rehypeShiki,
          {
            themes: { light: runwickLight, dark: runwickDark },
            defaultColor: false,
            addLanguageClass: true,
            fallbackLanguage: 'text',
          },
        ],
      ],
    }),
    react(),
    tailwindcss(),
    inertia({ ssr: { entry: 'ClientApp/ssr.tsx' } }),
    hotFile(),
  ],
  server: { port: 5170, strictPort: true, origin: 'http://localhost:5170' },
  // Bundle the SSR dependencies so the published bundle runs with only Node (the container does not ship node_modules).
  ssr: isSsrBuild ? { noExternal: true } : undefined,
  build: isSsrBuild
    ? { outDir: 'ssr', emptyOutDir: true }
    : {
        outDir: 'wwwroot/build',
        emptyOutDir: true,
        manifest: true,
        rolldownOptions: { input: 'ClientApp/app.tsx' },
      },
}))
