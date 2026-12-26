import * as monaco from 'monaco-editor';

self.MonacoEnvironment = {
  getWorkerUrl(_moduleId, label) {
    if (label === 'json') return './json.worker.js';
    if (label === 'css' || label === 'scss' || label === 'less') return './css.worker.js';
    if (label === 'html' || label === 'handlebars' || label === 'razor') return './html.worker.js';
    if (label === 'typescript' || label === 'javascript') return './ts.worker.js';
    return './editor.worker.js';
  }
};

const documents = new Map();
let activeId = null;
function defineWorkbenchTheme(accent = '#91CACB', selection = '#273C3B', background = '#060706', foreground = '#EBE8D8') {
monaco.editor.defineTheme('workbench-dark', {
  base: 'vs-dark', inherit: true, rules: [],
  colors: {
    'editor.background': background,
    'editor.foreground': foreground,
    'editorLineNumber.foreground': '#8A9FA3',
    'editorLineNumber.activeForeground': '#DCE8E7',
    'editor.lineHighlightBackground': '#0F181D',
    'editor.lineHighlightBorder': '#0F181D',
    'editor.selectionBackground': selection,
    'editor.inactiveSelectionBackground': '#1A333B',
    'editor.selectionHighlightBackground': selection + '60',
    'editorCursor.foreground': accent,
    'editorIndentGuide.background1': '#142027',
    'editorIndentGuide.activeBackground1': '#455F67',
    'editorWidget.background': '#0F181D',
    'editorWidget.border': '#293B41',
    'editorSuggestWidget.background': '#0F181D',
    'editorSuggestWidget.border': '#293B41',
    'editorSuggestWidget.foreground': '#DCE8E7',
    'editorSuggestWidget.selectedBackground': selection,
    'editorHoverWidget.background': '#0F181D',
    'editorHoverWidget.border': '#293B41',
    'input.background': '#142027',
    'input.foreground': '#DCE8E7',
    'input.border': '#293B41',
    'focusBorder': accent,
    'list.activeSelectionBackground': selection,
    'list.activeSelectionForeground': '#DCE8E7',
    'list.hoverBackground': '#1D3038',
    'scrollbarSlider.background': '#8A9FA333',
    'scrollbarSlider.hoverBackground': '#8A9FA355',
    'scrollbarSlider.activeBackground': '#8A9FA377'
  }
});
}
defineWorkbenchTheme();

const editor = monaco.editor.create(document.getElementById('editor'), {
  model: null,
  theme: 'workbench-dark',
  automaticLayout: true,
  minimap: { enabled: true },
  scrollBeyondLastLine: false,
  fontFamily: 'Consolas, monospace',
  fontSize: 13,
  tabSize: 4,
  wordWrap: 'off'
});

function jump(line) {
  const model = editor.getModel();
  if (!model || !Number.isSafeInteger(line) || line < 1) return;
  const lineNumber = Math.min(line, model.getLineCount());
  editor.setPosition({ lineNumber, column: 1 });
  editor.revealLineInCenter(lineNumber);
}

function post(message) {
  window.chrome?.webview?.postMessage(message);
}

let cursorTimer;
editor.onDidChangeCursorPosition(({ position }) => {
  const id = activeId;
  clearTimeout(cursorTimer);
  if (id) cursorTimer = setTimeout(() => {
    if (activeId === id) post({ type: 'cursor', id, line: position.lineNumber });
  }, 100);
});

function open(message) {
  const existing = documents.get(message.id);
  if (existing) {
    activeId = message.id;
    editor.setModel(existing.model);
    editor.focus();
    return;
  }
  const uri = monaco.Uri.parse(message.uri);
  const model = monaco.editor.createModel(message.text, message.language || undefined, uri);
  const document = { model, savedText: message.recovered ? null : model.getValue(), dirty: !!message.recovered, pendingSaves: new Map(), recoveryTimer: null };
  documents.set(message.id, document);
  if (message.recovered) post({ type: 'dirty', id: message.id, dirty: true });
  model.onDidChangeContent(() => {
    const dirty = model.getValue() !== document.savedText;
    const becameDirty = dirty && !document.dirty;
    if (dirty !== document.dirty) {
      document.dirty = dirty;
      post({ type: 'dirty', id: message.id, dirty });
    }
    clearTimeout(document.recoveryTimer);
    if (becameDirty) post({ type: 'recovery', id: message.id, text: model.getValue() });
    else if (dirty) document.recoveryTimer = setTimeout(() => {
      post({ type: 'recovery', id: message.id, text: model.getValue() });
    }, 700);
  });
  activeId = message.id;
  editor.setModel(model);
  editor.focus();
  jump(message.line);
}

