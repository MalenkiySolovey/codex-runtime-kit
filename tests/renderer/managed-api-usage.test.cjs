const assert = require('node:assert/strict');
const { readFileSync } = require('node:fs');
const { join } = require('node:path');
const test = require('node:test');
const { runInNewContext } = require('node:vm');

const sourcePath = join(__dirname, '../../src/Codex.RuntimeKit/Desktop/Usage');
const attribute = 'data-ccc-managed-api-usage-scope';
const event = 'ccc-managed-api-usage-scope';
const a = 'a'.repeat(64), b = 'b'.repeat(64), aLater = 'c'.repeat(64);
const flush = () => new Promise(resolve => setImmediate(resolve));

function setup(native) {
  function element() {
    const attributes = new Map();
    const children = [];
    return { attributes, children, style: { setProperty() {} }, getBoundingClientRect: () => ({ width: 12, height: 12 }),
      getAttribute: name => attributes.get(name), setAttribute: (name, value) => attributes.set(name, value),
      addEventListener() {}, closest: () => null, querySelectorAll: () => [],
      get isConnected() { return !!this.parentElement; },
      get nextElementSibling() { return this.parentElement?.children[this.parentElement.children.indexOf(this) + 1]; },
      remove() {
        if (!this.parentElement) return;
        this.parentElement.children.splice(this.parentElement.children.indexOf(this), 1);
        this.parentElement = null;
      },
      append(...nodes) { children.push(...nodes); nodes.forEach(node => { node.parentElement = this; }); },
      replaceChildren(...nodes) { for (const child of [...children]) child.remove(); this.append(...nodes); },
      before(node) { move(this, node, 0); }, after(node) { move(this, node, 1); } };
  }
  function move(anchor, node, offset) {
    node.remove();
    const holder = node.parentElement = anchor.parentElement;
    holder.children.splice(holder.children.indexOf(anchor) + offset, 0, node);
  }

  const html = element(), body = element(), footer = element(), anchor = element();
  const composer = element(), window = new EventTarget();
  body.append(composer, footer);
  footer.append(anchor);
  anchor.closest = () => null;
  footer.contains = node => footer.children.includes(node);
  const scope = { id: Symbol('app'), __scopeBrand: 'test-app' };
  const context = { $$typeof: Symbol.for('react.context'), displayName: scope.__scopeBrand };
  function profileFooter() { return ['codex.profileFooter.openProfileMenu', 'codex.profileFooter.openSettings']; }
  anchor.__reactFiber$fixture = { type: profileFooter, return: { type: context, memoizedProps: { value: new Map([[scope.id, {}]]) } } };
  const dom = { documentElement: html, body, scripts: [{ type: 'module', src: 'app://-/assets/fixture.js' }],
    addEventListener() {}, createElement: () => Object.assign(element(), { dataset: {} }), querySelector: () => null,
    querySelectorAll: selector => ["[data-app-shell-header-toolbar]", "button[aria-label][data-state]"].includes(selector) ? [anchor]
      : selector === "main [data-codex-composer]" ? [composer] : [] };
  const renders = [];
  const renderers = { createRoot: () => ({ render(view) { renders.push(view.children[0].properties.payload.compact); }, unmount() {} }) };
  const requireRuntime = key => key === 'usage' ? { AmbientUsageRailMenu() {} } : renderers;
  requireRuntime.e = async () => {};
  let resolveRuntime;
  const loadRuntime = () => new Promise(resolve => { resolveRuntime = () => resolve({ __webpack_require__: requireRuntime }); });
  const react = { createElement: (type, properties, ...children) => ({ type, properties, children }),
    createContext: () => ({}), useContext() {} };
  const nativeFixture = { React: react, Menu: { Title() {}, Separator() {}, Section() {} }, Tooltip: { Provider() {} }, Scopes: [scope],
    Indicator() {}, Row() {}, Popup() {}, Trigger() {} };

  let source = readFileSync(join(sourcePath, native ? 'CodexDesktopNativeUsage.js' : 'CodexDesktopBalanceRendererExtension.js'), 'utf8');
  if (native) source = source.replace('/* CODEX_NATIVE_USAGE_FACTORY */ null', '(_, usage) => Object.assign(usage, nativeFixture)')
    .replace('/* CODEX_NATIVE_USAGE_RUNTIME */ null', '{ entry: "/assets/fixture.js", chunks: [], usage: "usage", dom: "dom" }')
    .replace('await import(url.href)', 'await loadRuntime(url.href)');
  const extension = runInNewContext(source, { document: dom, window, Map, URL, AbortController, nativeFixture, loadRuntime,
    location: { href: 'app://-/index.html' }, getComputedStyle: () => ({ display: 'flex', flexDirection: 'column', visibility: 'visible' }),
    setTimeout() {}, clearTimeout() {}, queueMicrotask });

  const change = value => { if (value) html.setAttribute(attribute, value); else html.attributes.delete(attribute); window.dispatchEvent(new Event(event)); };
  const update = (managedScope, compact) => extension.update({ managedScope, presentation: { compact, title: 'API budget',
    lines: [compact], primary: { fill: null, tooltip: compact }, secondary: { fill: null, tooltip: compact }, rows: [] } });
  const latest = () => native ? renders.at(-1) : footer.children[1]?.children[0]?.textContent;
  return { change, update, latest, roots: () => footer.children.length - 1, cleanup: extension.cleanup,
    release: () => resolveRuntime?.(), renders };
}

for (const native of [true, false]) {
  test(`${native ? 'native' : 'fallback'} API usage is removed on scope change and discards an old A after A-B-A`, async () => {
    const view = setup(native);
    view.change(a);
    view.update(a, 'first A');
    view.release();
    await flush();
    assert.equal(view.roots(), 1);
    assert.equal(view.latest(), 'first A');
    view.change(b);
    assert.equal(view.roots(), 0);
    view.update(a, 'late A');
    assert.equal(view.roots(), 0);
    view.update(b, 'current B');
    assert.equal(view.latest(), 'current B');
    view.change(aLater);
    view.update(aLater, 'current A');
    view.update(a, 'late A');
    assert.equal(view.roots(), 1);
    assert.equal(view.latest(), 'current A');
    view.change(null);
    assert.equal(view.roots(), 0);
    view.update(aLater, 'after leaving API');
    assert.equal(view.roots(), 0);
    view.cleanup();
  });
}

test('completion of the asynchronously loaded native components does not mount the previous scope', async () => {
  const view = setup(true);
  view.change(a);
  view.update(a, 'first A');
  view.change(b);
  view.release();
  await flush();
  assert.equal(view.roots(), 0);
  assert.deepEqual(view.renders, []);
  view.update(b, 'current B');
  assert.equal(view.roots(), 1);
  assert.equal(view.latest(), 'current B');
  view.cleanup();
});
