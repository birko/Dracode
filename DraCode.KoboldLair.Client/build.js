import { build } from 'esbuild';
import { createHash } from 'crypto';
import { readFileSync, existsSync, mkdirSync, copyFileSync, writeFileSync } from 'fs';
import { dirname, resolve } from 'path';
import { fileURLToPath } from 'url';

const __dirname = dirname(fileURLToPath(import.meta.url));

const minify = process.argv.includes('--minify');

// Locate the Birko\Web source bucket WITHOUT a machine-specific path (Birko TASK-468): BIRKO_WEB_SRC if set; else
// the Web bucket beside BIRKO_SRC, which is MSBuild's and names the FRAMEWORK checkout (so one exported
// BIRKO_SRC=<...>/Framework serves both builds); else a walk up from this file to the Birko/Web checkout.
function resolveBirkoSrc() {
  const norm = (p) => p.replace(/[\\/]+$/, '').replaceAll('\\', '/');
  const isWeb = (p) => existsSync(resolve(p, 'Birko.Web.Core'));
  // BIRKO_WEB_SRC names the Web checkout. Set but wrong is an error, not a quiet fall-through to another checkout.
  const web = process.env.BIRKO_WEB_SRC;
  if (web) {
    if (isWeb(web)) return norm(web);
    throw new Error(`BIRKO_WEB_SRC=${web} is not a Birko\\Web checkout (it has no Birko.Web.Core).`);
  }
  // BIRKO_SRC is MSBuild's $(BirkoSrc): the FRAMEWORK checkout. Here it helps only through the Web bucket beside it,
  // or, for the transition, when it still names a Web checkout itself (TASK-468). A Framework path is never used as Web.
  const src = process.env.BIRKO_SRC;
  if (src) {
    if (isWeb(src)) {
      console.warn('BIRKO_SRC names the Birko\\Web checkout here; set BIRKO_WEB_SRC instead (BIRKO_SRC is the Framework checkout, for MSBuild).');
      return norm(src);
    }
    const beside = resolve(src, '..', 'Web');
    if (isWeb(beside)) return norm(beside);
  }
  for (let d = __dirname; d !== dirname(d); d = dirname(d)) {
    const candidate = resolve(d, 'Birko/Web');
    if (isWeb(candidate)) return norm(candidate);
  }
  throw new Error('Cannot locate Birko\\Web. Set BIRKO_WEB_SRC to the Web checkout (BIRKO_SRC is the Framework checkout, for MSBuild).');
}
const BIRKO_SRC = resolveBirkoSrc();

