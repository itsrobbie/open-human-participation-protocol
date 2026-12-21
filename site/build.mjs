import fs from 'node:fs'
import { execFileSync } from 'node:child_process'
import { chapters, sources, downloads } from './inputs.mjs'
import { render, repo, escape as esc } from './render.mjs'
import { homepage } from './home.mjs'

// Resolve all input and output paths from the site directory, even when called from the root.
process.chdir(import.meta.dirname)
const revision = execFileSync('git', ['rev-parse', 'HEAD'], { encoding: 'utf8' }).trim()
const origin = repo + '/blob/' + revision + '/'
const full = 'Open Human Participation Protocol'
fs.rmSync('dist', { recursive: true, force: true })
fs.mkdirSync('dist/reference', { recursive: true })
fs.cpSync('assets', 'dist/assets', {
  recursive: true,
  filter: (file) => !file.split('/').pop().startsWith('.'),
})
const write = (file, data) => fs.writeFileSync('dist/' + file, data)
const read = (file) => fs.readFileSync('../' + file)
for (const [source, destination] of downloads) write(destination, read(source))
const go = (href, label, style = '') =>
  `<a class="go ${style}" href="${href}">${label}<svg width="18" height="18" viewBox="0 0 20 20" fill="none" aria-hidden="true"><path d="${href.startsWith('https:') ? 'M4 16 16 4M5 4h11v11' : 'M3 10h14M11 4l6 6-6 6'}" stroke="currentColor" stroke-width="1.8"/></svg></a>`
const eyebrow = (t) => `<p class="micro tag">${t}</p>`
const brand = (dark = false) =>
  `<a class="logo" href="index.html" aria-label="OHPP home"><img src="assets/wordmark-${dark ? 'dark' : 'light'}.svg" width="307" height="72" alt="OHPP"></a>`
const links =
  '<a href="index.html#why">Why OHPP</a><a href="index.html#how">How it works</a><a href="roadmap.html">Roadmap</a><a href="specification.html">Specification</a><a href="start.html">Get started</a>'
const nav = `<header class="frame top"><a class="skip" href="#main">Skip to content</a>${brand()}
<nav class="links" aria-label="Main">${links}</nav>${go(repo, 'GitHub', 'git')}
<details class="mobile"><summary>Menu <i></i></summary><nav aria-label="Mobile">${links}<a href="index.html#examples">Examples</a>${go(repo, 'GitHub')}</nav></details></header>`
const footer = `<footer><div class="frame"><div class="footgrid"><div>${brand(true)}<p>${full}</p></div><div><b>Protocol</b><a href="index.html#why">Why OHPP</a><a href="index.html#how">How it works</a><a href="roadmap.html">Roadmap</a><a href="index.html#examples">Examples</a></div><div><b>Developers</b><a href="specification.html">Specification</a><a href="start.html">Get started</a><a href="proposals.html">Proposals</a></div><div><b>Project</b><a href="identity.html">Visual identity</a><a href="${origin}docs/README.md">Documentation ↗</a><a href="${repo}">GitHub ↗</a><a href="sitemap.xml">Sitemap</a></div></div><div class="end"><span>Message version 1.0 · In development · <a href="${origin}README.md">Source ${revision.slice(0, 7)} ↗</a></span><span>External contributions are currently closed. &nbsp; <a href="LICENSE">Repository licence · Apache 2.0</a></span></div></div></footer>`
const root = 'https://ohpp-org.github.io/protocol/'
const urls = []
const metadata = {
  roadmap: [
    'OHPP roadmap',
    'Follow the open protocol from working demonstrations to stronger evidence and independent implementations.',
  ],
  index: [
    full,
    'When AI agents use your access tokens, how can a service tell if you took part? Explore the open protocol for requesting and verifying signed participation evidence.',
  ],
  specification: [
    full + ' Specification',
    'Read the OHPP specification under development, from typed questions to signed responses, and find the source for each chapter.',
  ],
  messages: [
    'Message schemas',
    'Explore OHPP request and response fields, question types and how a Resolver reports direct, delegated and automated answers.',
  ],
  ceremonies: [
    'Protocol ceremonies',
    'Follow the exchanges between a Requester and a Resolver, from linking an account to checking a response.',
  ],
  security: [
    'Security considerations',
    'Read the security requirements, trust assumptions and limits of signed evidence in OHPP.',
  ],
  versioning: [
    'Protocol versioning',
    'See how OHPP handles message versions, compatibility and changes to the protocol.',
  ],
  conformance: [
    'Test your OHPP implementation',
    'Compare signed replies across the Node.js and .NET SDKs, download test cases and check which combinations have been demonstrated.',
  ],
  proposals: [
    'Protocol proposals',
    'Explore proposed changes to OHPP and see how they relate to the current specification.',
  ],
  start: [
    'Run the OHPP reference demo',
    'Try a signed exchange in a local browser, then explore the optional Flutter and iPhone walkthroughs.',
  ],
  identity: [
    'Human Signal · OHPP visual identity',
    'Download the OHPP logo, mark and wordmark and see the Human Signal colours and usage guidance.',
  ],
}
function page(name, body) {
  const [title, desc] = metadata[name]
  const url = root + (name === 'index' ? '' : name + '.html')
  urls.push(url)
  const label = esc(title + (title.includes('OHPP') ? '' : ' · OHPP'))
  write(
    name + '.html',
    `<!doctype html>
<html lang="en"><head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1">
<title>${label}</title>
<meta name="description" content="${esc(desc)}">
<link rel="canonical" href="${url}">
<meta property="og:type" content="website">
<meta property="og:title" content="${label}">
<meta property="og:description" content="${esc(desc)}">
<meta property="og:url" content="${url}">
<meta property="og:image" content="${root}assets/share.png">
<meta property="og:image:alt" content="OHPP · The open protocol for human participation">
<meta name="twitter:card" content="summary_large_image">
<link rel="icon" href="assets/favicon.svg" type="image/svg+xml">
<link rel="stylesheet" href="assets/site.css">
<script defer src="assets/site.js"></script>
</head><body>${nav}
<main tabindex="-1" id="main">${body.replace(/^ +$/gm, '')}</main>
${footer}</body></html>`,
  )
}
write('.nojekyll', '')
write('LICENSE', read('LICENSE'))
write(
  '404.html',
  `<!doctype html>
<html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<title>Page not found · OHPP</title><link rel="stylesheet" href="${root}assets/site.css"></head>
<body><main class="frame block">${brand()
    .replace('index.html', root)
    .replace('assets/', root + 'assets/')}
<h1>Page not found</h1><div class="actions">${go(root, 'OHPP home', 'primary')}${go(root + 'specification.html', 'Read the specification')}</div>
</main></body></html>`,
)

