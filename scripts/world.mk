# World reuses the standard service definitions but owns its entire backing tier.
WORLD = docker compose --progress quiet -p ohpp-$(STACK_ID)-world \
	-f docker-compose.backing.yml -f docker-compose.apps.yml \
	-f docker-compose.substitution.yml -f docker-compose.world.yml \
	--profile backing --profile apps --profile tools

.PHONY: world world-cli world-owner world-stop _world-check
world world-cli world-owner world-stop: override OHPP_DB_NAME := ohpp_$(STACK_ID)_world
world world-cli world-owner world-stop: _world-check

# Check the actual merge before creating or removing resources. Never print
# the resolved environment, which includes the local demo credentials.
_world-check:
	@$(WORLD) config --format json | node -e "\
		const { name, networks, volumes } = JSON.parse(require('fs').readFileSync(0)); \
		const resources = [...Object.values(networks), ...Object.values(volumes)]; \
		if (name !== 'ohpp-$(STACK_ID)-world' || resources.some(r => r.external || !r.name.startsWith(name + '_'))) \
			throw Error('World requires private project networks and volumes');"

world: sdks/node/node_modules/.package-lock.json ## Start World with an isolated database and identity service
	python3 scripts/gen-keycloak-redirects.py --check
	$(MAKE) build-node-sdk
	$(WORLD) build cli
	$(WORLD) up --build -d --wait $(APP_SERVICES) alternate
	# Check internal TLS and the forwarding callback origin before advertising the demo.
	$(WORLD) exec -T resolver curl --fail --fail-early --silent --show-error \
		--cacert /certs/ca_bundle.crt --retry 5 --retry-connrefused --max-time 10 \
		'https://{bank,insurance-claims,pizza,marketplace,alternate}:8443/.well-known/ohpp/app-metadata' \
		https://resolver:8443/.well-known/ohpp/metadata http://portal/ http://agent/ >/dev/null
	@echo "World: http://localhost:$(OHPP_PORT_LANDING)   CLI: make world-cli   Remove: make world-stop"

world-cli: ## Choose a World provider and answer a select request
	$(WORLD) run --rm --no-deps cli --choose --world

world-owner: ## As the Alternate owner, link a delegate, grant or withdraw forwarding
	@$(WORLD) exec -T -e ACTION -e REQUEST_ID alternate node --input-type=module < demo/interop/alternate/world-owner.mjs

world-stop: ## Remove only this World project, including its database and certificates
	$(WORLD) down --volumes --remove-orphans
