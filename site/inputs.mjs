// Build and CI use the same list. Paths are relative to the repository root.
export const specification = 'docs/04-specification/'
export const chapters = [
  ['specification', 'Overview', 'README.md'],
  ['messages', 'Message schemas', '01-message-schemas.md'],
  ['ceremonies', 'Ceremonies', '02-ceremonies.md'],
  ['security', 'Security', '03-security.md'],
  ['versioning', 'Versioning', '04-versioning.md'],
  ['conformance', 'Conformance', '06-conformance.md'],
  ['proposals', 'Proposals', '05-proposals.md'],
]
export const sources = new Map([
  ...chapters.map(([name, , file]) => [specification + file, name + '.html']),
  ['docs/06-getting-started/01-quick-start.md', 'start.html'],
  ['docs/roadmap.md', 'roadmap.html'],
])
export const downloads = new Map([
  [specification + 'examples/device-attestation.json', 'reference/device-attestation.json'],
  [specification + 'examples/conformance.json', 'reference/conformance.json'],
  [specification + 'schemas/ohpp-1.0.schema.json', 'reference/ohpp-1.0.schema.json'],
])
export function siteInput(file) {
  return (
    file.startsWith('site/') ||
    file.startsWith(specification) ||
    sources.has(file) ||
    ['LICENSE', 'README.md', 'demo/interop/README.md'].includes(file)
  )
}
