import { it } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';

const config = readFileSync(new URL('../nginx.conf', import.meta.url), 'utf8');
const routes = [...config.matchAll(/^\s+~(\^\S+\$)\s+http:\/\/([\w-]+:\d+);$/gm)];
function destination(method, path) {
  return routes.find(([, pattern]) => new RegExp(pattern).test(method + ':/api/' + path))?.[2];
}

it('routes only the customer methods to the internal company listeners', () => {
  for (const [host, get, post] of [
    ['pizza:5030', ['menu', 'ohpp/status', 'orders/abc123/status'], ['orders']],
    ['bank:5010', ['accounts', 'transfers/r_1/status?accountId=demo-account'], ['transfers']],
    ['marketplace:5040', ['products?sortBy=price', 'purchases/p-1/status'], ['purchases']],
    ['insurance-claims:5020', ['policies', 'claims/c-1/participation/status'],
      ['claims', 'claims/c-1/participation?scenario=SelectDisposition']],
  ]) {
    for (const path of [...get, ...post]) {
      const method = get.includes(path) ? 'GET' : 'POST';
      assert.equal(destination(method, path), host, path);
      for (const other of ['GET', 'POST', 'PUT', 'DELETE'].filter(value => value !== method)) {
        assert.equal(destination(other, path), undefined);
      }
    }
  }
  assert.match(config, /map "\$request_method:\$request_uri" \$company\s*\{\s*default "";/);
  assert.deepEqual(config.match(/proxy_pass [^;]+;/g), ['proxy_pass $company;']);
  assert.match(config, /if \(\$company = ""\) \{ return 404; \}/);
});

it('excludes other scenarios, broader query strings, connection controls and replies', () => {
  for (const path of ['orders/ohpp-pizza/status', 'ohpp/disconnect', 'ohpp/generate-challenge', 'history',
    'claims/c-1/participation?scenario=Text', 'purchases/1/grant', 'purchases/1/cancel',
    'transfers/1/status?accountId=a&accountId=b', 'claims/draft', 'requests/1/answer', 'accounts/1/payees']) {
    for (const method of ['POST', 'GET']) assert.equal(destination(method, path), undefined, path);
  }
});
