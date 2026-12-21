# OHPP website

Run `make -C site test-unit-site` from a checkout with Git, Make and Node.js 24 with npm. Open `site/dist/index.html` to preview the result. The build replaces `site/dist` and installs the locked dependencies on first use.

Edit the [specification](../docs/04-specification/README.md), [quick start](../docs/06-getting-started/01-quick-start.md) or [roadmap](../docs/roadmap.md) in the documentation tree. The builder reads the working files and links to the checkout revision. Commit local edits before relying on those revision links. Add new chapters to [the source list](inputs.mjs) and add the matching page title and description to [the metadata table](build.mjs). The homepage and identity guide live here.

Protocol CI checks local Markdown links on every pull request and builds and tests the website when its inputs change. For relevant pushes to main, GitHub Pages publishes the same artifact that passed the checks. The Pages source is GitHub Actions and the `github-pages` environment permits main. To correct published content, update the source on main. Generated pages stay out of the main branch.
