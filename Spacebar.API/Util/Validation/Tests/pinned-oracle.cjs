// SPDX-License-Identifier: AGPL-3.0-or-later
// Development only. Supply a prebuilt, pinned upstream checkout with its own npm dependencies.
// Writes schema inputs, validity and mutated accepted values using upstream's actual Ajv.
const fs = require('node:fs');
const path = require('node:path');
const { createRequire } = require('node:module');
const upstream = path.resolve(process.argv[2]);
const upstreamRequire = createRequire(path.join(upstream, 'package.json'));
const Ajv = upstreamRequire('ajv');
const ajv = new Ajv({ allErrors: true, parseDate: true, allowDate: true, coerceTypes: true,
    messages: true, strict: true, strictRequired: true, allowUnionTypes: true, discriminator: true });
upstreamRequire('ajv-formats')(ajv);
function asset(file) {
    const bytes = fs.readFileSync(path.join(upstream, 'assets', file));
    const native = fs.readFileSync(path.join(__dirname, '../../../Resources/Assets', file));
    // git on Windows may check out LF JSON as CRLF.
    if (bytes.toString().replaceAll('\r\n', '\n') !== native.toString().replaceAll('\r\n', '\n')) throw Error('Asset mismatch: ' + file);
    return JSON.parse(bytes.toString().replaceAll('#/definitions/', ''));
}
const schemas = asset('schemas.json');
for (const [name, schema] of Object.entries(schemas)) ajv.addSchema(schema, name);
const names = new Set();
for (const methods of Object.values(asset('openapi.json').paths)) for (const op of Object.values(methods)) {
    const ref = op.requestBody?.content['application/json'].schema.$ref;
    if (ref) names.add(ref.split('/').at(-1));
}
names.delete('SettingsProtoUpdateJsonSchema');
// ContractRoutes.cs also binds PATCH member-verification, which the generated OpenAPI
// document omits because its route file exports more than one router.
names.add('GuildMemberVerificationModifySchema');

function sample(s, depth = 0) {
    if (depth > 12) return null;
    if (s.$ref) return sample(schemas[s.$ref], depth + 1);
    if (s.anyOf) return sample(s.anyOf[0], depth + 1);
    if (Object.hasOwn(s, 'const')) return s.const;
    if (s.enum) return s.enum[0];
    const type = Array.isArray(s.type) ? s.type[0] : s.type;
    if (type === 'object') return Object.fromEntries((s.required || []).map(k => [k, sample(s.properties[k], depth + 1)]));
    if (type === 'array') return Array.isArray(s.items) ? s.items.map(i => sample(i, depth + 1)) : [];
    if (type === 'string') return ({ email: 'tester@example.com', 'date-time': '2024-02-29T12:00:00Z', byte: 'YQ==' })[s.format] || 'a'.repeat(Math.max(1, s.minLength ?? 1));
    if (type === 'integer' || type === 'number') return 1;
    if (type === 'boolean') return true;
    return null;
}

for (const name of Array.from(names).sort()) {
    const s = schemas[name], base = sample(s), validate = ajv.getSchema(name);
    const examples = new Set();
    const add = x => examples.add(JSON.stringify(x));
    [base, {}, [], { unexpected: true }].forEach(add);
    for (const [k, property] of Object.entries(s.properties || {})) {
        for (const v of [sample(property), null, false, '1', {}, []]) add({ ...base, [k]: v });
        if (property.maxLength != null) add({ ...base, [k]: 'x'.repeat(property.maxLength + 1) });
    }
    for (const raw of examples) {
        const input = JSON.parse(raw), normalized = JSON.parse(raw);
        const valid = validate(normalized);
        console.log(JSON.stringify({schema:name, input, valid, normalized:valid ? normalized : undefined}));
    }
}
