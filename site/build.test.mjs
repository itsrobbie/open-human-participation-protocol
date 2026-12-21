import { test } from 'node:test'
import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import { render } from './render.mjs'
import { homepage } from './home.mjs'

test('source changes flow through without chapter-specific wording overrides', () => {
  const path = 'docs/04-specification/02-ceremonies.md'
  const source = readFileSync('../' + path, 'utf8')
  assert.doesNotMatch(source, /signed attestation proving human participation/i)
  const { rendered } = render(
    path,
    source + '\n## Another step\n\n[Read](01-message-schemas.md#resolution-methods)',
    'abc1234',
  )
  assert.match(rendered, /id="another-step"/)
  assert.match(rendered, /href="messages.html#resolution-methods"/)
})

test('unavailable sources stop publication', () => {
  assert.throws(() => render('docs/roadmap.md', '[Missing](does-not-exist.md)', 'abc1234'), /does-not-exist/)
})

test('linked headings keep a single, labelled link', () => {
  const { rendered } = render('docs/roadmap.md', '## [Guide](README.md)', 'abc1234')
  assert.equal(rendered.match(/<a /g)?.length, 1)
  assert.match(rendered, /id="guide"/)
})

test('the homepage links to conformance and participation choices', () => {
  const html = homepage({
    full: 'Open Human Participation Protocol',
    eyebrow: (label) => label,
    go: (href, label) => `<a href="${href}">${label}</a>`,
    origin: '',
  })
  assert.match(html, /href="https:\/\/github\.com\/ohpp-org\/world\/blob\/main\/demo\/world\.md"/)
  assert.match(html, /href="conformance\.html"/)
  assert.match(html, /href="https:\/\/github\.com\/ohpp-org\/world\/blob\/main\/demo\/interop\/README\.md#delegate-across-providers"/)
  assert.match(html, /href="start\.html#try-participation-choices-with-marketplace"/)
})
