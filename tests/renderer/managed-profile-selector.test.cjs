const assert = require('node:assert/strict');
const { randomUUID } = require('node:crypto');
const { readFileSync } = require('node:fs');
const { join } = require('node:path');
const test = require('node:test');
const { runInNewContext } = require('node:vm');

const script = readFileSync(join(__dirname, '../../src/Codex.RuntimeKit/Desktop/Extensions/CodexDesktopManagedProfiles.js'), 'utf8');
const thread = randomUUID();
const first = randomUUID();
const second = randomUUID();
const firstDraft = randomUUID();
const secondDraft = randomUUID();
const firstTicket = '1'.repeat(32);
const secondTicket = '2'.repeat(32);
const draftPrefix = 'client-new-thread:';
const startField = 'codex_runtime_kit.draft_start';
const flush = () => new Promise(resolve => setImmediate(resolve));

function setup(lang = 'en', { initialDraft, manager, queryClient, showGlobalConnectionPicker = true, useScopeRegistry = false,
  rendererUrl = 'app://-/index.html', scopeProviderDepth = 0, directScopeLookup = false } = {}) {
  let focused;
  function element(tag) {
    const listeners = new Map();
    const attributes = new Map();
    const children = [];
    return {
      tag, children, style: {}, textContent: '', disabled: false, open: false, isConnected: false,
      value: '', get options() { return children.flatMap(child => child.tag === 'optgroup' ? child.children : [child]); },
      get selectedOptions() { return this.options.filter(child => child.tag === 'option' && child.value === this.value); },
      get nextElementSibling() {
        const siblings = this.parentElement?.children;
        return siblings?.[siblings.indexOf(this) + 1] ?? null;
      },
      getBoundingClientRect: () => ({ width: 40, height: 12 }),
      setAttribute: (name, value) => attributes.set(name, value),
      getAttribute: name => attributes.get(name),
      removeAttribute: name => attributes.delete(name),
      addEventListener: (name, fn) => listeners.set(name, fn),
      choose(value) { this.value = value; listeners.get('change')?.(); },
      append(...nodes) { nodes.forEach(node => this.appendChild(node)); },
      appendChild(node) { node.parentElement = this; node.isConnected = true; children.push(node); },
      add(option) { this.appendChild(option); if (!this.value) this.value = option.value; },
      before(node) {
        node.remove();
        node.parentElement = this.parentElement;
        node.isConnected = true;
        const siblings = this.parentElement.children;
        siblings.splice(siblings.indexOf(this), 0, node);
      },
      replaceChildren(...nodes) { children.splice(0); this.append(...nodes); },
      remove() {
        this.open = this.isConnected = false;
        const siblings = this.parentElement?.children;
        if (siblings?.includes(this)) siblings.splice(siblings.indexOf(this), 1);
        this.parentElement = null;
      },
      showModal() { this.open = true; },
      focus() { focused = this; },
      click() { if (!this.disabled) listeners.get('click')?.({ stopPropagation() {} }); },
      key(type, key, isComposing = false) {
        const result = { prevented: false, stopped: false };
        listeners.get(type)?.({ key, isComposing, preventDefault() { result.prevented = true; },
          stopPropagation() { result.stopped = true; } });
        return result;
      },
      escape() {
        let prevented = false;
        listeners.get('cancel')?.({ preventDefault() { prevented = true; } });
        if (!prevented) listeners.get('close')?.();
      },
    };
  }
  const body = element('body');
  const head = element('head');
  const bar = element('footer');
  const footerRow = element('div');
  const nativeProfile = element('button');
  nativeProfile.setAttribute('aria-label', lang === 'ru' ? 'Открыть меню профиля' : 'Open profile menu');
  nativeProfile.closest = () => null;
  footerRow.append(nativeProfile);
  const editor = element('div');
  editor.setAttribute('contenteditable', 'true');
  editor.closest = selector => selector === '[data-composer-footer-responsive]' ? bar : null;
  const reactContext = () => ({ $$typeof: Symbol.for('react.context') });
  const appScope = { id: Symbol('AppScope') };
  const registry = reactContext();
  const appProvider = reactContext();
  const cache = queryClient ?? { resetQueries: async () => {} };
  const scopeInstance = { queryClient: cache };
  const chain = new Map([[appScope.id, scopeInstance]]);
  const scope = { chain: new Map(chain), get: () => manager, queryClient: cache };
  const unrelatedScope = { chain: new Map([[appScope.id, { queryClient: cache }]]),
    get: () => { throw new Error('Unrelated scope must not be used'); }, queryClient: cache };
  let appProviderFiber = { type: appProvider, memoizedProps: { value: chain } };
  for (let depth = 0; depth < scopeProviderDepth; depth++) appProviderFiber = { return: appProviderFiber };
  const scopeFiber = { type: reactContext(), memoizedProps: { value: scope }, return: appProviderFiber };
  const unrelatedFiber = { type: reactContext(), memoizedProps: { value: unrelatedScope }, return: scopeFiber };
  const contextAncestry = useScopeRegistry ? { type: registry,
    memoizedProps: { value: new Map([[appScope.id, appProvider]]) }, return: unrelatedFiber } : null;
  function setScope(threadId, draftId) {
    editor.__reactFiber$fixture = { memoizedProps: { conversationId: threadId, executionTargetHostId: 'local',
      browserConversationId: draftId && draftPrefix + draftId }, return: { memoizedProps: { conversationId: threadId }, return: contextAncestry } };
  }
  setScope(initialDraft ? null : thread, initialDraft);
  const documentElement = element('html');
  documentElement.lang = lang;
  const usageChanges = [];
  const usageScope = () => documentElement.getAttribute('data-ccc-managed-api-usage-scope');
  function Option(text, value) { return Object.assign(element('option'), { textContent: text, value }); }
  const document = { documentElement, body, head, createElement: element,
    querySelectorAll: selector => ['main [data-codex-composer][contenteditable=true]',
      'main [data-codex-composer][contenteditable]'].includes(selector) ? [editor]
      : selector === 'button[aria-label][data-state]' ? [nativeProfile] : [] };
  const entrySlot = '/* CODEX_MANAGED_PROFILES_RUNTIME_ENTRY */ null';
  assert.ok(script.includes(entrySlot) && script.includes('import(runtimeEntry)'), 'the verified native module loader must be exercised');
  const runtimeEntry = '/assets/348410.edd33fd3e8.js';
  const source = script.replace(entrySlot, JSON.stringify(runtimeEntry))
    .replace('/* CODEX_MANAGED_PROFILES_SCOPE_REGISTRY */ false', JSON.stringify(useScopeRegistry))
    .replace('/* CODEX_MANAGED_PROFILES_DIRECT_SCOPE_LOOKUP */ false', JSON.stringify(directScopeLookup))
    .replace('import(runtimeEntry)', 'loadNativeModules(runtimeEntry)');
  const loadNativeModules = async entry => {
    assert.equal(entry, runtimeEntry);
    return { __webpack_require__: module => {
      if (module === 'bB0J' && !useScopeRegistry) return { lv: () => ({ scope }) };
      if (useScopeRegistry && module === 'OWtl') return { u: appScope };
      if (useScopeRegistry && module === 'wcOc') return directScopeLookup ? { R: registry } : { Rf: registry };
      if (useScopeRegistry && !directScopeLookup && module === 'oRPZ') return {
        iP: (value, token) => {
          assert.equal(value, chain);
          assert.equal(token, appScope);
          return scopeInstance;
        },
      };
      if (module === 'Dgwo') return { p: 'native-manager' };
      throw new Error(`Unexpected native module: ${module}`);
    } };
  };
  const extension = runInNewContext(source, { document, loadNativeModules, location: { href: rendererUrl },
    window: { electronBridge: { sendMessageFromView() {} }, dispatchEvent: event => {
      if (event.type === 'ccc-managed-api-usage-scope') usageChanges.push(usageScope());
    } }, crypto: { randomUUID }, Event, Map, Option,
    getComputedStyle: () => ({ visibility: 'visible' }), requestAnimationFrame() {},
    MutationObserver: class { observe() {} disconnect() {} }, setTimeout() {}, clearTimeout() {} });
  const state = { viewKey: initialDraft ? 'draft-' + initialDraft.toLowerCase() : thread,
    threadId: initialDraft ? null : thread, nonce: randomUUID(), revision: 7, page: 0, total: 2,
    chatId: first, chatLabel: 'A', profiles: [{ id: first, label: 'A', available: true, api: false },
      { id: second, label: 'B', available: true, api: true }] };
  const update = changes => extension.update({ ...state, ...(showGlobalConnectionPicker ? { showGlobalConnectionPicker } : {}), ...changes });
  const dialog = () => body.children.find(e => e.open);
  const action = () => extension.consume().request;
  const descendants = e => [e, ...e.children.flatMap(descendants)];
  const button = (e, name) => descendants(e).find(node => node.tag === 'button' && node.textContent === name);
  const status = e => descendants(e).find(node => node.getAttribute('role') === 'status').textContent;
  update();
  const composer = bar.children[0];
  function consent() {
    composer.click();
    dialog().children.find(e => e.tag === 'select').choose(second);
    button(dialog(), 'Continue').click();
    return dialog();
  }
  return { action, button, composer, consent, dialog, editor, setScope, state, status, update, focused: () => focused,
    head, footerRow, nativeProfile, usageScope, usageChanges, read: () => extension.consume(), cleanup: () => extension.cleanup() };
}

