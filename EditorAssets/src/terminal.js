import { Terminal } from '@xterm/xterm';
import { FitAddon } from '@xterm/addon-fit';
import '@xterm/xterm/css/xterm.css';

const terminal = new Terminal({
  cursorBlink: true, scrollback: 3000, fontFamily: 'Consolas, monospace',
  fontSize: 14, theme: { background: '#080D10', foreground: '#DCE8E7', cursor: '#7CC5CC', cursorAccent: '#080D10', selectionBackground: '#24424B', selectionForeground: '#DCE8E7' }
});
const fit = new FitAddon();
terminal.loadAddon(fit);
terminal.open(document.getElementById('terminal'));
const send = message => window.chrome?.webview?.postMessage(message);
terminal.onData(data => send({ type: 'input', data }));
terminal.onResize(({ cols, rows }) => send({ type: 'resize', cols, rows }));
terminal.attachCustomKeyEventHandler(event => {
  if (event.ctrlKey && event.shiftKey && ['c', 'v'].includes(event.key.toLowerCase())) return false;
  return true;
});
for (const type of ['paste', 'copy', 'cut']) {
  document.addEventListener(type, e => { e.preventDefault(); e.stopImmediatePropagation(); }, true);
}
window.chrome?.webview?.addEventListener('message', event => {
  const m = event.data;
  if (m.type === 'output' && typeof m.data === 'string') terminal.write(m.data);
  if (m.type === 'reset') terminal.reset();
  if (m.type === 'focus') terminal.focus();
  if (m.type === 'configure') {
    const color = (value, fallback) => /^#[0-9a-f]{6}$/i.test(value) ? value : fallback;
    const background = color(m.background, '#080D10');
    const foreground = color(m.foreground, '#DCE8E7');
    const accent = color(m.accent, '#7CC5CC');
    terminal.options.fontSize = Math.max(8, Math.min(32, Number(m.fontSize) || 14));
    terminal.options.scrollback = Math.max(0, Math.min(100000, Number(m.scrollback) || 0));
    terminal.options.cursorBlink = m.blink === true;
    terminal.options.cursorStyle = ['block', 'bar', 'underline'].includes(m.cursor) ? m.cursor : 'block';
    terminal.options.theme = {
      background, foreground, cursor: accent, cursorAccent: background,
      selectionBackground: accent + '66', selectionForeground: foreground
    };
    document.documentElement.style.background = background;
    document.body.style.background = background;
    document.getElementById('terminal').style.background = background;
    try { fit.fit(); } catch {}
  }
});
new ResizeObserver(() => { try { fit.fit(); } catch {} }).observe(document.getElementById('terminal'));
fit.fit();
send({ type: 'ready', cols: terminal.cols, rows: terminal.rows });


