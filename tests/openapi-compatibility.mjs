import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';

const [baseFile, currentFile, baseCommit] = process.argv.slice(2);
assert.ok(baseFile && currentFile && baseCommit, 'Usage: node tests/openapi-compatibility.mjs BASE CURRENT BASE_COMMIT');
const read = file => JSON.parse(readFileSync(file, 'utf8'));
const base = read(baseFile);
const current = read(currentFile);
assert.equal(base.formatVersion, 1);
assert.equal(current.formatVersion, 1);
const methods = new Set(['get', 'put', 'post', 'delete', 'options', 'head', 'patch', 'trace']);
// Documentation-only changes do not affect generated clients or wire contracts.
const annotations = new Set(['description', 'summary', 'title', 'example', 'examples', 'externalDocs', 'tags']);
const dictionaries = new Set(['properties', 'schemas', 'parameters', 'headers', 'responses', 'content', 'securitySchemes']);
function normalized(value, dictionary = false) {
  if (Array.isArray(value)) return value.map(item => normalized(item));
  if (!value || typeof value !== 'object') return value;
  return Object.fromEntries(Object.keys(value).filter(key => dictionary || !annotations.has(key)).sort()
    .map(key => [key, normalized(value[key], dictionaries.has(key))]));
}
function fingerprint(document, operation) {
  const references = {};
  function visit(value) {
    if (!value || typeof value !== 'object') return;
    if (typeof value.$ref === 'string') {
      const ref = value.$ref;
      assert.ok(ref.startsWith('#/'), `External reference is unsupported: ${ref}`);
      if (!(ref in references)) {
        references[ref] = null;
        const target = ref.slice(2).split('/').reduce((node, part) =>
          node?.[part.replace(/~1/g, '/').replace(/~0/g, '~')], document);
        assert.ok(target, `Unresolved reference: ${ref}`);
        references[ref] = target;
        visit(target);
      }
    }
    for (const child of Object.values(value)) visit(child);
  }
  visit(operation);
  const security = operation.security ?? document.security;
  if (security) {
    for (const requirement of security) {
      for (const scheme of Object.keys(requirement)) {
        const ref = `#/components/securitySchemes/${scheme}`;
        const target = document.components?.securitySchemes?.[scheme];
        assert.ok(target, `Unresolved security scheme: ${scheme}`);
        references[ref] = target;
        visit(target);
      }
    }
  }
  return JSON.stringify(normalized({ operation, security, references }));
}

const changes = [];
for (const [name, oldDocument] of Object.entries(base.documents)) {
  const nextDocument = current.documents[name];
  if (!nextDocument) {
    changes.push(`${name}: document removed`);
    continue;
  }
  for (const [path, item] of Object.entries(oldDocument.paths)) {
    for (const [method, operation] of Object.entries(item)) {
      if (!methods.has(method)) continue;
      const next = nextDocument.paths?.[path]?.[method];
      if (!next || fingerprint(oldDocument, operation) !== fingerprint(nextDocument, next)) {
        changes.push(`${name}: ${method.toUpperCase()} ${path}`);
      }
    }
  }
}
if (changes.length) {
  const approvals = read('docs/ai/openapi-breaking-changes.json');
  const approval = approvals.find(entry => entry.baseCommit === baseCommit &&
    typeof entry.issue === 'string' && /^#[1-9]\d*$/.test(entry.issue) &&
    typeof entry.reason === 'string' && entry.reason.trim().length >= 12);
  console.error('Potentially breaking changes:\n' + changes.join('\n'));
  if (!approval) {
    console.error('Record a reviewed exception for the exact base commit in docs/ai/openapi-breaking-changes.json.');
    process.exitCode = 1;
  } else {
    console.error(`Reviewed exception ${approval.issue}: ${approval.reason}`);
  }
} else {
  console.log('OpenAPI contracts are compatible with the base commit.');
}
