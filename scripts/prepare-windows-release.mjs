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
  const names = (await readdir(input)).sort();
  if (names.join('\n') !== [download, 'build.json'].sort().join('\n')) throw new Error('Unexpected Windows staged inventory');
  for (const name of names) {
    const info = await lstat(join(input, name));
    if (!info.isFile() || info.size === 0) throw new Error(`Invalid Windows staged file: ${name}`);
    if (name === 'build.json' && info.size > 4096) throw new Error('Windows build manifest is oversized');
  }
  const build = JSON.parse(await readFile(join(input, 'build.json'), 'utf8'));
  if (build.version !== version || build.sourceSha !== sourceSha || build.download !== download ||
      !/^[0-9a-f]{64}$/.test(build.sha256 ?? '')) throw new Error('Windows build manifest does not match the release plan');

  const hash = createHash('sha256');
  for await (const bytes of createReadStream(join(input, download))) hash.update(bytes);
  if (hash.digest('hex') !== build.sha256) throw new Error('Windows archive checksum mismatch');
  await copyFile(join(input, download), join(target, download));
  const checksum = `${download}.sha256`;
  await writeFile(join(target, checksum), `${build.sha256}  ${download}\n`, { flag: 'wx' });
  return { download, checksum };
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  console.log(JSON.stringify(await prepareWindows(...process.argv.slice(2))));
}