function nativeManager() {
  const requests = [];
  const local = { startConversation(params, options) { requests.push({ receiver: this, params, options }); } };
  const remote = { startConversation() {} };
  const manager = { forHost: host => host === 'local' ? local : remote };
  return { manager, local, remote, requests, original: manager.forHost };
}

function draftState(draftId, ticket) {
  return { viewKey: 'draft-' + draftId, threadId: null, draftStart: { draftId, ticket } };
}

test('the draft adapter preserves the native receiver for ordinary client methods', async () => {
  const requests = [];
  class NativeClient {
    #transport = { send: async (...args) => { requests.push(args); return { config: { fixture: true } }; } };
    async readConfigValues(params) { return (await this.#transport.send('config/read', params)).config; }
    get sendRequest() { return (...args) => this.#transport.send(...args); }
    startConversation() { throw new Error('An ordinary settings read must not start a conversation'); }
  }
  const local = new NativeClient();
  const remote = new NativeClient();
  const own = () => 'unchanged';
  Object.defineProperty(local, 'fixed', { value: own });
  const manager = { forHost: host => host === 'local' ? local : remote };
  const ui = setup('en', { manager, useScopeRegistry: true });
  await flush();
  const client = manager.forHost('local');
  assert.notEqual(client, local);
  assert.equal(manager.forHost('remote'), remote);
  const params = { includeLayers: false, cwd: null };
  assert.deepEqual(await client.readConfigValues(params), { fixture: true });
  assert.deepEqual(await client.sendRequest('model/list', {}), { config: { fixture: true } });
  assert.deepEqual(requests, [['config/read', params], ['model/list', {}]]);
  assert.equal(client.readConfigValues, manager.forHost('local').readConfigValues);
  assert.equal(client.fixed, own);
  assert.equal(client.constructor, NativeClient);
  ui.cleanup();
  assert.equal(manager.forHost('local'), local);
});

test('binds the qualified direct app scope without the removed helper', async () => {
  const local = { startConversation() {} };
  const manager = { forHost: () => local };
  const view = setup('en', { manager, useScopeRegistry: true, directScopeLookup: true });
  await flush();
  assert.notEqual(manager.forHost('local'), local);
  view.cleanup();
  assert.equal(manager.forHost('local'), local);
});

test('does not require an already loaded native reasoning picker to scope the chat', () => {
  const view = setup();
  assert.equal(view.composer.disabled, false);
  assert.equal(view.composer.textContent, 'Chat: A');
});

test('profile picker consumes the whole Escape press and returns focus without invoking a host shortcut', () => {
  const view = setup();
  view.update({ defaultId: first, defaultLabel: 'A' });
  for (const opener of [view.composer, view.button(view.footerRow, 'Default: A')]) {
    opener.click();
    const picker = view.dialog();
    const unhandled = { prevented: false, stopped: false };
    const handled = { prevented: true, stopped: true };
    assert.equal(view.focused().tag, 'input');
    assert.deepEqual(picker.key('keydown', 'ArrowDown'), unhandled);
    assert.deepEqual(picker.key('keydown', 'Escape', true), unhandled);
    assert.deepEqual(picker.key('keyup', 'Escape'), unhandled);
    assert.deepEqual(picker.key('keydown', 'Escape'), handled);
    assert.equal(view.dialog(), picker);
    assert.deepEqual(picker.key('keyup', 'Escape'), handled);
    assert.equal(view.dialog(), undefined);
    assert.equal(view.focused(), opener);
    assert.equal(view.action() ?? null, null);
  }
});

test('a released Escape from a previous picker cannot close a new picker', () => {
  const view = setup();
  view.composer.click();
  const previous = view.dialog();
  previous.key('keydown', 'Escape');
  view.button(previous, 'Close').click();
  view.composer.click();
  const current = view.dialog();
  assert.notEqual(current, previous);
  assert.equal(previous.key('keyup', 'Escape').prevented, false);
  assert.equal(current.key('keyup', 'Escape').prevented, false);
  assert.equal(view.dialog(), current);
});

test('folder and defaults actions use the displayed owner, not the pending menu choice', () => {
  const view = setup();
  view.update({ defaultId: second, defaultLabel: 'B' });
  view.button(view.footerRow, 'Default: B').click();
  view.dialog().children.find(e => e.tag === 'select').value = first;
  view.button(view.dialog(), 'Profile folder').click();
  const global = view.action();
  assert.equal(global.kind, 'files');
  assert.equal(global.scope, 'global');
  assert.equal(global.profile, second);
  assert.equal(global.threadId, undefined);
  view.button(view.dialog(), 'Close').click();

  view.composer.click();
  view.dialog().children.find(e => e.tag === 'select').value = second;
  view.button(view.dialog(), 'Profile folder').click();
  const ownerFolder = view.action();
  assert.equal(ownerFolder.kind, 'files');
  assert.equal(ownerFolder.scope, 'chat');
  assert.equal(ownerFolder.profile, first);
  assert.equal(ownerFolder.threadId, thread);
  view.button(view.dialog(), 'Save profile defaults…').click();
  const chat = view.action();
  assert.equal(chat.kind, 'defaults');
  assert.equal(chat.scope, 'chat');
  assert.equal(chat.profile, first);
  assert.equal(chat.threadId, thread);
  assert.equal(chat.viewKey, thread);
});

test('a new composer cannot open the previous chat folder while awaiting acknowledgement', () => {
  const view = setup();
  view.composer.click();
  const previousFolder = view.button(view.dialog(), 'Profile folder');
  view.setScope(second, null);
  view.update();
  assert.equal(view.dialog(), undefined);
  assert.equal(view.composer.disabled, true);
  previousFolder.click();
  assert.equal(view.action(), undefined);
  view.update({ viewKey: second, chatId: second, chatLabel: 'B', threadId: second });
  view.composer.click();
  const folder = view.button(view.dialog(), 'Profile folder');
  assert.equal(folder.disabled, false);
  folder.click();
  assert.equal(view.action().profile, second);
});

const defaultsReply = (requestId, label = 'A') => ({ requestId, label, ticket: randomUUID(), model: 'fixture',
  effort: 'medium', models: [{ model: 'fixture', label: 'Fixture', defaultEffort: 'medium', efforts: ['medium', 'max'] }] });

test('a late defaults response cannot reopen a closed selector or replace a later request', () => {
  const view = setup();
  const open = () => {
    view.composer.click();
    view.button(view.dialog(), 'Save profile defaults…').click();
    assert.equal(view.status(view.dialog()), 'Loading settings…');
    return view.action();
  };
  const previous = open();
  view.dialog().escape();
  assert.equal(view.action().requestId, previous.requestId);
  assert.equal(view.focused(), view.composer);
  view.update({ defaults: defaultsReply(previous.requestId) });
  assert.equal(view.dialog(), undefined);

  const current = open();
  view.update({ defaults: defaultsReply(previous.requestId) });
  assert.equal(view.dialog().getAttribute('aria-label'), 'Chat connection');
  view.update({ defaults: defaultsReply(current.requestId) });
  assert.equal(view.dialog().getAttribute('aria-label'), 'Defaults for A');
  view.button(view.dialog(), 'Close').click();
  const close = view.action();
  assert.equal(close.kind, 'close-defaults');
  assert.equal(close.requestId, current.requestId);
});

test('navigation discards a chat defaults response even when both chats use the same profile', () => {
  const view = setup();
  view.composer.click();
  view.button(view.dialog(), 'Save profile defaults…').click();
  const { requestId } = view.action();
  view.setScope(second, null);
  view.update({ viewKey: second, threadId: second, defaults: defaultsReply(requestId) });
  assert.equal(view.dialog(), undefined);
  assert.equal(view.action().requestId, requestId);
  assert.equal(view.composer.textContent, 'Chat: A');
});

test('a global defaults load stays scoped to the default while navigating chats and can be retried after a refusal', () => {
  const view = setup('ru');
  const defaultState = { defaultId: second, defaultLabel: 'B', threadId: second, viewKey: second };
  view.update({ defaultId: second, defaultLabel: 'B' });
  view.button(view.footerRow, 'По умолчанию: B').click();
  const defaults = view.button(view.dialog(), 'Сохранить настройки профиля…');
  defaults.click();
  const initial = view.action();
  assert.equal(initial.scope, 'global');
  assert.equal(initial.profile, second);
  view.setScope(second, null);
  view.update({ ...defaultState, defaults: { requestId: initial.requestId } });
  assert.equal(view.status(view.dialog()), 'Настройки недоступны.');
  assert.equal(defaults.disabled, false);
  defaults.click();
  const retry = view.action();
  view.update({ ...defaultState, defaults: defaultsReply(retry.requestId, 'B') });
  assert.equal(view.dialog().getAttribute('aria-label'), 'Настройки профиля B');
});

test('hides API usage at default selection, before the host applies the switch', () => {
  const view = setup();
  const scopeA = 'a'.repeat(64);
  const scopeB = 'b'.repeat(64);
  view.update({ defaultId: first, defaultLabel: 'A', usageScope: scopeA });
  assert.equal(view.usageScope(), scopeA);
  view.button(view.footerRow, 'Default: A').click();
  view.dialog().children.find(e => e.tag === 'select').choose(second);
  view.button(view.dialog(), 'Select').click();
  assert.equal(view.usageScope(), undefined);
  view.update({ defaultId: first, defaultLabel: 'A', usageScope: scopeA });
  assert.equal(view.usageScope(), undefined, 'a pre-selection update must not restore the old usage');
  assert.equal(view.action().profile, second);
  view.update({ defaultId: second, defaultLabel: 'B', revision: 8, usageScope: scopeB });
  assert.equal(view.usageScope(), scopeB);
  view.update({ defaultId: null, revision: 9, usageScope: null });
  assert.equal(view.usageScope(), undefined);
  assert.deepEqual(view.usageChanges.filter(Boolean), [scopeA, scopeB]);
});

test('before confirmation cancel leaves the source selected and emits no replacement', () => {
  const view = setup();
  view.button(view.consent(), 'Cancel').click();
  assert.equal(view.dialog(), undefined);
  assert.equal(view.action(), undefined);
  assert.equal(view.composer.textContent, 'Chat: A');
  assert.equal(view.focused(), view.composer);
});

test('waiting for a scoped reply prevents duplicate confirmations and closes on success', () => {
  const view = setup();
  const consent = view.consent();
  const confirm = view.button(consent, 'Change connection');
  confirm.click();
  const request = view.action();
  assert.equal(request.kind, 'replace');
  assert.equal(request.viewKey, thread);
  assert.equal(request.threadId, thread);
  assert.equal(request.profile, second);
  assert.equal(request.nonce, view.state.nonce);
  assert.equal(request.revision, 7);
  assert.equal(confirm.disabled, true);
  assert.equal(view.button(consent, 'Cancel').disabled, true);
  consent.escape();
  confirm.click();
  assert.equal(view.action(), null);
  view.update({ message: 'Unrelated status', replacement: { requestId: randomUUID(), succeeded: true } });
  assert.equal(view.dialog(), consent);
  assert.match(view.status(consent), /^Changing connection/);
  view.update({ chatId: second, chatLabel: 'B', replacement: { requestId: request.requestId, succeeded: true } });
  assert.equal(view.dialog(), undefined);
  assert.equal(view.composer.textContent, 'Chat: B');
  assert.equal(view.focused(), view.composer);
});

test('an explicit refusal remains visible and a late reply cannot dismiss a retry', () => {
  const view = setup();
  const consent = view.consent();
  const confirm = view.button(consent, 'Change connection');
  confirm.click();
  const refusal = { requestId: view.action().requestId, succeeded: false, message: 'The target declined.' };
  view.update({ replacement: refusal });
  assert.equal(view.dialog(), consent);
  assert.equal(view.status(consent), refusal.message);
  assert.equal(view.composer.textContent, 'Chat: A');
  assert.equal(confirm.disabled, false);
  confirm.click();
  const retry = view.action();
  assert.notEqual(retry.requestId, refusal.requestId);
  view.update({ replacement: { ...refusal, succeeded: true } });
  assert.equal(view.dialog(), consent);
  assert.equal(confirm.disabled, true);
  view.update({ chatId: second, chatLabel: 'B', replacement: { requestId: retry.requestId, succeeded: true } });
  assert.equal(view.dialog(), undefined);
});

test('a new renderer session discards an unconsumed confirmation', () => {
  const view = setup();
  view.button(view.consent(), 'Change connection').click();
  view.update({ nonce: randomUUID() });
  assert.equal(view.dialog(), undefined);
  assert.equal(view.action(), null);
  assert.equal(view.composer.textContent, 'Chat: A');
});

test('confirmation cannot reuse consent after the displayed connection state changes', () => {
  for (const change of [{ revision: 8 }, { chatId: second }, { busy: true }]) {
    const view = setup();
    const confirm = view.button(view.consent(), 'Change connection');
    view.update(change);
    assert.equal(view.dialog(), undefined);
    confirm.click();
    assert.ok(!view.action());
  }
});

test('confirmation reads the live view and only delivers an action while it remains current', () => {
  for (const confirmBeforeNavigation of [false, true]) {
    const view = setup();
    const confirm = view.button(view.consent(), 'Change connection');
    if (confirmBeforeNavigation) confirm.click();
    view.setScope(randomUUID());
    if (!confirmBeforeNavigation) confirm.click();
    assert.ok(!view.action());
    assert.equal(view.dialog(), undefined);
  }
});

test('an unbound existing chat needs explicit consent and cannot request a draft start', () => {
  const view = setup();
  view.update({ chatId: null, chatLabel: null });
  view.composer.click();
  view.dialog().children.find(e => e.tag === 'select').choose(second);
  view.button(view.dialog(), 'Attach chat…').click();
  assert.ok(!view.action());
  view.button(view.dialog(), 'Attach chat').click();
  const { context, request } = view.read();
  assert.equal(context.draftId, undefined);
  assert.equal(request.kind, 'replace');
  assert.equal(request.threadId, thread);
  assert.equal(request.profile, second);
});

test('the default control keeps the native footer button intact and cleans up its own layout', () => {
  const view = setup('ru');
  const global = view.footerRow.children[0];
  const label = 'По умолчанию: ' + 'Профиль '.repeat(12);
  view.update({ defaultLabel: 'Профиль '.repeat(12) });
  assert.deepEqual(view.footerRow.children, [global, view.nativeProfile]);
  assert.equal(global.title, label);
  assert.equal(global.getAttribute('aria-haspopup'), 'dialog');
  assert.equal(view.head.children.length, 1);
  assert.match(view.head.children[0].textContent, /flex-wrap: wrap/);
  assert.match(view.head.children[0].textContent, /text-overflow: ellipsis/);
  view.cleanup();
  assert.deepEqual(view.footerRow.children, [view.nativeProfile]);
  assert.equal(view.head.children.length, 0);
});

test('the chat picker and API usage remain available when the global connection picker is hidden', () => {
  const view = setup('en', { showGlobalConnectionPicker: false });
  view.update({ usageScope: 'a'.repeat(64) });
  assert.deepEqual(view.footerRow.children, [view.nativeProfile]);
  assert.equal(view.head.children.length, 0);
  assert.equal(view.read().anchored, true);
  assert.equal(view.usageScope(), 'a'.repeat(64));
  view.composer.click();
  assert.ok(view.dialog());
});

test('a delayed native opening uses only its own one-time grant after navigation', async () => {
  const { manager, local, remote, requests } = nativeManager();
  const view = setup('en', { initialDraft: firstDraft.toUpperCase(), manager });
  view.update(draftState(firstDraft, firstTicket));
  await flush();
  assert.equal(view.composer.disabled, false);
  assert.equal(view.read().context.draftId, firstDraft);
  view.setScope(null, secondDraft);
  view.update({ ...draftState(secondDraft, secondTicket), chatId: second, chatLabel: 'B', draftProfile: second });
  assert.equal(view.read().context.draftId, secondDraft);
  assert.equal(manager.forHost('remote'), remote);

  const nativeParams = { config: { model_reasoning_effort: 'max' }, attachments: [{ type: 'file' }] };
  const client = manager.forHost('local');
  const missing = { clientThreadId: draftPrefix + randomUUID() };
  client.startConversation(nativeParams, missing);
  assert.equal(requests[0].params, nativeParams);
  const delayed = { clientThreadId: draftPrefix + firstDraft };
  client.startConversation(nativeParams, delayed);
  assert.equal(requests[1].receiver, local);
  assert.equal(requests[1].options, delayed);
  assert.equal(requests[1].params.attachments, nativeParams.attachments);
  assert.equal(requests[1].params.config.model_reasoning_effort, 'max');
  assert.equal(requests[1].params.config[startField].draftId, firstDraft);
  assert.equal(requests[1].params.config[startField].ticket, firstTicket);
  assert.equal(nativeParams.config[startField], undefined);
  client.startConversation(nativeParams, delayed);
  assert.equal(requests[2].params, nativeParams, 'the grant cannot be reused');
  client.startConversation({}, { clientThreadId: draftPrefix + secondDraft });
  assert.equal(requests[3].params.config[startField].ticket, secondTicket);
  view.cleanup();
});

test('the Store scope registry binds a restored draft to its own native scope and hides the global picker', async () => {
  const { manager, original, requests } = nativeManager();
  const view = setup('en', { initialDraft: firstDraft, manager, useScopeRegistry: true, showGlobalConnectionPicker: false,
    rendererUrl: 'app://-/index.html?restoreLastRoute=1', scopeProviderDepth: 320 });
  view.update({ ...draftState(firstDraft, firstTicket), defaultId: first, defaultLabel: 'A' });
  await flush();
  assert.equal(view.button(view.footerRow, 'Default: A'), undefined);
  assert.equal(view.composer.disabled, false);
  manager.forHost('local').startConversation({}, { clientThreadId: draftPrefix + firstDraft });
  assert.equal(requests[0].params.config[startField].ticket, firstTicket);
  view.cleanup();
  assert.equal(manager.forHost, original);
});

test('a pending pin cannot use the previous grant and starts only after acknowledgement', async () => {
  const { manager, requests } = nativeManager();
  const view = setup('en', { initialDraft: firstDraft, manager });
  view.update(draftState(firstDraft, firstTicket));
  await flush();
  view.composer.click();
  view.dialog().children.find(node => node.tag === 'select').choose(second);
  view.button(view.dialog(), 'Select').click();
  assert.equal(view.action().profile, second);

  const options = { clientThreadId: draftPrefix + firstDraft };
  const attachments = Object.freeze([{ mockAttachmentId: 'synthetic-image' }]);
  const params = Object.freeze({ attachments, config: Object.freeze({ model_reasoning_effort: 'medium' }) });
  manager.forHost('local').startConversation(params, options);
  assert.equal(requests[0].params, params);
  assert.equal(requests[0].params.config[startField], undefined);
  view.update({ ...draftState(firstDraft, secondTicket), chatId: second, chatLabel: 'B', draftProfile: second });
  manager.forHost('local').startConversation(params, options);
  assert.equal(requests[1].params.config[startField].ticket, secondTicket);
  assert.equal(requests[1].params.config.model_reasoning_effort, 'medium');
  assert.equal(requests[1].params.attachments, attachments);
  assert.equal(requests[1].options, options);
  assert.equal(params.config[startField], undefined);
  view.cleanup();
});

test('a draft following the default cannot use its old grant while a global change is pending', async () => {
  const { manager, requests } = nativeManager();
  const view = setup('en', { initialDraft: firstDraft, manager });
  const old = { ...draftState(firstDraft, firstTicket), defaultId: first, defaultLabel: 'A' };
  view.update(old);
  await flush();
  view.button(view.footerRow, 'Default: A').click();
  view.dialog().children.find(node => node.tag === 'select').choose(second);
  view.button(view.dialog(), 'Select').click();
  const client = manager.forHost('local');
  const options = { clientThreadId: draftPrefix + firstDraft };

  view.update(old);
  client.startConversation({}, options);
  assert.equal(requests[0].params.config, undefined, 'a stale update must not release the old grant');
  assert.equal(view.action().profile, second);
  client.startConversation({}, options);
  assert.equal(requests[1].params.config, undefined, 'reading the request is not an acknowledgement');

  view.update({ ...draftState(firstDraft, secondTicket), defaultId: second, defaultLabel: 'B',
    chatId: second, chatLabel: 'B', revision: 8 });
  client.startConversation({}, options);
  assert.equal(requests[2].params.config[startField].ticket, secondTicket);
  view.cleanup();
});

test('a draft pinned to its own connection is not treated as following a pending default', async () => {
  const { manager, requests } = nativeManager();
  const view = setup('en', { initialDraft: firstDraft, manager });
  view.update({ ...draftState(firstDraft, firstTicket), defaultId: first, defaultLabel: 'A', draftProfile: first });
  await flush();
  view.button(view.footerRow, 'Default: A').click();
  view.dialog().children.find(node => node.tag === 'select').choose(second);
  view.button(view.dialog(), 'Select').click();
  manager.forHost('local').startConversation({}, { clientThreadId: draftPrefix + firstDraft });
  assert.equal(requests[0].params.config[startField].ticket, firstTicket);
  view.cleanup();
});

test('new renderer sessions and detach revoke grants even through a retained native client', async () => {
  const { manager, original, requests } = nativeManager();
  const view = setup('en', { initialDraft: firstDraft, manager });
  view.update(draftState(firstDraft, firstTicket));
  await flush();
  const retained = manager.forHost('local');
  const options = { clientThreadId: draftPrefix + firstDraft };
  const nonce = randomUUID();
  view.update({ nonce });
  retained.startConversation({}, options);
  assert.equal(requests[0].params.config, undefined);
  view.update({ ...draftState(firstDraft, secondTicket), nonce });
  view.cleanup();
  assert.equal(manager.forHost, original);
  retained.startConversation({}, options);
  assert.equal(requests[1].params.config, undefined);
});

test('a draft without the qualified manager leaves the selector disabled', async () => {
  const view = setup('en', { initialDraft: firstDraft });
  view.update(draftState(firstDraft, firstTicket));
  await flush();
  assert.equal(view.composer.disabled, true);
  assert.equal(view.read().context.draftId, firstDraft);
  view.cleanup();
});

test('only acknowledged composer profile changes reset the local native model and config cache', async () => {
  const { manager } = nativeManager();
  const keys = [ ['user-saved-config', 'local', null], ['config', 'read-response', 'local'],
    ['config', 'effective', 'local'], ['config', 'layered-response', 'local'], ['models', 'list', 'local', 'apikey'],
    ['models', 'list', 'local', 'team'], ['models', 'list', 'remote'], ['user-saved-config', 'remote'],
    ['config', 'mcp', 'local'], ['profile', 'usage', 'local'], ['account', 'local'] ];
  const resets = [];
  const queryClient = { async resetQueries({ predicate }) { resets.push(keys.filter(queryKey => predicate({ queryKey }))); } };
  const view = setup('en', { initialDraft: firstDraft, manager, queryClient });
  view.update({ ...draftState(firstDraft, firstTicket), chatSettingsRevision: 'a1' });
  await flush();
  assert.deepEqual(resets, [keys.slice(0, 5)]);
  view.update({ ...draftState(firstDraft, firstTicket), chatSettingsRevision: 'a1', defaultId: second, revision: 8 });
  assert.equal(resets.length, 1, 'a global change must not reload a still-pinned composer');
  view.setScope(null, secondDraft);
  view.update({ ...draftState(firstDraft, firstTicket), chatSettingsRevision: 'old' });
  assert.equal(resets.length, 1, 'the abandoned composer must not update shared native queries');
  const currentB = { ...draftState(secondDraft, secondTicket), chatId: second, chatLabel: 'B' };
  view.update(currentB);
  assert.deepEqual(resets, [keys.slice(0, 5), keys.slice(0, 5)]);
  view.update({ ...currentB, chatSettingsRevision: 'b1' });
  assert.equal(resets.length, 2, 'initial worker preparation does not refetch twice');
  view.update({ ...currentB, chatSettingsRevision: 'b2' });
  assert.equal(resets.length, 3, 'a newly applied revision must refresh its native view');
  view.cleanup();
  view.update(currentB);
  assert.equal(resets.length, 3);
});
