import { build } from 'esbuild';
import { mkdir, copyFile } from 'node:fs/promises';
import { resolve } from 'node:path';

const output = '../CodexControlCenter.App/EditorWeb';
await mkdir(output, { recursive: true });
await build({
  entryPoints: {
    editor: 'src/editor.js',
    terminal: 'src/terminal.js',
    'editor.worker': 'node_modules/monaco-editor/esm/vs/editor/editor.worker.js',
    'json.worker': 'node_modules/monaco-editor/esm/vs/language/json/json.worker.js',
    'css.worker': 'node_modules/monaco-editor/esm/vs/language/css/css.worker.js',
    'html.worker': 'node_modules/monaco-editor/esm/vs/language/html/html.worker.js',
    'ts.worker': 'node_modules/monaco-editor/esm/vs/language/typescript/ts.worker.js'
  },
  outdir: output,
  bundle: true,
  minify: true,
  format: 'iife',
  platform: 'browser',
  plugins: [{
    name: 'patched-dompurify',
    setup(build) {
      // Monaco ships a vendored copy; use the audited package for that import too.
      build.onResolve({ filter: /dompurify\/dompurify\.js$/ }, () => ({
        path: resolve('node_modules/dompurify/dist/purify.es.mjs')
      }));
    }
  }],
  target: ['chrome119'],
  loader: { '.ttf': 'file' },
  assetNames: 'assets/[name]-[hash]',
  logLevel: 'warning'
});
await copyFile('src/index.html', `${output}/index.html`);
await copyFile('src/terminal.html', `${output}/terminal.html`);
