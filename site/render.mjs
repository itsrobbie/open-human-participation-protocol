import { existsSync } from 'node:fs'
import path from 'node:path'
import { marked } from 'marked'
import { sources, vector } from './inputs.mjs'

export const repo = 'https://github.com/itsrobbie/open-human-participation-protocol'
export const escape = (text) =>
  text.replaceAll('&', '&amp;').replaceAll('<', '&lt;').replaceAll('>', '&gt;').replaceAll('"', '&quot;')

export function render(source, md, revision) {
  const ids = new Set()
  const toc = []
  function link(url) {
    if (/^(#|https?:)/.test(url)) return url
    const [file, fragment] = url.split('#')
    const target = path.posix.join(path.posix.dirname(source), file)
    if (target.startsWith('../') || !existsSync('../' + target))
      throw Error(`Missing link from ${source} to ${target}`)
    const kind = target.endsWith('/') ? 'tree' : 'blob'
    const dest =
      target === vector
        ? 'reference/device-attestation.json'
        : (sources.get(target) ?? `${repo}/${kind}/${revision}/${target}`)
    return dest + (fragment ? '#' + fragment : '')
  }
  const rendered = marked
    .parse(md)
    .replace(/href="([^"]+)"/g, (_, url) => `href="${link(url)}"`)
    .replace(/<h([234])>(.*?)<\/h\1>/g, (_, level, title) => {
      const text = title
        .replace(/<[^>]*>/g, '')
        .replaceAll('&amp;', '&')
        .replaceAll('&#39;', "'")
      const slug = text
        .toLowerCase()
        .replace(/[^a-z\d _-]/g, '')
        .replaceAll(' ', '-')
      let id = slug,
        n = 1
      while (ids.has(id)) id = slug + '-' + n++
      ids.add(id)
      if (level === '2') toc.push(`<a href="#${id}">${escape(text)}</a>`)
      const heading = title.includes('<a ') ? title : `<a href="#${id}">${title}</a>`
      return `<h${level} id="${id}">${heading}</h${level}>`
    })
    .replaceAll('<table>', '<div class="scroll" tabindex="0"><table>')
    .replaceAll('</table>', '</table></div>')
    .replaceAll('<pre>', '<pre tabindex="0">')
  return { rendered, toc }
}
