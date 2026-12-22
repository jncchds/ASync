#!/usr/bin/env node
// What CI builds and tests ("parts"), what each part depends on, and which of them were done before for the same sources.
// .github/workflows/docker-publish.yml and ios.yml ask it what to run; AGENTS.md "Packaging and CI" describes the flow.
//
//   node .github/scripts/ci-parts.mjs plan [--quiet]       what this run has to do, as step outputs (in GitHub Actions)
//   node .github/scripts/ci-parts.mjs show [ref]           every part's hash, and whether it differs from origin/main's
//   node .github/scripts/ci-parts.mjs download <dir> [part…]   the packages of this commit (all, or those parts), from whichever
//                                                          run built them → <dir>/packages-<part>
//   node .github/scripts/ci-parts.mjs cleanup [--delete]   artifacts no branch needs any more; only lists them without --delete
//
// A part's hash covers the files it is made from (git's blob ids at that commit), its definition below and the text of its
// job in the workflow. So it stays the same over commits, merges and branches that change nothing of it, and changes
// with anything that could change the result. A file that no part names and that is not in IGNORED counts for every part.
//
// Two kinds of artifacts carry a hash, and can be found from every branch (caches cannot):
//   ok-<part>-<hash>               a proof: this part's job passed for these sources
//   pkg-<part>-<version>-<hash>    packages to release, built only after the tests of the same commit passed
// Only artifacts of this repository's own runs count, never those of a fork's pull request.
import { execFileSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { appendFileSync, existsSync, mkdirSync } from 'node:fs';
import { fileURLToPath } from 'node:url';

const WORKFLOW = '.github/workflows/docker-publish.yml';
const IOS_WORKFLOW = '.github/workflows/ios.yml';
const SELF = '.github/scripts/ci-parts.mjs';
const src = (...names) => names.map(n => `src/ASync.${n}/`);

const BUILD = ['Directory.Build.props', 'Directory.Packages.props', '.config/'];
const CLIENT = src('Contracts', 'Engine', 'Client.Core', 'Agent.Control', 'Agent');
const CLI = [...CLIENT, ...src('Storage', 'Cli')];
const DESKTOP = [...CLI, ...src('App', 'App.Desktop')];
const SERVER = [...src('Contracts', 'Core', 'Engine', 'Storage', 'Infrastructure', 'Api'), 'src/async-ui/'];
// The phone heads' code that the app tests compile in.
const PHONE_SHARED = ['src/ASync.App.Android/Shared/', 'src/ASync.App.iOS/Shared/', 'src/ASync.App.iOS.FileProvider/Shared/'];
const IMAGES = ['Dockerfile', 'Dockerfile.cli', '.dockerignore'];
const E2E = [...BUILD, ...SERVER, ...CLI, ...IMAGES, 'docker-compose.yml', 'scripts/e2e-sync.sh', 'scripts/e2e-sync.cs'];

// What the phones' smoke tests run of the server in a way no other client does: pairing and signing in, the live connection,
// push, browsing a device, the photo, contact and calendar lists. The rest of the server is tested by `test`, `e2e` and
// `compat` (with the same client library), so a change there starts no emulator and no Mac.
const PHONE_SERVER = [
  'src/ASync.Api/Auth/', 'src/ASync.Api/Hubs/', 'src/ASync.Api/Services/Push/',
  ...['DeviceAuth', 'DeviceLists', 'Devices', 'Push', 'Sync'].map(c => `src/ASync.Api/Controllers/${c}Controller.cs`),
  ...['BrowseRefusal', 'DeviceBrowseService', 'DeviceListService', 'DeviceProvisioningService'].map(s => `src/ASync.Api/Services/${s}.cs`),
  'src/ASync.Core/Security/', 'src/ASync.Core/Models/Device.cs',
];
const TREE_CONTRACT = 'src/ASync.Tests/Local/LocalTreeContract.cs'; // compiled into the phone heads (their self-test)
const ANDROID = [...CLIENT, ...src('App', 'App.Android')];
const IOS = [...BUILD, ...CLIENT, ...src('App', 'App.iOS', 'App.iOS.FileProvider'), TREE_CONTRACT, 'packaging/', 'scripts/package-ios.sh', 'scripts/ios-ipa-crypt.sh'];

// kind: proof (a job that passes) or package (files to release). version: VERSION is baked into the result.
// base: depends on the last published release (the delta update is made against it). workflow: where the job is, if not in
// docker-publish.yml.
const PARTS = {
  test: {
    kind: 'proof', job: 'test',
    files: [...BUILD, ...SERVER, ...DESKTOP, ...PHONE_SHARED, ...src('Tests', 'App.Tests'), 'packaging/', 'ASync.slnx',
      'docker-compose.test.yml', 'scripts/test-backends-env.sh'],
  },
  e2e: { kind: 'proof', job: 'e2e', files: E2E },
  // The last released async-cli against this server.
  compat: { kind: 'proof', job: 'compat', files: [...E2E], released: true },
  ...Object.fromEntries([['desktop-win', 'windows-2025'], ['desktop-osx', 'macos-15']].map(([name, os]) => [name, {
    kind: 'proof', job: 'agent-desktop', matrix: { os },
    // Not the server's own tests: nothing of them runs here.
    files: [...BUILD, ...DESKTOP, ...PHONE_SHARED, ...src('App.Tests'), 'packaging/', 'src/ASync.Tests/Agent/', 'src/ASync.Tests/Client/',
      'src/ASync.Tests/Engine/', 'src/ASync.Tests/Local/', 'src/ASync.Tests/Fakes.cs', 'src/ASync.Tests/GlobalUsings.cs', 'src/ASync.Tests/ASync.Tests.csproj'],
  }])),
  ...Object.fromEntries([
    ['linux-x64', 'ubuntu-24.04'], ['linux-arm64', 'ubuntu-24.04-arm'], ['win-x64', 'windows-2025'], ['win-arm64', 'windows-2025'], ['osx-arm64', 'macos-15'],
  ].map(([rid, os]) => [rid, {
    kind: 'package', job: 'package', matrix: { rid, os }, version: true, base: true,
    files: [...BUILD, ...DESKTOP, 'packaging/', 'LICENSE', 'scripts/package.sh', ...(rid === 'linux-x64' ? ['scripts/smoke-packages.sh'] : [])],
  }])),
  android: {
    kind: 'package', job: 'android', version: true,
    files: [...BUILD, ...CLIENT, ...src('App', 'App.Android'), 'packaging/', 'scripts/package-android.sh'],
  },
  // The APK above on an emulator.
  emulator: {
    kind: 'proof', job: 'emulator',
    files: [...BUILD, ...ANDROID, TREE_CONTRACT, ...PHONE_SERVER, 'packaging/', 'scripts/package-android.sh', 'scripts/lib/',
      ...['', '-photos', '-collections'].map(s => `scripts/smoke-android${s}.sh`)],
  },
  // Both on a Mac: the app on a simulator, and the .ipa files (unsigned for the release, signed and encrypted for TestFlight).
  'ios-sim': {
    kind: 'proof', job: 'simulator', workflow: IOS_WORKFLOW,
    files: [...IOS, ...PHONE_SERVER, 'scripts/lib/', ...['', '-background', '-photos', '-collections', '-files'].map(s => `scripts/smoke-ios${s}.sh`)],
  },
  ios: { kind: 'package', job: 'device', workflow: IOS_WORKFLOW, version: true, files: IOS },
  // Built on main to leave the Docker layers in the cache; a tag or manual run always builds (from that cache) and pushes.
  images: { kind: 'proof', job: 'images', version: true, files: [...BUILD, ...SERVER, ...CLI, ...IMAGES] },
};

// Changes nothing that this workflow builds or tests.
const IGNORED = [
  /\.md$/, /^docs\//, /^\.gitignore$/, /^\.github\//, /^VERSION$/, /^scripts\/(ci|check-(ios|android)|smoke-(desktop|agent-service|update))\.sh$/,
  /^scripts\/(apple-signing|render-icons|testflight)\.cs$/, /^scripts\/web-shot\.mjs$/,
];

// What ci/<task>-only-<names> runs.
const ONLY = {
  test: ['test'], e2e: ['e2e', 'compat'], desktop: ['desktop-win', 'desktop-osx'], packages: Object.keys(PARTS).filter(p => PARTS[p].job === 'package'),
  apk: ['android'], android: ['android', 'emulator'], ios: ['ios-sim'],
};

const git = (...args) => execFileSync('git', args, { encoding: 'utf8', maxBuffer: 64 << 20, stdio: ['ignore', 'pipe', 'pipe'] });
const gh = (...args) => execFileSync('gh', args, { encoding: 'utf8', maxBuffer: 64 << 20 });
const repo = () => process.env.GITHUB_REPOSITORY || gh('repo', 'view', '--json', 'nameWithOwner', '-q', '.nameWithOwner').trim();
const api = path => JSON.parse(gh('api', `repos/${repo()}/${path}`));
const sha = text => createHash('sha256').update(text).digest('hex').slice(0, 16);
const matches = (file, list) => list.some(p => p.endsWith('/') ? file.startsWith(p) : file === p);

/** A job's text in the workflow, without comments and empty lines. */
function jobText(workflow, job) {
  const lines = workflow.replace(/\r/g, '').split('\n');
  const start = lines.findIndex(l => l === `  ${job}:`);
  if (start < 0) throw new Error(`${WORKFLOW} has no job ${job}`);
  let end = lines.findIndex((l, i) => i > start && /^ {0,2}[^\s#]/.test(l));
  if (end < 0) end = lines.length;
  // ios.yml's pinned tools stand above its jobs.
  const pinned = lines.filter(l => /^  (IOS_WORKLOAD_SET|XCODE):/.test(l));
  return [...pinned, ...lines.slice(start, end)].filter(l => l.trim() && !l.trim().startsWith('#')).join('\n');
}

/** The last published release: its tag, and the one a delta update of `version` starts from (never itself). */
function releases(version) {
  const tags = api('releases?per_page=20').filter(r => !r.draft && !r.prerelease).map(r => r.tag_name);
  const latest = tags[0] ?? '';
  // package.sh can only make a delta against the latest one, which is this version itself once that is published.
  return { latest, base: tags.find(t => t !== `v${version}`) ?? '' };
}

/** Every part of a commit: { name, version, hash, artifact }. */
function partsOf(ref, known) {
  const tree = git('ls-tree', '-r', '--format=%(objectname) %(path)', ref).trim().split('\n').map(l => ({ blob: l.slice(0, l.indexOf(' ')), path: l.slice(l.indexOf(' ') + 1) }));
  const workflows = {};
  const workflow = path => workflows[path] ??= git('show', `${ref}:${path}`);
  const version = git('show', `${ref}:VERSION`).trim();
  const published = known?.(version) ?? releases(version);
  const named = Object.values(PARTS).flatMap(p => p.files);
  const unknown = tree.filter(f => !matches(f.path, named) && !IGNORED.some(re => re.test(f.path)));
  const result = {};
  for (const [name, part] of Object.entries(PARTS)) {
    const files = tree.filter(f => matches(f.path, part.files) && !/\.md$/.test(f.path)).concat(unknown);
    const hash = sha([
      JSON.stringify(part), jobText(workflow(part.workflow ?? WORKFLOW), part.job), part.version ? version : '', part.base ? published.base : '', part.released ? published.latest : '',
      ...new Set(files.map(f => `${f.blob} ${f.path}`)),
    ].join('\n'));
    result[name] = { ...part, name, hash, artifact: part.kind === 'package' ? `pkg-${name}-${version}-${hash}` : `ok-${name}-${hash}` };
  }
  return { parts: result, version, published, unknown: unknown.map(f => f.path), tree };
}

const own = a => !a.expired && a.workflow_run?.head_repository_id === a.workflow_run?.repository_id;
/** The newest usable artifact with that name, from any run of this repository. */
const find = name => api(`actions/artifacts?per_page=100&name=${encodeURIComponent(name)}`).artifacts.filter(own)
  .sort((a, b) => b.created_at.localeCompare(a.created_at))[0];

function plan(quiet) {
  const env = process.env;
  const tag = env.GITHUB_REF_TYPE === 'tag', main = env.GITHUB_REF === 'refs/heads/main', manual = env.GITHUB_EVENT_NAME === 'workflow_dispatch';
  const { parts, version, published, unknown, tree } = partsOf('HEAD');
  // A renamed file would silently stop counting for its parts.
  const gone = [...new Set(Object.values(PARTS).flatMap(p => p.files))].filter(f => !tree.some(t => matches(t.path, [f])));
  if (gone.length) { console.log(`::error::${SELF} names files that are not there (renamed?): ${gone.join(', ')}.`); process.exit(1); }
  if (tag && env.GITHUB_REF_NAME !== `v${version}`) {
    console.log(`::error::Tag ${env.GITHUB_REF_NAME} does not match VERSION (${version}). Tag v${version} instead.`);
    process.exit(1);
  }
  // ci/<task>-only-<names>: just those, whether they passed before or not, and without leaving a proof.
  const only = /^refs\/heads\/ci\/.*-only-([a-z0-9-]+)$/.exec(env.GITHUB_REF ?? '')?.[1].split('-') ?? [];
  const wrong = only.filter(o => !(o in ONLY));
  if (wrong.length) { console.log(`::error::Unknown part ${wrong.join(', ')} in the branch name. Known: ${Object.keys(ONLY).join(', ')}.`); process.exit(1); }
  const asked = new Set(only.flatMap(o => ONLY[o]));

  const rows = [];
  const run = {};
  for (const part of Object.values(parts)) {
    let why;
    if (only.length) {
      const built = asked.has(part.name) && part.kind === 'package' && find(part.artifact);
      run[part.name] = asked.has(part.name) && !built;
      why = built ? `built in run ${built.workflow_run.id}` : run[part.name] ? 'asked for' : 'not asked for';
    }
    else if (part.name === 'images' && (tag || manual)) { run.images = true; why = 'published by this run'; }
    else if (part.name === 'images' && !main) { run.images = false; why = 'only on main and for releases'; }
    else if (part.name === 'compat' && !published.latest) { run.compat = false; why = 'nothing released yet'; }
    else {
      const before = find(part.artifact);
      run[part.name] = !before;
      why = before ? `done in [run ${before.workflow_run.id}](https://github.com/${repo()}/actions/runs/${before.workflow_run.id})` : 'new sources';
    }
    rows.push({ name: part.name, hash: part.hash, run: run[part.name], why });
  }
  const matrix = job => Object.values(parts).filter(p => p.job === job && run[p.name]).map(p => ({ ...p.matrix, part: p.name, artifact: p.artifact }));
  const nuget = sha(git('ls-tree', '-r', '--format=%(objectname) %(path)', 'HEAD').split('\n')
    .filter(l => /\.csproj$|\/dotnet-tools\.json$| Directory\.Packages\.props$/.test(l)).join('\n'));
  const out = {
    version, nuget, only: only.join(' '), released: published.latest,
    // A delta needs an older release; once this version is published, vpk would find that one instead.
    delta: published.latest && published.latest !== `v${version}` ? 'true' : '',
    test: run.test, e2e: run.e2e, compat: run.compat, android: run.android, images: run.images,
    emulator: run.emulator, ios_sim: run['ios-sim'], ios_ipa: run.ios,
    desktop: JSON.stringify(matrix('agent-desktop')), packages: JSON.stringify(matrix('package')),
    artifacts: JSON.stringify(Object.fromEntries(Object.values(parts).map(p => [p.name, p.artifact]))),
  };
  if (env.GITHUB_OUTPUT) appendFileSync(env.GITHUB_OUTPUT, Object.entries(out).map(([k, v]) => `${k}=${v}\n`).join(''));
  const summary = [`### ${version}: ${rows.filter(r => r.run).length} of ${rows.length} parts to do`, '', '| Part | Sources | This run | Why |', '|---|---|---|---|',
    ...rows.map(r => `| ${r.name} | \`${r.hash}\` | ${r.run ? '**runs**' : 'skipped'} | ${r.why} |`),
    ...(unknown.length ? ['', `Files no part names, so they count for every part: ${unknown.map(f => `\`${f}\``).join(', ')}`] : []), ''].join('\n');
  console.log(summary);
  if (env.GITHUB_STEP_SUMMARY && !quiet) appendFileSync(env.GITHUB_STEP_SUMMARY, summary);
}

function show(ref = 'HEAD') {
  const cached = {};
  const known = v => cached[v] ??= releases(v);
  const now = partsOf(ref, known);
  let before = {};
  try { before = partsOf('origin/main', known).parts; } catch { /* other jobs there: everything counts as changed */ }
  for (const p of Object.values(now.parts)) console.log(`${p.hash === before[p.name]?.hash ? '  same   ' : '  CHANGED'} ${p.artifact}`);
  if (now.unknown.length) console.log(`Files no part names (they count for every part): ${now.unknown.join(', ')}`);
}

function download(dir, names) {
  const { parts } = partsOf('HEAD');
  const found = Object.values(parts).filter(p => p.kind === 'package' && (!names.length || names.includes(p.name))).map(p => ({ ...p, from: find(p.artifact) }));
  const missing = found.filter(p => !p.from);
  if (missing.length) { console.log(`::error::No artifact ${missing.map(p => p.artifact).join(', ')}.`); process.exit(1); }
  for (const p of found) {
    const to = `${dir}/packages-${p.name}`;
    mkdirSync(to, { recursive: true });
    console.log(`${p.artifact} from run ${p.from.workflow_run.id} (commit ${p.from.workflow_run.head_sha.slice(0, 7)}, ${p.from.workflow_run.head_branch})`);
    execFileSync('gh', ['run', 'download', String(p.from.workflow_run.id), '--repo', repo(), '--name', p.artifact, '--dir', to], { stdio: 'inherit' });
  }
}

/**
 * Keeps what the tips of main, of every ci/** branch and of the newest tag are made of, and everything of runs still going;
 * the rest of the packages goes at once, logs and test results after a week. Proofs are tiny and expire by themselves.
 */
function cleanup(really) {
  const refs = git('for-each-ref', '--format=%(refname)', 'refs/remotes/origin/main', 'refs/remotes/origin/ci/').trim().split('\n');
  const newest = git('tag', '--list', 'v*', '--sort=-v:refname').split('\n')[0];
  if (newest) refs.push(`refs/tags/${newest}`);
  const cached = {};
  const known = v => cached[v] ??= releases(v);
  const read = ref => { try { return git('show', `${ref}:${SELF}`); } catch { return ''; } };
  const mine = read('HEAD');
  // What main is made of may have been built on a branch that is gone: only a run that can tell main's hashes may delete.
  if (really && read('refs/remotes/origin/main') !== mine) { console.log("main defines the parts differently: only listing; a run after the merge deletes."); really = false; }
  // All of the newest release's: its iOS run may still be attaching its files.
  const keep = new Set(), keepBranches = new Set(['main', newest]);
  for (const ref of refs) {
    const branch = ref.replace('refs/remotes/origin/', '').replace('refs/tags/', '');
    // Parts defined differently there: their hashes cannot be told from here, so everything built by that branch stays.
    if (read(ref) !== mine) { keepBranches.add(branch); console.log(`${branch}: other parts than here, keeping all it built`); continue; }
    if (branch === 'main') keepBranches.delete('main');
    for (const p of Object.values(partsOf(ref, known).parts)) keep.add(p.artifact);
    console.log(`${branch}: keeping its current builds`);
  }
  const going = new Set(['in_progress', 'queued', 'waiting', 'pending', 'requested'].flatMap(s => api(`actions/runs?per_page=100&status=${s}`).workflow_runs.map(r => r.id)));
  const all = gh('api', '--paginate', `repos/${repo()}/actions/artifacts?per_page=100`, '--jq', '.artifacts[] | @json').trim().split('\n').map(l => JSON.parse(l)).filter(a => !a.expired);
  const age = a => (Date.now() - Date.parse(a.created_at)) / 864e5;
  const old = all.filter(a => {
    if (going.has(a.workflow_run?.id) || keep.has(a.name)) return false;
    if (/^(pkg-|packages-)/.test(a.name)) return !keepBranches.has(a.workflow_run?.head_branch);
    if (/^(ok-|ios-smoke-|ios-app-)/.test(a.name)) return false;
    return age(a) > 7;
  });
  const mb = list => Math.round(list.reduce((s, a) => s + a.size_in_bytes, 0) / 1e6);
  const groups = {};
  for (const a of old) (groups[a.name.replace(/-[0-9a-f]{16}$/, '')] ??= []).push(a);
  const text = [`### ${really ? 'Deleting' : 'Would delete (nothing is deleted yet)'}: ${old.length} of ${all.length} artifacts, ${mb(old)} of ${mb(all)} MB`, '',
    '| Artifact | How many | MB |', '|---|---|---|', ...Object.entries(groups).sort((a, b) => mb(b[1]) - mb(a[1])).map(([n, l]) => `| ${n} | ${l.length} | ${mb(l)} |`), ''].join('\n');
  console.log(text);
  if (process.env.GITHUB_STEP_SUMMARY) appendFileSync(process.env.GITHUB_STEP_SUMMARY, text);
  if (really) for (const a of old) try { gh('api', '-X', 'DELETE', `repos/${repo()}/actions/artifacts/${a.id}`); } catch (e) { if (!/404/.test(e.stderr)) throw e; /* another run was faster */ }
}

if (process.argv[1] === fileURLToPath(import.meta.url)) {
  if (!existsSync(WORKFLOW)) { console.error('Run it from the repository root.'); process.exit(2); }
  const [command, ...rest] = process.argv.slice(2);
  if (command === 'plan') plan(rest.includes('--quiet'));
  else if (command === 'show') show(rest[0]);
  else if (command === 'download' && rest[0]) download(rest[0], rest.slice(1));
  else if (command === 'cleanup') cleanup(rest.includes('--delete'));
  else { console.error('usage: ci-parts.mjs plan | show [ref] | download <dir> [part…] | cleanup [--delete]'); process.exit(2); }
}