const aliases = {
  // Birko.Web.Core
  'birko-web-core':          `${BIRKO_SRC}/Birko.Web.Core/src/index.ts`,
  'birko-web-core/base':     `${BIRKO_SRC}/Birko.Web.Core/src/base/index.ts`,
  'birko-web-core/state':    `${BIRKO_SRC}/Birko.Web.Core/src/state/index.ts`,
  'birko-web-core/http':     `${BIRKO_SRC}/Birko.Web.Core/src/http/index.ts`,
  'birko-web-core/router':   `${BIRKO_SRC}/Birko.Web.Core/src/router/index.ts`,
  'birko-web-core/i18n':     `${BIRKO_SRC}/Birko.Web.Core/src/i18n/index.ts`,
  'birko-web-core/offline':  `${BIRKO_SRC}/Birko.Web.Core/src/offline/index.ts`,
  // Birko.Web.Components
  'birko-web-components':          `${BIRKO_SRC}/Birko.Web.Components/src/index.ts`,
  'birko-web-components/inputs':   `${BIRKO_SRC}/Birko.Web.Components/src/inputs/index.ts`,
  'birko-web-components/layout':   `${BIRKO_SRC}/Birko.Web.Components/src/layout/index.ts`,
  'birko-web-components/data':     `${BIRKO_SRC}/Birko.Web.Components/src/data/index.ts`,
  'birko-web-components/feedback': `${BIRKO_SRC}/Birko.Web.Components/src/feedback/index.ts`,
  'birko-web-components/form-utils': `${BIRKO_SRC}/Birko.Web.Components/src/form-utils/index.ts`,
  'birko-web-components/nav':      `${BIRKO_SRC}/Birko.Web.Components/src/nav/index.ts`,
  'birko-web-components/command':  `${BIRKO_SRC}/Birko.Web.Components/src/command/index.ts`,
  'birko-web-components/css':      `${BIRKO_SRC}/Birko.Web.Components/css/tokens.css`,
  'birko-web-components/reset':    `${BIRKO_SRC}/Birko.Web.Components/css/reset.css`,
  // Birko.Web.Shell
  'birko-web-shell':                `${BIRKO_SRC}/Birko.Web.Shell/src/index.ts`,
  'birko-web-shell/shell':          `${BIRKO_SRC}/Birko.Web.Shell/src/shell/index.ts`,
  'birko-web-shell/auth':           `${BIRKO_SRC}/Birko.Web.Shell/src/auth/index.ts`,
  'birko-web-shell/modules':        `${BIRKO_SRC}/Birko.Web.Shell/src/modules/index.ts`,
  'birko-web-shell/tenants':        `${BIRKO_SRC}/Birko.Web.Shell/src/tenants/index.ts`,
  'birko-web-shell/notifications':  `${BIRKO_SRC}/Birko.Web.Shell/src/notifications/index.ts`,
  'birko-web-shell/connection':     `${BIRKO_SRC}/Birko.Web.Shell/src/connection/index.ts`,
  'birko-web-shell/commands':       `${BIRKO_SRC}/Birko.Web.Shell/src/commands/index.ts`,
  'birko-web-shell/pages':          `${BIRKO_SRC}/Birko.Web.Shell/src/pages/index.ts`,
  'birko-web-shell/feedback':       `${BIRKO_SRC}/Birko.Web.Shell/src/feedback/index.ts`,
};

// Framework stylesheets linked by wwwroot/index.html (tokens, reset, themes), copied rather than bundled so the
// shell's theme switcher can rely on them as plain <link>s. Generated output: wwwroot/css/birko/ is gitignored.
mkdirSync('wwwroot/css/birko/themes', { recursive: true });
for (const file of ['tokens.css', 'reset.css']) {
  copyFileSync(`${BIRKO_SRC}/Birko.Web.Components/css/${file}`, `wwwroot/css/birko/${file}`);
}
for (const theme of ['dark', 'neon', 'finstat']) {
  copyFileSync(`${BIRKO_SRC}/Birko.Web.Components/css/themes/${theme}.css`, `wwwroot/css/birko/themes/${theme}.css`);
}

// Main app bundle
await build({
  entryPoints: ['src/app-shell-init.ts'],
  bundle: true,
  outfile: 'wwwroot/dist/app.js',
  format: 'esm',
  target: 'es2022',
  sourcemap: true,
  minify,
  alias: aliases,
  loader: { '.ts': 'ts', '.css': 'text' },
});

// The theme boot script (TASK-188), run by index.html's <head> before anything renders, so a browser that prefers dark
// never sees the light theme first. Written from Birko.Web.Shell's own themeBootScript with the prefix and default the
// shell uses (src/theme-settings.ts), so the two cannot drift.
const boot = await build({
  stdin: {
    contents: `export { themeBootScript } from '${BIRKO_SRC}/Birko.Web.Shell/src/shell/theme-boot.ts';
      export { THEME_STORAGE_PREFIX, DEFAULT_THEME } from './src/theme-settings.ts';`,
    resolveDir: __dirname,
    loader: 'ts',
  },
  bundle: true,
  format: 'esm',
  platform: 'neutral',
  write: false,
});
const theme = await import(`data:text/javascript;base64,${Buffer.from(boot.outputFiles[0].text).toString('base64')}`);
writeFileSync('wwwroot/dist/theme-boot.js',
  `${theme.themeBootScript({ prefix: theme.THEME_STORAGE_PREFIX, defaultTheme: theme.DEFAULT_THEME })}
`);

// Generate content hash
const appHash = createHash('md5')
  .update(readFileSync('wwwroot/dist/app.js'))
  .digest('hex')
  .slice(0, 8);

console.log(`✓ Built${minify ? ' (minified)' : ''} [${appHash}]`);
