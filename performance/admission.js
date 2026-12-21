import http from 'k6/http';
import { Counter, Trend } from 'k6/metrics';
import exec from 'k6/execution';

const base = __ENV.BASE_URL || 'http://127.0.0.1:8080';
const attempts = Number(__ENV.ATTEMPTS || 10000);
const vus = Number(__ENV.VUS || 24);
const stock = Number(__ENV.STOCK || 100);
const mode = __ENV.MODE || 'Redis';
const created = new Counter('purchase_created');
const soldOut = new Counter('purchase_sold_out');
const unexpected = new Counter('purchase_unexpected');
const latency = new Trend('purchase_latency', true);

export const options = {
  scenarios: { purchase: { executor: 'shared-iterations', vus, iterations: attempts, maxDuration: '90s' } },
  thresholds: {
    purchase_created: [`count==${Math.min(stock, attempts)}`],
    purchase_unexpected: ['count==0'],
    iterations: [`count==${attempts}`],
  },
  summaryTrendStats: ['p(95)'],
};

function auth(token, extra = {}) {
  return { headers: { 'Content-Type': 'application/json', Authorization: `Bearer ${token}`, ...extra } };
}

function call(method, path, params, body, expected) {
  const response = http.request(method, base + '/api/v1' + path, body === undefined ? null : JSON.stringify(body), params);
  if (response.status !== expected) throw new Error(`${method} ${path} returned ${response.status}, expected ${expected}`);
  return response;
}

function login(username) {
  return call('POST', '/auth/login', auth(''), { username, password: __ENV.DEMO_PASSWORD || '123456' }, 200).json('accessToken');
}

export function setup() {
  const admin = login('admin');
  const customers = [login('user1'), login('user2'), login('user3')];
  const category = call('GET', '/admin/categories', auth(admin), undefined, 200).json().find(item => item.slug === 'dresses');
  if (!category) throw new Error('Seed the demo catalog first');
  const run = Date.now();
  const product = call('POST', '/admin/products', auth(admin), {
    categoryId: category.id, name: `Benchmark ${mode} ${run}`, description: 'Dedicated purchase benchmark stock.',
    isActive: true,
  }, 201).json();
  const variant = call('POST', `/admin/products/${product.id}/variants`, auth(admin), {
    sku: `BENCH-${mode}-${run}`, name: 'Navy / M', price: 19, isActive: true,
  }, 201).json();
  call('POST', `/admin/inventory/${variant.id}/adjustments`, auth(admin, { 'If-Match': '"0"' }), { delta: stock }, 200);
  return { admin, customers, product: product.id, variant: variant.id, run };
}

export default function (data) {
  const index = exec.scenario.iterationInTest;
  const response = http.post(base + '/api/v1/orders', JSON.stringify({ variantId: data.variant, quantity: 1 }),
    { ...auth(data.customers[index % data.customers.length], { 'Idempotency-Key': `benchmark-${data.run}-${index}` }),
      responseCallback: http.expectedStatuses(201, 409), tags: { name: 'purchase' } });
  latency.add(response.timings.duration);
  const createdOrder = response.status === 201;
  const depleted = response.status === 409 && response.json('code') === 'sold_out';
  created.add(createdOrder ? 1 : 0);
  soldOut.add(depleted ? 1 : 0);
  unexpected.add(createdOrder || depleted ? 0 : 1);
}

export function teardown(data) {
  const final = call('GET', `/admin/inventory/${data.variant}`, auth(data.admin), undefined, 200).json();
  const oversold = Math.max(0, final.reserved - final.onHand);
  console.log(JSON.stringify({ mode, variantId: data.variant, vus, attempts, ...final, oversold }));
  if (oversold || final.onHand !== stock || final.reserved !== Math.min(stock, attempts) ||
      final.available !== stock - Math.min(stock, attempts)) {
    throw new Error('The benchmark inventory invariants did not hold');
  }
  const product = call('GET', `/admin/products/${data.product}`, auth(data.admin), undefined, 200);
  call('DELETE', `/admin/products/${data.product}`, auth(data.admin, { 'If-Match': product.headers.Etag }), undefined, 204);
}

export function handleSummary(data) {
  const values = name => data.metrics[name]?.values ?? {};
  return { stdout: JSON.stringify({
    mode, configuredAttempts: attempts, vus, completed: values('iterations').count,
    created: values('purchase_created').count, soldOut: values('purchase_sold_out').count,
    unexpected: values('purchase_unexpected').count, requestsPerSecond: values('iterations').rate,
    p95Milliseconds: values('purchase_latency')['p(95)'],
  }) + '\n' };
}
