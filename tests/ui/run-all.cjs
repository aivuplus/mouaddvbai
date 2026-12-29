/* Runs every interface test and fails if any fails. Needs: python3 design/build.py first, and playwright.
   A failing suite prints its whole output, so the CI log shows which step went wrong and why. */
const { spawnSync } = require('child_process');
const path = require('path');
const root = path.join(__dirname, '..', '..');
const suites = ['tests/ui/decap.test.cjs', 'tests/ui/satini.test.cjs', 'tests/ui/translate.test.cjs', 'tests/ui/enigma2.test.cjs', 'tests/ui/scanmerge.test.cjs', 'tests/ui/biss.test.cjs', 'tests/ui/feeds.test.cjs', 'tests/ui/relay.test.cjs', 'tests/ui/biss-ui.cjs', 'tests/ui/feeds-ui.cjs', 'tests/ui/m3u.test.cjs', 'design/test/features.cjs', 'tests/ui/mouaddvb-native.cjs', 'tests/ui/mouaddvb-phases.cjs', 'tests/ui/ipaudio-db.cjs', 'tests/ui/license-ui.cjs', 'tests/ui/iptv-ui.cjs', 'tests/ui/weather-ui.cjs', 'tests/ui/subtitles-ui.cjs', 'tests/ui/infobar-styles.cjs', 'tests/ui/multistream-ui.cjs', 'tests/ui/analyze-ui.cjs'];
let failed = 0;
for (const s of suites) {
  const t0 = Date.now();
  const r = spawnSync(process.execPath, [path.join(root, s)], { encoding: 'utf8', cwd: root, timeout: 10 * 60e3 });
  const out = (r.stdout || '') + (r.stderr || '') + (r.error ? `\n${r.error.message}` : '');
  const summary = out.trim().split('\n').filter(l => /Passed|FAIL|CRASH/.test(l)).join('\n   ');
  const bad = r.status !== 0 || /CRASH|failed [1-9]/.test(out) || !/Passed \d+/.test(out);
  if (bad) failed++;
  console.log(`${bad ? 'FAIL' : 'ok  '} ${s} (${((Date.now() - t0) / 1000).toFixed(1)} s, exit ${r.status})\n   ${summary || '(no summary line)'}`);
  if (bad) console.log(`----- full output of ${s} -----\n${out.trim().split('\n').slice(-80).join('\n')}\n----- end -----`);
}
process.exitCode = failed ? 1 : 0;
