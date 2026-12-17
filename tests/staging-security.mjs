import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';
import path from 'node:path';

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const composePrefix = [
  'compose',
  '--project-name', 'moda-staging-hardening',
  '--env-file', '/dev/null',
  '-f', 'compose.yaml',
  '-f', 'compose.staging.yaml'
];

function compose(args, environment = process.env) {
  const result = spawnSync('docker', [...composePrefix, ...args], {
    cwd: root,
    env: environment,
    encoding: 'utf8',
    maxBuffer: 8 * 1024 * 1024
  });
  assert.equal(result.error, undefined, 'Docker Compose could not be started.');
  return result;
}

const configurationResult = compose([
  '--profile', 'local-development',
  '--profile', 'test',
  'config', '--format', 'json'
]);
assert.equal(configurationResult.status, 0, 'Staging Compose configuration did not resolve.');
const configuration = JSON.parse(configurationResult.stdout);

const applicationServices = ['api', 'checkout', 'identity', 'inventory', 'payments', 'fulfillment', 'promotions', 'engagement'];
for (const serviceName of applicationServices) {
  const environment = configuration.services[serviceName]?.environment;
  assert.ok(environment, `Staging configuration is missing ${serviceName}.`);
  assert.equal(environment.ASPNETCORE_ENVIRONMENT, 'Staging', `${serviceName} must run in Staging.`);
}

assert.equal(configuration.services.checkout.environment.PaymentSimulatorEnabled, 'false');
assert.equal(configuration.services.checkout.environment.SyntheticShippingEnabled, 'false');
assert.equal(configuration.services.payments.environment.PaymentSimulatorEnabled, 'false');
assert.equal(configuration.services.promotions.environment.ServiceKey,
  configuration.services.promotions.environment.PromotionsKey,
  'Promotions keeps its service credential alias consistent.');
assert.deepEqual(configuration.services.mailpit.profiles, ['local-development'],
  'Mailpit must be limited to the local-development profile.');
assert.deepEqual(configuration.services['catalog-test'].profiles, ['test'],
  'The catalog fixture must remain opt-in.');

const identityEnvironment = configuration.services.identity.environment;
for (const fixtureSetting of [
  'Mfa__DevelopmentSecret',
  'DemoPasswords__admin',
  'DemoPasswords__deniz',
  'DemoPasswords__kiyi',
  'DemoPasswords__adim'
]) {
  assert.ok(identityEnvironment[fixtureSetting] == null || identityEnvironment[fixtureSetting] === '',
    `Staging must remove ${fixtureSetting}.`);
}

const requiredSecretInputs = [
  'POSTGRES_PASSWORD', 'INVENTORY_PASSWORD', 'IDENTITY_PASSWORD', 'CHECKOUT_PASSWORD',
  'PAYMENTS_PASSWORD', 'FULFILLMENT_PASSWORD', 'PROMOTIONS_PASSWORD', 'ENGAGEMENT_PASSWORD',
  'INVENTORY_KEY', 'IDENTITY_KEY', 'CHECKOUT_KEY', 'PROMOTIONS_KEY', 'FULFILLMENT_KEY',
  'PAYMENTS_KEY', 'ENGAGEMENT_KEY', 'CHECKOUT_ADMIN_KEY', 'FULFILLMENT_ADMIN_KEY', 'PAYMENTS_ADMIN_KEY',
  'CHECKOUT_PROMOTIONS_KEY', 'PAYMENT_WEBHOOK_SECRET'
];
const inputSecrets = requiredSecretInputs.map(name => {
  const value = process.env[name];
  assert.ok(value && Buffer.byteLength(value, 'utf8') >= 32, `${name} must be a strong staging secret.`);
  return [name, value];
});
for (let index = 0; index < inputSecrets.length; index += 1) {
  for (let otherIndex = index + 1; otherIndex < inputSecrets.length; otherIndex += 1) {
    assert.notEqual(inputSecrets[index][1], inputSecrets[otherIndex][1],
      `${inputSecrets[index][0]} and ${inputSecrets[otherIndex][0]} must be distinct.`);
  }
}

const runningResult = compose(['ps', '--services', '--status', 'running']);
assert.equal(runningResult.status, 0, 'Could not inspect the staging service set.');
const runningServices = new Set(runningResult.stdout.split(/\r?\n/).filter(Boolean));
for (const serviceName of applicationServices) {
  assert.ok(runningServices.has(serviceName), `${serviceName} did not start in Staging.`);
}
assert.ok(!runningServices.has('mailpit'), 'Mailpit must not run in Staging.');
assert.ok(!runningServices.has('catalog-test'), 'Development catalog fixtures must not run in Staging.');

