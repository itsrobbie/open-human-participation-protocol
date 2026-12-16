import assert from 'node:assert/strict'
import { existsSync, readFileSync, readdirSync } from 'node:fs'
import { parse } from 'parse5'
import { repo } from './render.mjs'

const base = 'https://itsrobbie.github.io/open-human-participation-protocol/'
const ids = new Map()
const links = []
function inspect(node, page) {
  const attrs = Object.fromEntries((node.attrs ?? []).map(({ name, value }) => [name, value]))
  if (attrs.id) {
    assert(!ids.get(page).has(attrs.id), `Duplicate id ${attrs.id} on ${page}`)
    ids.get(page).add(attrs.id)
  }
  for (const url of [attrs.href, attrs.src]) {
    if (url) links.push({ page, url })
  }
  for (const child of node.childNodes ?? []) inspect(child, page)
}
for (const page of readdirSync('dist').filter((name) => name.endsWith('.html'))) {
  ids.set(page, new Set())
  const html = readFileSync('dist/' + page, 'utf8')
  assert.equal(html.match(/<h1[ >]/g)?.length, 1, page)
  inspect(parse(html), page)
}
for (const { page, url } of links) {
  const href = new URL(url, base + page)
  const message = `Broken link on ${page}: ${url}`
  if (href.href.startsWith(repo + '/blob/') || href.href.startsWith(repo + '/tree/')) {
    const file = href.href.slice(repo.length).split('/').slice(3).join('/').split('#')[0]
    assert(existsSync('../' + decodeURIComponent(file)), message)
  }
  if (href.origin !== new URL(base).origin) continue
  assert(href.href.startsWith(base), message)
  const file = href.pathname.slice(new URL(base).pathname.length) || 'index.html'
  assert(existsSync('dist/' + file), message)
  if (href.hash) assert(ids.get(file)?.has(decodeURIComponent(href.hash.slice(1))), message)
}
console.log(`Checked ${ids.size} pages and ${links.length} link and asset references.`)
