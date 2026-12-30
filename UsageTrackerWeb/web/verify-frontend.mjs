import { createHash } from 'node:crypto';
import { readFileSync, readdirSync, statSync } from 'node:fs';
import { dirname, join, relative, resolve, sep } from 'node:path';
import { fileURLToPath } from 'node:url';

const webDirectory = dirname(fileURLToPath(import.meta.url));

export function frontendSourceHash() {
  const files = ['index.html', 'package.json', 'package-lock.json', 'tsconfig.json', 'vite.config.ts', 'verify-frontend.mjs'];
  function collect(directory) {
    for (const entry of readdirSync(join(webDirectory, directory), { withFileTypes: true })) {
      const path = join(directory, entry.name);
      if (entry.isDirectory()) collect(path);
      else files.push(path);
    }
  }
  collect('src');
  const hash = createHash('sha256');
  for (const file of files.sort()) {
    hash.update(file.replaceAll('\\', '/'));
    hash.update('\0');
    hash.update(readFileSync(join(webDirectory, file)));
    hash.update('\0');
  }
  return hash.digest('hex');
}

export function verifyPublishedFrontend(publishDirectory) {
  const root = resolve(publishDirectory, 'wwwroot');
  const manifest = JSON.parse(readFileSync(join(root, 'frontend-build.json'), 'utf8'));
  if (manifest.sourceHash !== frontendSourceHash() || manifest.distributionFormatVersion !== 2) {
    throw new Error('Published frontend does not match the current source and distribution contract.');
  }
  const html = readFileSync(join(root, 'index.html'), 'utf8');
  const assets = [...html.matchAll(/(?:src|href)="(\/assets\/[^"?#]+)"/g)].map((match) => match[1]);
  if (assets.length < 2) throw new Error('Published index does not reference its generated JS and CSS.');
  for (const asset of assets) {
    const path = resolve(root, `.${asset}`);
    if (relative(root, path).startsWith(`..${sep}`) || !statSync(path).isFile()) {
      throw new Error('Published frontend asset is missing or outside wwwroot.');
    }
    if (!readFileSync(path).equals(readFileSync(resolve(webDirectory, '../backend/wwwroot', `.${asset}`)))) {
      throw new Error('Published asset differs from the newly built frontend.');
    }
  }
  const builtRoot = resolve(webDirectory, '../backend/wwwroot');
  function compareDirectory(directory) {
    for (const entry of readdirSync(join(builtRoot, directory), { withFileTypes: true })) {
      const path = join(directory, entry.name);
      if (entry.isDirectory()) compareDirectory(path);
      else if (!readFileSync(join(builtRoot, path)).equals(readFileSync(join(root, path)))) {
        throw new Error('Published frontend differs from the current build, including lazy-loaded assets.');
      }
    }
  }
  compareDirectory('');
  return { sourceHash: manifest.sourceHash, assets };
}

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  try {
    if (!process.argv[2]) throw new Error('A publish directory is required.');
    const result = verifyPublishedFrontend(process.argv[2]);
    console.log(`Frontend verified: ${result.sourceHash}, ${result.assets.length} entry assets.`);
  } catch (error) {
    console.error(error instanceof Error ? error.message : String(error));
    process.exitCode = 1;
  }
}
