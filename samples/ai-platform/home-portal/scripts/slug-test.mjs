#!/usr/bin/env node
// Tests src/slug.ts against the shared slug vectors (the same file the CLI's tests read).
import { readFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';
import ts from 'typescript';

const root = join(dirname(fileURLToPath(import.meta.url)), '..');
const source = readFileSync(join(root, 'src', 'slug.ts'), 'utf8');
const js = ts.transpileModule(source, { compilerOptions: { module: ts.ModuleKind.ESNext, target: ts.ScriptTarget.ES2022 } }).outputText;
const { slug } = await import(`data:text/javascript;base64,${Buffer.from(js).toString('base64')}`);

const vectors = JSON.parse(readFileSync(join(root, 'scripts', 'slug-vectors.json'), 'utf8'));
let failed = 0;
for (const [input, expected] of vectors) {
  const actual = slug(input);
  if (actual !== expected) {
    failed++;
    console.error(`FAIL slug(${JSON.stringify(input)}) = ${JSON.stringify(actual)}, expected ${JSON.stringify(expected)}`);
  }
}
console.log(failed ? `${failed} of ${vectors.length} slug vectors failed` : `ok ${vectors.length} slug vectors`);
process.exit(failed ? 1 : 0);
