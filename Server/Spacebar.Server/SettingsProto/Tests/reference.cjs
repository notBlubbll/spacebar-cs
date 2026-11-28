// SPDX-License-Identifier: AGPL-3.0-or-later
// Test oracle only. Run against an npm-ci/build of spacebarchat/server@fb69198a.
// Execute its real Express handlers, entity getters/setters and OrmUtils. Substitute
// only the DB, event sink and routing middleware so a second database isn't required.
const assert = require('node:assert/strict');
const path = require('node:path');
const Module = require('node:module');
const root = path.resolve(process.argv[2]);
const load = Module.createRequire(path.join(root, 'package.json'));
const proto = load('discord-protos');
assert.equal(load('discord-protos/package.json').version, '1.2.427');
const db = new Map();
let event;
class Entity {
    static create(props) { return Object.assign(new this(), props); }
    static findOne({ where }) { return db.get(where.user_id); }
    save() { db.set(this.user_id, this); return this; }
}
const original = Module._load;
const mocks = {
    '@spacebar/extensions': {},
    '@spacebar/api/middlewares': { route: () => (_req, _res, next) => next() },
    './BaseClass': { BaseClassWithoutId: Entity },
    './User': { User: { findOneOrFail: async () => ({}) } },
};
Module._load = function(id, parent, ...args) {
    if (Object.hasOwn(mocks, id) && (id.startsWith('@spacebar/') || parent.filename.endsWith('UserSettingsProtos.js')))
        return mocks[id];
    return original.call(this, id, parent, ...args);
};
mocks['@spacebar/util'] = { ...load('./dist/util/imports/OrmUtils.js'), emitEvent: async e => { event = e.data; } };
mocks['@spacebar/database'] = load('./dist/database/entities/UserSettingsProtos.js');
const routes = [null, ...[1, 2].map(type => load(`./dist/api/routes/users/@me/settings-proto/${type}.js`).default)];
Module._load = original;

const uint64 = '18446744073709551615';
const nextId = '9007199254740993';
const types = [null, proto.PreloadedUserSettings, proto.FrecencyUserSettings];
const defaults = { versions: {} };
const cases = [];

// Populate every root section and leaf in the pinned descriptors, including wrapper
// presence, map entries, packed repeated values, enum names, bytes and timestamps.
function scalar(code) {
    switch (code) {
        case 1: case 2: return 0.123456789;
        case 3: return '-9223372036854775808';
        case 4: case 6: return uint64;
        case 8: return true;
        case 9: return 'settings';
        case 12: return '/wAB';
        default: return 2;
    }
}
function leaf(field) {
    if (field.kind === 'message') return sample(field.T());
    if (field.kind === 'enum') return 1;
    return scalar(field.T);
}
function sample(type) {
    if (type.typeName === 'google.protobuf.Timestamp') return '2025-08-21T01:02:03.123456789Z';
    if (type.typeName.startsWith('google.protobuf.')) return scalar(type.fields[0].T);
    const message = {}, oneofs = new Set();
    for (const field of type.fields) {
        if (field.oneof && oneofs.has(field.oneof)) continue;
        oneofs.add(field.oneof);
        if (field.kind === 'map') {
            const key = field.K === 6 ? nextId : field.K === 9 ? 'sample' : '3';
            message[field.jsonName] = { [key]: leaf(field.V) };
        } else if (field.repeat) message[field.jsonName] = [leaf(field), leaf(field)];
        else message[field.jsonName] = leaf(field);
    }
    return message;
}
async function invoke(type, method, json, body = {}, atomic = false) {
    const endpoint = routes[type].stack.find(layer => layer.route?.path === (json ? '/json' : '/') && layer.route.methods[method]);
    let result;
    event = null;
    await endpoint.route.stack.at(-1).handle({ body, query: { atomic: String(atomic) }, user_id: nextId }, { json: data => { result = data; } });
    cases.push({ type, method, json, body, atomic, result, event });
}
async function reads(type) {
    await invoke(type, 'get', false);
    await invoke(type, 'get', true);
}
async function run() {
    for (const type of [1, 2]) {
        await reads(type);
        const all = sample(types[type]);
        all.versions = { clientVersion: 17, serverVersion: 31, dataVersion: 11 };
        await invoke(type, 'patch', true, { settings: all });
        await reads(type);
        await invoke(type, 'patch', true, { settings: defaults, required_data_version: 1 }, true); // stale: no event
        const input = type === 1 ? {
            privacy: { restrictedGuildIds: [nextId] },
            guildFolders: { folders: [{ id: '-1', name: '', guildIds: [nextId] }] },
            localization: { timezoneOffset: 0 },
            voiceAndVideo: { soundboardSettings: { volume: 0.1 } },
            appearance: { theme: 'MIDNIGHT' },
        } : {
            favoriteStickers: { stickerIds: [nextId] },
            guildAndChannelFrecency: { guildAndChannels: { [nextId]: { recentUses: [uint64], score: -8 } } },
            favoriteGifs: { gifs: { '11': { src: 'eleven' }, '3': { src: 'three' } } },
        };
        const encoded = types[type].toBinary(types[type].fromJson(input));
        // A future field is accepted in binary and disappears on the TS JSON merge round trip.
        const wire = Buffer.concat([encoded, Buffer.from([0xf8, 0x07, 0x01])]).toString('base64').replace(/=+$/, '');
        await invoke(type, 'patch', false, { settings: wire, required_data_version: 0 }, true);
        await reads(type);
        await invoke(type, 'patch', true, { settings: { versions: { clientVersion: 3 }, ...input } });
        await reads(type);
    }
    // Every arm of the oneof, explicit false/zero wrappers and out-of-schema enum numbers.
    for (const filter of [{ presetOption: 0 }, { customAsset: { id: uint64 } }, { blur: { useBlur: false } }])
        await invoke(1, 'patch', true, { settings: { voiceAndVideo: filter, inbox: { currentTab: 101 }, status: { showCurrentGame: false } } });
    await reads(1);
    assert.throws(() => proto.PreloadedUserSettings.fromJson({ futureSetting: true }));
    process.stdout.write(JSON.stringify(cases));
}
run().catch(error => { console.error(error); process.exitCode = 1; });
