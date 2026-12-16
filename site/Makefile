.PHONY: test-unit-site
test-unit-site: node_modules/.package-lock.json
	node --test --test-reporter=tap build.test.mjs
	node build.mjs
	node check.mjs

node_modules/.package-lock.json: package-lock.json package.json
	npm ci --ignore-scripts --no-fund --no-audit
