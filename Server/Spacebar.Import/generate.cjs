// SPDX-License-Identifier: AGPL-3.0-or-later
// Developer-only. Capture literal SQL emitted by the pinned upstream migration classes.
// Calls read Git objects, never execute the server, use an installed ORM, or open a database.
const { execFileSync } = require('node:child_process');
const { stripTypeScriptTypes } = require('node:module');
const { runInNewContext } = require('node:vm');
const { writeFileSync } = require('node:fs');
const { join } = require('node:path');

const [repo, mode, output] = process.argv.slice(2);
if (!repo || !output || !['bundle', 'march', 'april', 'current'].includes(mode)) {
    throw Error('Usage: node generate.cjs UPSTREAM_GIT bundle OUTPUT_DIR | march/april/current FIXTURE.sql');
}
const pin = ({march:'f5ecdd7fd2976ec2c3269cd2fede57a0d006b88f', april:'07bdc337eb1c6e527242c7852575ab45f49ee515'})[mode]
    ?? 'fb69198aa297df1a01f4a6a50ff2d10e62523b85';
const git = (...args) => execFileSync('git', ['-C', repo, ...args], { encoding: 'utf8' });
const prefix = ['march','april'].includes(mode) ? 'src/util/migration/postgres' : 'src/database/migration/postgres';
const files = git('ls-tree', '-r', '--name-only', pin, prefix).trim().split(/\r?\n/);
function migration(path) {
    const code = git('show', `${pin}:${path}`)
        .replace(/import \{[^}]*\} from "typeorm";/g, '').replace('export class ', 'class ');
    const name = /class (\w+) implements MigrationInterface/.exec(code)[1];
    return runInNewContext(stripTypeScriptTypes(code) + `\nnew ${name}()`);
}
async function capture(m, fixture) {
    const lines = [];
    await m.up({ query: async (sql, params, structured) => {
        if (params) throw Error('Unexpected parameterized migration: ' + m.name);
        if (structured) {
            // The only data-dependent pre-March migration enumerates guilds. Fixtures start empty.
            if (!fixture || sql !== 'SELECT id FROM guilds') throw Error('Unexpected SELECT: ' + m.name);
            return { records: [] };
        }
        lines.push(sql.trim().replace(/;?$/, ';'));
    } });
    return lines.join('\n');
}
async function main() {
    const all = files.map(migration).sort((a, b) => Number(a.name.slice(-13)) - Number(b.name.slice(-13)));
    const history = all.map(m => `${m.name.slice(-13)}\t${m.name}\n`).join('');
    const chunks = ['-- SPDX-License-Identifier: AGPL-3.0-or-later', `-- Derived from Spacebar ${pin} by generate.cjs.`, ''];
    const fixture = mode !== 'bundle';
    if (fixture) chunks.push(await capture(migration(prefix + '-initial.ts'), true));
    const march = 1771997061671, april = 1772404321404;
    for (const m of all) {
        const stamp = Number(m.name.slice(-13));
        if ((!fixture && stamp <= march) || (mode === 'march' && stamp > march) || (mode === 'april' && stamp > april)) continue;
        chunks.push(`-- migration ${m.name}`, await capture(m, fixture),
            `INSERT INTO public.migrations (timestamp,name) VALUES (${stamp},'${m.name}');`, '');
    }
    if (fixture) writeFileSync(output, 'BEGIN;\n' + chunks.join('\n') + '\nCOMMIT;\n');
    else {
        writeFileSync(join(output, 'PinnedHistory.tsv'), history);
        writeFileSync(join(output, 'Legacy.sql'), chunks.join('\n'));
    }
}
main().catch(e => { console.error(e); process.exitCode = 1; });