let negativeCaseCount = 0;
function expectStartupRejection(serviceName, setting, value, expectedMessage) {
  const result = compose(['run', '--no-deps', '--rm', '-e', `${setting}=${value}`, serviceName]);
  const output = `${result.stdout ?? ''}\n${result.stderr ?? ''}`;
  assert.notEqual(result.status, 0, `${serviceName} accepted an unsafe ${setting} value.`);
  assert.ok(output.includes(expectedMessage),
    `${serviceName} rejected ${setting} without the expected safe validation message.`);
  negativeCaseCount += 1;
}

const requiredComposeInputs = [
  ...requiredSecretInputs,
  'MODA_PUBLIC_BASE_URL', 'MODA_EMAIL_FROM_ADDRESS', 'MODA_SMTP_HOST', 'MODA_SMTP_PORT',
  'MODA_BOOTSTRAP_ADMIN_EMAIL'
];
for (const name of requiredComposeInputs) {
  const environment = { ...process.env };
  delete environment[name];
  const result = compose(['config', '--quiet'], environment);
  const output = `${result.stdout ?? ''}\n${result.stderr ?? ''}`;
  assert.notEqual(result.status, 0, `Staging Compose accepted missing ${name}.`);
  assert.ok(output.includes(name), `Staging Compose did not identify missing ${name}.`);
  negativeCaseCount += 1;
}

const withoutBootstrapPassword = { ...process.env };
delete withoutBootstrapPassword.MODA_BOOTSTRAP_ADMIN_PASSWORD;
const restartConfiguration = compose(['config', '--quiet'], withoutBootstrapPassword);
assert.equal(restartConfiguration.status, 0,
  'Staging Compose must allow restarts after removing the one-time bootstrap password.');

const databaseCases = [
  ['api', 'moda', 'moda-local', 'CHECKOUT_KEY', 'CheckoutKey'],
  ['checkout', 'checkout', 'checkout-local', 'CHECKOUT_KEY', 'ServiceKey'],
  ['identity', 'identity', 'identity-local', 'IDENTITY_KEY', 'ServiceKey'],
  ['inventory', 'inventory', 'inventory-local', 'INVENTORY_KEY', 'InventoryKey'],
  ['payments', 'payments', 'payments-local', 'PAYMENTS_KEY', 'ServiceKey'],
  ['fulfillment', 'fulfillment', 'fulfillment-local', 'FULFILLMENT_KEY', 'ServiceKey'],
  ['engagement', 'engagement', 'engagement-local', 'ENGAGEMENT_KEY', 'ServiceKey'],
  ['promotions', 'promotions', 'promotions-local', 'PROMOTIONS_KEY', 'ServiceKey']
];

const credentialCases = [
  ['api', 'CheckoutAdminKey', 'local-checkout-admin-gateway-key-please-rotate-0001', 'CheckoutAdminKey'],
  ['api', 'CheckoutKey', 'local-checkout-key', 'CheckoutKey'],
  ['api', 'EngagementKey', 'local-engagement-key', 'EngagementKey'],
  ['engagement', 'ServiceKey', 'local-engagement-key', 'ServiceKey'],
  ['api', 'PromotionsKey', 'local-promotions-key', 'PromotionsKey'],
  ['api', 'PaymentsAdminKey', 'local-payments-admin-gateway-key-please-rotate-0001', 'PaymentsAdminKey'],
  ['api', 'PaymentsKey', 'local-payments-key', 'PaymentsKey'],
  ['api', 'FulfillmentKey', 'local-fulfillment-key', 'FulfillmentKey'],
  ['api', 'FulfillmentAdminKey', 'local-fulfillment-admin-key-please-rotate-0001', 'FulfillmentAdminKey'],
  ['api', 'InventoryKey', 'local-inventory-key', 'InventoryKey'],
  ['api', 'IdentityKey', 'local-identity-key', 'IdentityKey'],
  ['checkout', 'ServiceKey', 'local-checkout-service-key', 'ServiceKey'],
  ['checkout', 'CheckoutAdminKey', 'local-checkout-admin-gateway-key-please-rotate-0001', 'CheckoutAdminKey'],
  ['checkout', 'InventoryKey', 'local-inventory-key', 'InventoryKey'],
  ['checkout', 'IdentityKey', 'local-identity-key', 'IdentityKey'],
  ['checkout', 'PaymentsKey', 'local-payments-key', 'PaymentsKey'],
  ['checkout', 'PromotionsKey', 'local-promotions-key', 'PromotionsKey'],
  ['checkout', 'CheckoutPromotionsKey', 'local-checkout-promotions-read-key-please-rotate-0001', 'CheckoutPromotionsKey'],
  ['identity', 'ServiceKey', 'local-identity-service-key', 'ServiceKey'],
  ['inventory', 'InventoryKey', 'local-inventory-key', 'InventoryKey'],
  ['fulfillment', 'ServiceKey', 'local-fulfillment-key', 'ServiceKey'],
  ['fulfillment', 'FulfillmentAdminKey', 'local-fulfillment-admin-key-please-rotate-0001', 'FulfillmentAdminKey'],
  ['fulfillment', 'CheckoutKey', 'local-checkout-key', 'CheckoutKey'],
  ['payments', 'ServiceKey', 'local-payments-service-key', 'ServiceKey'],
  ['payments', 'PaymentsAdminKey', 'local-payments-admin-gateway-key-please-rotate-0001', 'PaymentsAdminKey'],
  ['payments', 'PaymentWebhookSecret', 'local-payments-webhook-secret-please-rotate-0001', 'PaymentWebhookSecret'],
  ['payments', 'CheckoutKey', 'local-checkout-key', 'CheckoutKey'],
  ['payments', 'FulfillmentKey', 'local-fulfillment-key', 'FulfillmentKey'],
  ['promotions', 'ServiceKey', 'local-promotions-key', 'ServiceKey'],
  ['promotions', 'PromotionsKey', 'local-promotions-key', 'PromotionsKey'],
  ['promotions', 'InventoryKey', 'local-inventory-key', 'InventoryKey'],
  ['promotions', 'CheckoutPromotionsKey', 'local-checkout-promotions-read-key-please-rotate-0001', 'CheckoutPromotionsKey']
];

