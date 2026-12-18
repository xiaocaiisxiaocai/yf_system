import { createHash } from 'node:crypto'
import type { Plugin } from 'vite'

export const BUILD_META_NAME = 'yf-build'

/**
 * Stamp of one build: the hash of every emitted file name. Vite puts a content hash into each asset name,
 * so an identical rebuild keeps the stamp and an open tab is never told to reload for nothing.
 */
export function buildStamp(fileNames: Iterable<string>): string {
  const names = [...fileNames].filter(name => name !== 'index.html').sort()
  return createHash('sha256').update(names.join('\n'), 'utf8').digest('base64url').slice(0, 16)
}

/**
 * Writes `<meta name="yf-build">` into the built index.html. The server repeats it on every /api response
 * (`AppBuildStamp`), and `src/api/appBuild.ts` compares it with the stamp of the page that is running.
 * The dev server gets no stamp, so development never asks for a reload.
 */
export function buildStampPlugin(): Plugin {
  return {
    name: 'yf-build-stamp',
    apply: 'build',
    transformIndexHtml: {
      order: 'post',
      handler(_html, context) {
        if (!context.bundle) throw new Error('yf-build-stamp needs the build bundle')
        return [{
          tag: 'meta',
          attrs: { name: BUILD_META_NAME, content: buildStamp(Object.keys(context.bundle)) },
          injectTo: 'head-prepend',
        }]
      },
    },
  }
}
