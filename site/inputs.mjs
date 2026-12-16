// Build and CI use the same list. Paths are relative to the repository root.
export const specification = 'docs/04-specification/'
export const chapters = [
  ['specification', 'Overview', 'README.md'],
  ['messages', 'Message schemas', '01-message-schemas.md'],
  ['ceremonies', 'Ceremonies', '02-ceremonies.md'],
  ['security', 'Security', '03-security.md'],
  ['versioning', 'Versioning', '04-versioning.md'],
  ['proposals', 'Proposals', '05-proposals.md'],
]
export const sources = new Map([
  ...chapters.map(([name, , file]) => [specification + file, name + '.html']),
  ['docs/06-getting-started/01-quick-start.md', 'start.html'],
  ['docs/roadmap.md', 'roadmap.html'],
])
export const vector = specification + 'examples/device-attestation.json'
export function siteInput(file) {
  return (
    file.startsWith('site/') ||
    file.startsWith(specification) ||
    sources.has(file) ||
    ['LICENSE', 'README.md', 'demo/interop/README.md'].includes(file)
  )
}
