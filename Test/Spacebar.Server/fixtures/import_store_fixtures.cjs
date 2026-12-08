// Development only: extract the *literal response data* from the pinned upstream store routes.
// No upstream JavaScript is evaluated; the native server serves the resulting JSON itself.
const fs = require('node:fs');
const path = require('node:path');
const { execFileSync } = require('node:child_process');

const root = path.resolve(process.argv[2]);
const revision = 'fb69198aa297df1a01f4a6a50ff2d10e62523b85';
const ts = require(require.resolve('typescript', { paths: [root, path.resolve(__dirname, '../../Spacebar')] }));
const store = 'src/api/routes/store/published-listings/';

function literal(node) {
    if (ts.isStringLiteral(node)) return node.text;
    if (ts.isNumericLiteral(node)) return Number(node.text);
    if (node.kind === ts.SyntaxKind.TrueKeyword) return true;
    if (node.kind === ts.SyntaxKind.FalseKeyword) return false;
    if (node.kind === ts.SyntaxKind.NullKeyword) return null;
    if (ts.isArrayLiteralExpression(node)) return node.elements.map(literal);
    if (ts.isObjectLiteralExpression(node)) return Object.fromEntries(node.properties.map(property => {
        if (!ts.isPropertyAssignment(property) || property.name.text === undefined) throw Error('Non-literal property');
        return [property.name.text, literal(property.initializer)];
    }));
    throw Error(`Unsupported store fixture expression: ${node.getText()}`);
}

function extract(file, skuMap = false) {
    const source = execFileSync('git', ['-C', root, 'show', `${revision}:${store}${file}`], { encoding: 'utf8' });
    const tree = ts.createSourceFile(file, source, ts.ScriptTarget.Latest, true);
    const payloads = [];
    function visit(node) {
        if (skuMap && ts.isNewExpression(node) && node.expression.getText() === 'Map')
            payloads.push(Object.fromEntries(literal(node.arguments[0])));
        if (!skuMap && ts.isCallExpression(node) && node.expression.getText() === 'res.json')
            payloads.push(literal(node.arguments[0]));
        ts.forEachChild(node, visit);
    }
    visit(tree);
    if (payloads.length !== 1) throw Error(`Expected one literal payload in ${file}, got ${payloads.length}`);
    return payloads[0];
}

const fixtures = {
    skuListing: extract('skus.ts'), applicationListing: extract('applications/#application_id/index.ts'),
    skuPlans: extract('skus/#sku_id/subscription-plans.ts', true),
    applicationPlans: extract('applications/#application_id/subscription-plans.ts')
};
const destination = path.resolve(__dirname, '../../../Server/Spacebar.Server/API/Resources/Assets/store.json');
fs.writeFileSync(destination, JSON.stringify(fixtures, null, 2) + '\n');