function save(id) {
  const document = documents.get(id);
  if (document) {
    const version = document.model.getVersionId();
    const text = document.model.getValue();
    document.pendingSaves.set(version, text);
    post({ type: 'save', id, version, text });
  }
}

editor.addCommand(monaco.KeyMod.CtrlCmd | monaco.KeyCode.KeyS, () => {
  if (activeId) save(activeId);
});

window.chrome?.webview?.addEventListener('message', event => {
  const message = event.data;
  if (!message || typeof message !== 'object') return;
  if (message.type === 'accent' && /^#[0-9a-f]{6}$/i.test(message.accent) && /^#[0-9a-f]{6}$/i.test(message.selection)) {
    const color = value => /^#FF[0-9a-f]{6}$/i.test(value) ? '#' + value.slice(3) : undefined;
    defineWorkbenchTheme(message.accent, message.selection, color(message.background), color(message.foreground));
    monaco.editor.setTheme('workbench-dark');
  }
  if (message.type === 'open') open(message);
  if (message.type === 'activate') {
    const document = documents.get(message.id);
    if (document) { activeId = message.id; editor.setModel(document.model); editor.focus(); }
  }
  if (message.type === 'save-request') save(message.id);
  if (message.type === 'jump' && message.id === activeId) jump(message.line);
  if (message.type === 'request-selection' && message.id === activeId) {
    const selection = editor.getSelection();
    const model = editor.getModel();
    if (!selection || !model) return;
    const text = model.getValueInRange(selection);
    post({ type: 'selection', id: activeId, line: selection.startLineNumber,
      text: text.length <= 24000 ? text : '', tooLarge: text.length > 24000 });
  }
  if (message.type === 'copy-request') {
    const document = documents.get(message.id);
    if (document) post({ type: 'copy', id: message.id, text: document.model.getValue() });
  }
  if (message.type === 'replace') {
    const document = documents.get(message.id);
    if (document && !document.dirty) {
      document.savedText = message.text;
      document.model.setValue(message.text);
      document.savedText = document.model.getValue();
      document.dirty = false;
      post({ type: 'replace-result', id: message.id, applied: true });
    } else {
      post({ type: 'replace-result', id: message.id, applied: false });
    }
  }
  if (message.type === 'replace-force') {
    const document = documents.get(message.id);
    if (document) {
      clearTimeout(document.recoveryTimer);
      document.savedText = message.text;
      document.model.setValue(message.text);
      document.dirty = false;
      post({ type: 'dirty', id: message.id, dirty: false });
    }
  }
  if (message.type === 'saved') {
    const document = documents.get(message.id);
    if (document) {
      const savedText = document.pendingSaves.get(message.version);
      if (savedText !== undefined) {
        document.pendingSaves.delete(message.version);
        document.savedText = savedText;
        document.dirty = document.model.getValue() !== savedText;
        post({ type: 'dirty', id: message.id, dirty: document.dirty });
        clearTimeout(document.recoveryTimer);
        if (document.dirty) post({ type: 'recovery', id: message.id, text: document.model.getValue() });
      }
    }
  }
  if (message.type === 'save-failed') {
    const document = documents.get(message.id);
    document?.pendingSaves.delete(message.version);
  }
  if (message.type === 'close') {
    const document = documents.get(message.id);
    if (document) { clearTimeout(document.recoveryTimer); document.model.dispose(); documents.delete(message.id); }
    if (activeId === message.id) { activeId = null; editor.setModel(null); }
  }
});

post({ type: 'ready' });