page('index', homepage({ full, eyebrow, go, origin }))
page('identity', fs.readFileSync('identity.html', 'utf8'))

function chapterLinks(current) {
  return chapters
    .map(
      ([slug, title]) =>
        (slug === 'proposals' ? '<p class="micro">Future work</p>' : '') +
        `<a ${current === slug ? 'aria-current="page"' : ''} href="${slug}.html">${title}</a>`,
    )
    .join('')
}

for (const [source, file] of sources) {
  const slug = file.replace('.html', '')
  const { rendered, toc } = render(source, read(source).toString(), revision)
  const sourceLinks =
    go(origin + source, 'View source') +
    `<a href="https://raw.githubusercontent.com/ohpp-org/protocol/${revision}/${source}">Raw Markdown ↗</a>`
  const credit = `<p class="credit">OHPP documentation at revision ${revision.slice(0, 7)}. Links and formatting follow this web edition.</p>
    <div class="sources">${sourceLinks}</div>`
  if (slug === 'roadmap') {
    page(
      slug,
      `<article class="frame block roadmap">${eyebrow('Project milestones')}
      <div class="prose">${rendered}</div>${credit}</article>`,
    )
    continue
  }

  const start = slug === 'start'
  const section = start
    ? 'Getting started'
    : slug === 'proposals'
      ? 'Proposals · Future work'
      : 'Specification · 1.0 in development'
  const left = start
    ? `<p class="micro">Quick start</p>${toc.join('')}
    <p class="micro">Build your own</p>
    <a href="${origin}docs/06-getting-started/02-integrate-requester.md">Requester ↗</a>
    <a href="${origin}docs/06-getting-started/03-run-resolver.md">Resolver ↗</a>
    <a href="https://github.com/ohpp-org/platform/blob/main/client-app/README.md">Client ↗</a>
    <a href="https://github.com/ohpp-org/sdk-dotnet/blob/main/README.md">.NET SDK ↗</a>
    <a href="https://github.com/ohpp-org/sdk-node/blob/main/README.md">Node.js SDK ↗</a>`
    : `<p class="micro">Specification</p>${chapterLinks(slug)}
    <p class="micro">Resources</p>
    <a href="reference/ohpp-1.0.schema.json">JSON Schema</a>
    <a href="reference/conformance.json">Signed test cases</a>
    <a href="reference/device-attestation.json">Device example</a>
    <a href="start.html">Browser demo</a>`
  const next = chapters[chapters.findIndex(([name]) => name === slug) + 1]
  const onward =
    slug === 'conformance'
      ? go('start.html', 'Try the browser demo')
      : start || !next
        ? go('specification.html', 'Read the specification')
        : go(next[0] + '.html', next[1])
  page(
    slug,
    `<div class="frame reader">
    <aside><nav aria-label="Guide">${left}</nav></aside>
    <details class="jump"><summary>${start ? 'Guides and SDKs' : 'Browse chapters'}</summary>
      <nav aria-label="Chapters">${left}</nav></details>
    <article><div class="byline">${eyebrow(section)}</div>
      ${slug === 'proposals' ? '<p class="notice">These proposals are outside the baseline exchange.</p>' : ''}
      <div class="prose">${rendered}</div>
      <div class="next">${onward}</div>${credit}
    </article>
    <aside class="right"><nav aria-label="Page sections">
      ${start ? '' : '<p class="micro">On this page</p>' + toc.join('')}
      <p class="micro">Source · ${revision.slice(0, 7)}</p>${sourceLinks}
    </nav></aside>
  </div>`,
  )
}
write(
  'sitemap.xml',
  `<?xml version="1.0" encoding="UTF-8"?>
<urlset xmlns="http://www.sitemaps.org/schemas/sitemap/0.9">
${urls.map((url) => `<url><loc>${url}</loc></url>`).join('\n')}
</urlset>
`,
)
