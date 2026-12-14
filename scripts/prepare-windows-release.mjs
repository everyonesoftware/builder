import { createHash } from 'node:crypto';
import { createReadStream } from 'node:fs';
import { copyFile, lstat, readdir, readFile, writeFile } from 'node:fs/promises';
import { join } from 'node:path';
import { pathToFileURL } from 'node:url';

export async function prepareWindows(input, target, version, sourceSha, tag) {
  if (!/^0\.1\.[1-9]\d{0,4}$/.test(version) || !/^[0-9a-f]{40}$/.test(sourceSha) || tag !== `v${version}`) {
    throw new Error('Invalid Windows release identity');
  }
  const download = `Builder-${version}-win-x64.zip`;
  const installer = `Builder-${version}-win-x64-Setup.exe`;
  const names = (await readdir(input)).sort();
  if (names.join('\n') !== [download, installer, 'build.json'].sort().join('\n')) throw new Error('Unexpected Windows staged inventory');
  for (const name of names) {
    const info = await lstat(join(input, name));
    if (!info.isFile() || info.size === 0) throw new Error(`Invalid Windows staged file: ${name}`);
    if (name === 'build.json' && info.size > 4096) throw new Error('Windows build manifest is oversized');
  }
  const build = JSON.parse(await readFile(join(input, 'build.json'), 'utf8'));
  if (build.version !== version || build.sourceSha !== sourceSha || build.download !== download || build.installer !== installer ||
      ![build.sha256, build.installerSha256].every(value => typeof value === 'string' && /^[0-9a-f]{64}$/.test(value))) {
    throw new Error('Windows build manifest does not match the release plan');
  }

  const assets = [[download, build.sha256], [installer, build.installerSha256]];
  for (const [name, digest] of assets) {
    const hash = createHash('sha256');
    for await (const bytes of createReadStream(join(input, name))) hash.update(bytes);
    if (hash.digest('hex') !== digest) throw new Error(`Windows checksum mismatch: ${name}`);
  }
  for (const [name, digest] of assets) {
    await copyFile(join(input, name), join(target, name));
    await writeFile(join(target, `${name}.sha256`), `${digest}  ${name}\n`, { flag: 'wx' });
  }
  return { download: installer, checksum: `${installer}.sha256` };
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  console.log(JSON.stringify(await prepareWindows(...process.argv.slice(2))));
}