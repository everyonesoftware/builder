import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { mkdir, mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import test from 'node:test';
import { prepareWindows } from '../scripts/prepare-windows-release.mjs';

const version = '0.1.42';
const sourceSha = 'a'.repeat(40);
const download = `Builder-${version}-win-x64.zip`;

async function fixture(t) {
  const root = await mkdtemp(join(tmpdir(), 'builder-release-'));
  t.after(() => rm(root, { force: true, recursive: true }));
  const input = join(root, 'input');
  const target = join(root, 'output');
  await Promise.all([mkdir(input), mkdir(target)]);
  const payload = Buffer.from('fixture archive bytes');
  const sha256 = createHash('sha256').update(payload).digest('hex');
  const manifest = { version, sourceSha, download, sha256 };
  await writeFile(join(input, download), payload);
  await writeFile(join(input, 'build.json'), JSON.stringify(manifest));
  return { input, target, payload, manifest, run: () => prepareWindows(input, target, version, sourceSha, `v${version}`) };
}

test('stages the preserved Windows archive with a standard checksum sidecar', async t => {
  const { target, payload, manifest, run } = await fixture(t);
  const { download: name, checksum } = await run();
  assert.equal(name, download);
  assert.deepEqual(await readFile(join(target, name)), payload);
  assert.equal(await readFile(join(target, checksum), 'utf8'), `${manifest.sha256}  ${name}\n`);
});

test('rejects a build for a different commit', async t => {
  const { input, manifest, run } = await fixture(t);
  await writeFile(join(input, 'build.json'), JSON.stringify({ ...manifest, sourceSha: 'b'.repeat(40) }));
  await assert.rejects(run(), /does not match the release plan/);
});

test('rejects changed archive bytes', async t => {
  const { input, run } = await fixture(t);
  await writeFile(join(input, download), 'replacement');
  await assert.rejects(run(), /checksum mismatch/);
});

test('rejects unexpected files in the Actions artifact', async t => {
  const { input, run } = await fixture(t);
  await writeFile(join(input, 'unexpected.txt'), 'not a release asset');
  await assert.rejects(run(), /Unexpected Windows staged inventory/);
});