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
const installer = `Builder-${version}-win-x64-Setup.exe`;

async function fixture(t) {
  const root = await mkdtemp(join(tmpdir(), 'builder-release-'));
  t.after(() => rm(root, { force: true, recursive: true }));
  const input = join(root, 'input');
  const target = join(root, 'output');
  await Promise.all([mkdir(input), mkdir(target)]);
  const payload = Buffer.from('fixture archive bytes');
  const sha256 = createHash('sha256').update(payload).digest('hex');
  const setup = Buffer.from('MZ fixture installer bytes');
  const installerSha256 = createHash('sha256').update(setup).digest('hex');
  const manifest = { version, sourceSha, download, sha256, installer, installerSha256 };
  await writeFile(join(input, download), payload);
  await writeFile(join(input, installer), setup);
  await writeFile(join(input, 'build.json'), JSON.stringify(manifest));
  return { input, target, payload, setup, manifest, run: () => prepareWindows(input, target, version, sourceSha, `v${version}`) };
}

test('makes Setup the primary download and preserves the portable ZIP', async t => {
  const { target, payload, setup, manifest, run } = await fixture(t);
  const { download: name, checksum } = await run();
  assert.equal(name, installer);
  assert.deepEqual(await readFile(join(target, name)), setup);
  assert.deepEqual(await readFile(join(target, download)), payload);
  assert.equal(await readFile(join(target, checksum), 'utf8'), `${manifest.installerSha256}  ${name}\n`);
  assert.equal(await readFile(join(target, `${download}.sha256`), 'utf8'), `${manifest.sha256}  ${download}\n`);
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

test('rejects changed installer bytes before staging either download', async t => {
  const { input, target, run } = await fixture(t);
  await writeFile(join(input, installer), 'MZ replacement');
  await assert.rejects(run(), /checksum mismatch/);
  await assert.rejects(readFile(join(target, download)), { code: 'ENOENT' });
});

test('rejects unexpected files in the Actions artifact', async t => {
  const { input, run } = await fixture(t);
  await writeFile(join(input, 'unexpected.txt'), 'not a release asset');
  await assert.rejects(run(), /Unexpected Windows staged inventory/);
});