for (const [serviceName, databaseName, weakDefault, collidingInput, collidingSetting] of databaseCases) {
  const connectionString = `Host=${serviceName === 'api' ? 'db' : `${serviceName}-db`};Database=${databaseName};Username=${databaseName};Password=${weakDefault}`;
  expectStartupRejection(serviceName, 'ConnectionStrings__Store', connectionString,
    'ConnectionStrings:Store password');
  expectStartupRejection(serviceName, 'ConnectionStrings__Store',
    connectionString.replace(`Password=${weakDefault}`, `Password=${process.env[collidingInput]}`),
    `${collidingSetting} must differ from StoreDatabasePassword`);
  expectStartupRejection(serviceName, 'ConnectionStrings__Store',
    connectionString.replace(`Password=${weakDefault}`, 'Password='),
    'ConnectionStrings:Store password is required.');
}

for (const [serviceName, setting, localDefault, messageName] of credentialCases) {
  expectStartupRejection(serviceName, setting, '', `${messageName} is required.`);
  expectStartupRejection(serviceName, setting, localDefault,
    `${messageName} must be a non-local secret of at least 32 UTF-8 bytes outside Development.`);
}

const distinctCases = [
  ['api', 'CheckoutAdminKey', 'CHECKOUT_KEY', 'CheckoutKey must differ from CheckoutAdminKey'],
  ['checkout', 'CheckoutAdminKey', 'CHECKOUT_KEY', 'CheckoutAdminKey must differ from ServiceKey'],
  ['fulfillment', 'FulfillmentAdminKey', 'FULFILLMENT_KEY', 'FulfillmentAdminKey must differ from ServiceKey'],
  ['payments', 'PaymentsAdminKey', 'PAYMENTS_KEY', 'PaymentsAdminKey must differ from ServiceKey'],
  ['promotions', 'InventoryKey', 'PROMOTIONS_KEY', 'InventoryKey must differ from ServiceKey']
];
for (const [serviceName, setting, inputName, expectedMessage] of distinctCases) {
  expectStartupRejection(serviceName, setting, process.env[inputName], expectedMessage);
}

expectStartupRejection('checkout', 'PaymentSimulatorEnabled', 'true',
  'The local payment simulator may only be enabled in Development.');
expectStartupRejection('checkout', 'SyntheticShippingEnabled', 'true',
  'Synthetic delivery fees may only be enabled in Development.');
expectStartupRejection('payments', 'PaymentSimulatorEnabled', 'true',
  'The local payment simulator may only be enabled in Development.');
expectStartupRejection('identity', 'DemoPasswords__admin', 'admin-local',
  'DemoPasswords are allowed only in Development.');
expectStartupRejection('identity', 'Mfa__DevelopmentSecret',
  'JBSWY3DPEHPK3PXPJBSWY3DPEHPK3PXP',
  'Mfa:DevelopmentSecret is allowed only in Development');

process.stdout.write(`Staging Compose security checks passed (${negativeCaseCount} rejected startup cases).\n`);
