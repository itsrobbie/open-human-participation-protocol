# OHPP World landing page — a self-contained static site (no build, no backend,
# no DB, no auth). It only links out to the other services; it never proxies or
# depends on them, so it starts instantly and works whether or not they are up.
FROM nginx:alpine
# The standard nginx entrypoint renders the tenant's links at container start.
ENV NGINX_ENVSUBST_OUTPUT_DIR=/usr/share/nginx/html OHPP_WORLD=0 \
    OHPP_PORT_BANK=5010 OHPP_PORT_INSURANCE=5020 OHPP_PORT_PIZZA=5030 \
    OHPP_PORT_MARKETPLACE=5040 OHPP_PORT_AGENT=5070 OHPP_PORT_PORTAL=3000 OHPP_PORT_RESOLVER_HTTP=5050
COPY public/assets /usr/share/nginx/html/assets
COPY public/index.html /etc/nginx/templates/index.html.template
COPY nginx.conf /etc/nginx/conf.d/default.conf
EXPOSE 80
