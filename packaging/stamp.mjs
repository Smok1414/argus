// Fills the distribution drafts in packaging/ with the release's version and checksums, for one GitHub repository.
// Nothing is published: the result lands in release/packaging/ for a person to review and submit.
//
//   node packaging/stamp.mjs --owner <github-owner> --repo <repo> --publisher "<Publisher name>" \
//        --publisher-id <WingetPublisherId> --license <SPDX id>
//
// Reads release/SHA256SUMS (written by release.ps1) and the version from src/Argus/Argus.csproj.
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const here = path.dirname(fileURLToPath(import.meta.url));
const root = path.join(here, '..');
const args = Object.fromEntries(process.argv.slice(2).reduce((acc, a, i, all) => (a.startsWith('--') ? [...acc, [a.slice(2), all[i + 1]]] : acc), []));
const need = (k, re) => {
  const v = args[k];
  if (!v || !re.test(v)) { console.error(`--${k} is missing or invalid (${re})`); process.exit(2); }
  return v;
};
const owner = need('owner', /^[A-Za-z0-9-]{1,39}$/);
const repo = need('repo', /^[A-Za-z0-9._-]{1,100}$/);
const publisher = need('publisher', /^[^\r\n]{1,256}$/);
const publisherId = need('publisher-id', /^[A-Za-z0-9-]{1,32}$/);
const license = need('license', /^[A-Za-z0-9.+-]{1,64}$/);
const releaseDir = path.resolve(args.release ?? path.join(root, 'release'));

const version = fs.readFileSync(path.join(root, 'src', 'Argus', 'Argus.csproj'), 'utf8').match(/<Version>([^<]+)<\/Version>/)[1];
const sums = Object.fromEntries(fs.readFileSync(path.join(releaseDir, 'SHA256SUMS'), 'utf8').trim().split('\n')
  .map((l) => l.match(/^([0-9a-f]{64}) {2}(.+)$/)).filter(Boolean).map((m) => [m[2], m[1]]));
const sum = (file) => sums[file] ?? (console.error(`release/SHA256SUMS has no line for ${file}`), process.exit(2));
const base = `argus-${version}-win-x64`;
const values = {
  OWNER: owner, REPO: repo, PUBLISHER: publisher, PUBLISHER_ID: publisherId, LICENSE: license, VERSION: version,
  SHA256_EXE: sum(`${base}.exe`), SHA256_MCPB: sum(`${base}.mcpb`), SHA256_ZIP_UPPER: sum(`${base}.zip`).toUpperCase(),
};
const fill = (text, file) => {
  const out = text.replace(/@([A-Z0-9_]+)@/g, (m, k) => values[k] ?? m);
  const left = out.match(/@[A-Z0-9_]+@/);
  if (left) { console.error(`${file}: unknown placeholder ${left[0]}`); process.exit(2); }
  return out;
};

const outDir = path.join(releaseDir, 'packaging');
fs.rmSync(outDir, { recursive: true, force: true });
const write = (rel, text) => { const p = path.join(outDir, rel); fs.mkdirSync(path.dirname(p), { recursive: true }); fs.writeFileSync(p, text); return p; };

// npm launcher: the pinned URL and hash, and the version every file agrees on.
const pkg = JSON.parse(fill(fs.readFileSync(path.join(here, 'npm', 'package.json'), 'utf8'), 'package.json'));
if (pkg.version !== version) { console.error(`packaging/npm/package.json is ${pkg.version}, the project is ${version}`); process.exit(2); }
write('npm/package.json', JSON.stringify(pkg, null, 2) + '\n');
write('npm/README.md', fill(fs.readFileSync(path.join(here, 'npm', 'README.md'), 'utf8'), 'npm/README.md'));
write('npm/bin/argus.mjs', fs.readFileSync(path.join(here, 'npm', 'bin', 'argus.mjs'), 'utf8'));

// winget: <PackageIdentifier>.yaml, .locale.en-US.yaml, .installer.yaml in manifests/<letter>/<publisher>/<package>/<version>/.
const id = `${publisherId}.Argus`;
const wingetDir = path.join('winget', 'manifests', publisherId[0].toLowerCase(), publisherId, 'Argus', version);
for (const [src, suffix] of [['version.yaml', ''], ['locale.en-US.yaml', '.locale.en-US'], ['installer.yaml', '.installer']])
  write(path.join(wingetDir, `${id}${suffix}.yaml`), fill(fs.readFileSync(path.join(here, 'winget', src), 'utf8'), src));

// MCP Registry
const server = JSON.parse(fill(fs.readFileSync(path.join(here, 'server.json'), 'utf8'), 'server.json'));
if (server.description.length > 100) { console.error('server.json description is over 100 characters'); process.exit(2); }
write('server.json', JSON.stringify(server, null, 2) + '\n');

console.log(`Stamped ${version} for github.com/${owner}/${repo} -> ${outDir}`);
