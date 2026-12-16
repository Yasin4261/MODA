import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { mkdtempSync, mkdirSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import { test } from 'node:test';

const checker = resolve('tests/openapi-compatibility.mjs');
const baseline = () => ({
  formatVersion: 1,
  documents: {
    public: {
      paths: { '/products': { get: { responses: { '200': { content: {
        'application/json': { schema: { $ref: '#/components/schemas/Product' } },
      } } } } } },
      components: { schemas: { Product: {
        type: 'object', properties: { title: { type: 'string' } },
      } } },
    },
  },
});
function compare(current, approvals = []) {
  const dir = mkdtempSync(join(tmpdir(), 'moda-openapi-'));
  try {
    mkdirSync(join(dir, 'docs/ai'), { recursive: true });
    writeFileSync(join(dir, 'docs/ai/openapi-breaking-changes.json'), JSON.stringify(approvals));
    writeFileSync(join(dir, 'base.json'), JSON.stringify(baseline()));
    writeFileSync(join(dir, 'current.json'), JSON.stringify(current));
    return spawnSync(process.execPath, [checker, 'base.json', 'current.json', 'abc123'], { cwd: dir, encoding: 'utf8' });
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
}

test('allows new operations and documentation changes', () => {
  const current = baseline();
  current.documents.public.paths['/products'].get.summary = 'List products';
  current.documents.public.paths['/categories'] = { get: { responses: {} } };
  assert.equal(compare(current).status, 0);
});
test('detects removed operations', () => {
  const current = baseline();
  delete current.documents.public.paths['/products'];
  assert.equal(compare(current).status, 1);
});
test('detects changes in referenced schemas, including properties named title', () => {
  const current = baseline();
  current.documents.public.components.schemas.Product.properties.title.type = 'integer';
  assert.equal(compare(current).status, 1);
});
test('requires an exception for the exact base commit', () => {
  const current = baseline();
  delete current.documents.public.paths['/products'];
  const approval = { baseCommit: 'abc123', issue: '#69', reason: 'Approved contract migration' };
  assert.equal(compare(current, [approval]).status, 0);
  assert.equal(compare(current, [{ ...approval, baseCommit: 'different' }]).status, 1);
});
