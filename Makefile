.PHONY: help conformance verify

help:
	@echo 'make conformance [BUNDLE=path]  Check examples and a fresh Alternate or supplied capture'
	@echo 'make verify                     Check local links, conformance and the website'
	@echo 'Set OHPP_REPOS to a directory of local peer repositories to avoid GitHub fetches.'

conformance:
	python3 tools/conformance.py

.PHONY: check-links
check-links:
	python3 tools/check-links.py

verify: check-links conformance
	$(MAKE) -C site test-unit-site
