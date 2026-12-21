(() => {
  const marker = 'data-ccc-managed-profiles';
  const dialogMarker = 'data-ccc-managed-profile-dialog';
  const usageScopeAttribute = 'data-ccc-managed-api-usage-scope';
  const usageScopeChanged = 'ccc-managed-api-usage-scope';
  const guid = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
  const draftStartField = 'codex_runtime_kit.draft_start';
  const runtimeEntry = /* CODEX_MANAGED_PROFILES_RUNTIME_ENTRY */ null;
  const usesScopeRegistry = /* CODEX_MANAGED_PROFILES_SCOPE_REGISTRY */ false;
  const usesDirectScopeLookup = /* CODEX_MANAGED_PROFILES_DIRECT_SCOPE_LOOKUP */ false;
  const draftPrefix = 'client-new-thread:';
  const isWorkPage = () => location.href === 'app://-/index.html' ||
    location.href === 'app://-/index.html?restoreLastRoute=1';
  const nativeDraftId = value => typeof value === 'string' && value.startsWith(draftPrefix) &&
    guid.test(value.slice(draftPrefix.length)) ? value.slice(draftPrefix.length).toLowerCase() : null;
  const visible = node => {
    const box = node.getBoundingClientRect();
    return box.width > 0 && box.height > 0 && getComputedStyle(node).visibility === 'visible';
  };
  const text = (english, russian) => document.documentElement.lang.toLowerCase().startsWith('ru') ? russian : english;
  const one = (selector, root = document) => {
    const matches = [...root.querySelectorAll(selector)].filter(visible);
    return matches.length === 1 ? matches[0] : null;
  };
  const fiber = element => {
    for (let node = element, depth = 0; node && depth < 8; node = node.parentElement, depth++) {
      const keys = Object.getOwnPropertyNames(node).filter(key => key.startsWith('__reactFiber$'));
      if (keys.length === 1) return node[keys[0]];
    }
    return null;
  };

  let state, action, dialog, footer, composer, menuRow, footerLayout, disconnectTimer;
  let schedule = 0;
  let disposed = false;
  let awaitingDefault = false;
  let draftPin = null;
  let currentView;
  const draftStarts = new Map();
  let draftManager, originalForHost, managedForHost, loadingDraftManager, blockedDraft;
  let composerQueries, composerCacheView;

  function refreshComposerQueries() {
    if (!composerQueries || !currentView || currentView.key !== state.viewKey ||
        currentView.threadId !== state.threadId) return;
    const next = { session: state.nonce, profile: state.chatId, revision: state.chatSettingsRevision };
    const previous = composerCacheView;
    composerCacheView = next;
    if (previous?.session === next.session && previous.profile === next.profile &&
        (!previous.revision || previous.revision === next.revision)) return;

    // Native Work caches config and models by host, not by managed connection. Reset the
    // qualified local query families together so observers stop presenting the previous catalog.
    composerQueries.resetQueries({ predicate: ({ queryKey: key }) => Array.isArray(key) && (
      key[0] === 'user-saved-config' && key[1] === 'local' || key[2] === 'local' && (
        key[0] === 'config' && ['read-response', 'layered-response', 'effective', 'layers'].includes(key[1]) ||
        key[0] === 'models' && key[1] === 'list' && key[3] !== 'team')) }).catch(() => {});
  }

  function findContext(root, context) {
    if (context?.$$typeof !== Symbol.for('react.context')) return null;
    for (let node = root; node; node = node.return) {
      if (node.type === context) return node.memoizedProps?.value;
    }
    return null;
  }

  function readAppScope(require) {
    if (!usesScopeRegistry) return require('bB0J').lv()?.scope;
    // The verified Work renderer registers AppScope in the editor's React ancestry.
    const editor = one('main [data-codex-composer][contenteditable]');
    const root = fiber(editor);
    const appScope = require('OWtl').u;
    const registry = require('wcOc')[usesDirectScopeLookup ? 'R' : 'Rf'];
    const contexts = findContext(root, registry);
    const chain = contexts instanceof Map ? findContext(root, contexts.get(appScope.id)) : null;
    if (!(chain instanceof Map) || !chain.has(appScope.id)) return null;
    const instance = usesDirectScopeLookup ? chain.get(appScope.id) : require('oRPZ').iP(chain, appScope);
    if (!instance) return null;

    // A native scope context exposes the manager and query client. Require it to resolve
    // the same AppScope instance as the editor's registry before using either service.
    for (let node = root; node; node = node.return) {
      if (node.type?.$$typeof !== Symbol.for('react.context')) continue;
      const scope = node.memoizedProps?.value;
      if (typeof scope?.get === 'function' && scope.chain instanceof Map &&
          scope.chain.get(appScope.id) === instance && scope.queryClient === instance.queryClient) return scope;
    }
    return null;
  }

  function attachDraftManager() {
    if (!runtimeEntry || loadingDraftManager || draftManager && draftManager.forHost === managedForHost) return;
    // Only the verified archive reaches this extension. The normal Work submit crosses to the
    // native manager before thread/start and retains its native clientThreadId in these options.
    loadingDraftManager = import(runtimeEntry).then(({ __webpack_require__: require }) => {
      if (disposed || !state) return;
      const scope = readAppScope(require);
      const manager = scope?.get(require('Dgwo').p);
      const descriptor = manager && Object.getOwnPropertyDescriptor(manager, 'forHost');
      if (!descriptor?.writable || typeof descriptor.value !== 'function' ||
          typeof scope?.queryClient?.resetQueries !== 'function') return;
      const original = descriptor.value;
      const proxies = new WeakMap();
      const wrap = function (host) {
        const client = Reflect.apply(original, this, arguments);
        if (host !== 'local' || !client || typeof client.startConversation !== 'function') return client;
        if (!proxies.has(client)) {
          const methods = new Map();
          const proxy = new Proxy(client, {
            get(target, method) {
              const value = Reflect.get(target, method, target);
              if (typeof value !== 'function' || method === 'constructor') return value;
              const own = Reflect.getOwnPropertyDescriptor(target, method);
              if (own?.configurable === false && own.writable === false) return value;
              if (method !== 'startConversation') {
                // Native methods (e.g. readConfigValues) can access private fields on the real client.
                const cached = methods.get(method);
                if (cached?.value === value) return cached.forward;
                const forward = function () {
                  'use strict';
                  return Reflect.apply(value, this === proxy ? target : this, arguments);
                };
                methods.set(method, { value, forward });
                return forward;
              }
              return function (params, options) {
                const draftId = nativeDraftId(options?.clientThreadId);
                const grant = draftStarts.get(draftId);
                if (!state || manager.forHost !== wrap || blockedDraft === draftId || !grant || grant.used ||
                    awaitingDefault && grant.followsDefault ||
                    !params || params.config != null && (typeof params.config !== 'object' || Array.isArray(params.config)))
                  return Reflect.apply(value, target, arguments);
                grant.used = true;
                return Reflect.apply(value, target, [{ ...params, config: { ...params.config,
                  [draftStartField]: { draftId, ticket: grant.ticket } } }, options]);
              };
            },
          });
          proxies.set(client, proxy);
        }
        return proxies.get(client);
      };
      manager.forHost = wrap;
      draftManager = manager;
      originalForHost = original;
      managedForHost = wrap;
      composerQueries = scope.queryClient;
      mount();
    }).catch(() => {}).finally(() => { loadingDraftManager = null; });
  }

  function readComposer() {
    const editor = one('main [data-codex-composer][contenteditable=true]');
    if (!editor) return null;
    const bar = editor.closest('[data-composer-footer-responsive]');
    if (!bar || !visible(bar)) return null;

    // The native picker needs the chat scope to load, so its presence cannot qualify that scope.
    // The Work window uses a memory router. The same location provider supplies the native
    // editor and its thread route even though the window URL remains app://-/index.html.
    let local = false, route = null;
    const conversations = [];
    const drafts = new Set();
    for (let node = fiber(editor), depth = 0; node && depth < 160; node = node.return, depth++) {
      const props = node.memoizedProps;
      if (props?.executionTargetHostId === 'local') local = true;
      const draftId = nativeDraftId(props?.browserConversationId) ?? nativeDraftId(props?.clientThreadId);
      if (draftId) drafts.add(draftId);
      if (props && Object.hasOwn(props, 'conversationId')) {
        const id = props.conversationId;
        if (id === null || typeof id === 'string' && guid.test(id))
          conversations.push(id?.toLowerCase() ?? null);
      }
      const value = props?.value;
      const location = value?.location;
      if (!location || !['POP', 'PUSH', 'REPLACE'].includes(value.navigationType) ||
          typeof location.key !== 'string' || !/^[a-z0-9_-]{1,48}$/i.test(location.key)) continue;
      const path = location.pathname;
      const id = typeof path === 'string' && path.startsWith('/local/') ? path.slice(7) : null;
      if (path === '/' || (id && guid.test(id)))
        route ??= { bar, key: location.key, threadId: id?.toLowerCase() || null };
    }
    // Work's local editor can sit outside the router. Its native composer providers carry
    // a matching conversation ID (or an explicit null for a draft) under the local host.
    const localScope = local && conversations.length >= 2 && conversations.every(id => id === conversations[0]);
    const threadId = route?.threadId ?? (localScope ? conversations[0] : null);
    if (threadId) return { bar, key: route?.key ?? threadId, threadId };
    if (editor.getAttribute('contenteditable') !== 'true' || (!route && !localScope) || drafts.size !== 1) return null;
    const [draftId] = drafts;
    return { bar, key: 'draft-' + draftId, threadId: null, draftId };
  }

  function readFooter() {
    const labels = new Set(['Open profile menu', 'Open settings', 'Открыть меню профиля', 'Открыть настройки']);
    const matches = [...document.querySelectorAll('button[aria-label][data-state]')]
      .filter(button => visible(button) && labels.has(button.getAttribute('aria-label')) && !button.closest('main'));
    return matches.length === 1 ? matches[0] : null;
  }

  function move(node, anchor) {
    if (node.parentElement !== anchor) anchor.appendChild(node);
  }

  function setLabel(node, value) {
    if (node.textContent !== value) node.textContent = value;
  }

  function makeButton(label, fn) {
    const button = document.createElement('button');
    button.type = 'button';
    button.className = 'rounded-md px-2 py-1 text-xs text-token-text-primary hover:bg-token-bg-tertiary focus-visible:outline';
    button.textContent = label;
    button.addEventListener('click', event => {
      event.stopPropagation();
      fn(button);
    });
    return button;
  }

  function submit(kind, fields = {}) {
    if (!state?.nonce || action || kind === 'default' && awaitingDefault) return false;
    action = { kind, nonce: state.nonce, revision: state.revision, page: state.page, ...fields };
    if (kind === 'draft') blockedDraft = currentView?.draftId;
    if (kind === 'default' && fields.profile !== state.defaultId) {
      awaitingDefault = true;
      publishUsageScope(null);
    }
    return true;
  }

  function profileActionScope(scope) {
    if (!state) return null;
    if (scope === 'global') return !awaitingDefault && guid.test(state.defaultId)
      ? { scope, profile: state.defaultId } : null;
    if (!currentView || currentView.key !== state.viewKey || currentView.threadId !== state.threadId || !guid.test(state.chatId))
      return null;
    return { scope, profile: state.chatId, viewKey: currentView.key, threadId: currentView.threadId };
  }

  function publishUsageScope(value) {
    const root = document.documentElement;
    const scope = typeof value === 'string' && /^[0-9a-f]{64}$/.test(value) ? value : null;
    if (root.getAttribute(usageScopeAttribute) === scope) return;
    if (scope) root.setAttribute(usageScopeAttribute, scope);
    else root.removeAttribute(usageScopeAttribute);
    window.dispatchEvent(new Event(usageScopeChanged));
  }

  function closeDialog(cancelDefaults = true) {
    if (!dialog) return;
    const { opener, defaultsRequestId } = dialog;
    if (cancelDefaults && defaultsRequestId) submit('close-defaults', { requestId: defaultsRequestId });
    dialog.node.remove();
    dialog = null;
    if (opener?.isConnected) opener.focus();
  }

  function showDialog(scope, opener) {
    closeDialog();
    const node = document.createElement('dialog');
    node.setAttribute(dialogMarker, scope);
    node.className = 'fixed m-auto w-[440px] max-w-[90vw] rounded-xl border p-4 bg-token-bg-primary text-token-text-primary shadow-xl';
    node.style.colorScheme = 'light dark';
    node.style.background = 'Canvas';
    node.style.color = 'CanvasText';
    node.setAttribute('aria-label', scope === 'global' ? text('Default connection', 'Подключение по умолчанию')
      : text('Chat connection', 'Подключение чата'));
    node.addEventListener('close', () => { if (dialog?.node === node) closeDialog(); }, { once: true });
    node.addEventListener('click', event => {
      if (event.target !== node) return;
      const bounds = node.getBoundingClientRect();
      if (event.clientX < bounds.left || event.clientX > bounds.right ||
          event.clientY < bounds.top || event.clientY > bounds.bottom) closeDialog();
    });
    // Keep both halves of Escape inside the picker so the host cannot refocus its composer after close.
    let escapePressed = false;
    node.addEventListener('keydown', event => {
      if (event.key !== 'Escape' || event.isComposing || dialog?.node !== node) return;
      event.preventDefault();
      event.stopPropagation();
      escapePressed = true;
    }, true);
    node.addEventListener('keyup', event => {
      if (event.key !== 'Escape' || !escapePressed || dialog?.node !== node) return;
      event.preventDefault();
      event.stopPropagation();
      closeDialog();
    }, true);
    const label = document.createElement('h2');
    label.textContent = node.getAttribute('aria-label');
    label.className = 'mb-2 text-sm font-semibold';
    const status = document.createElement('p');
    status.setAttribute('role', 'status');
    status.className = 'my-2 text-xs';
    const filter = document.createElement('input');
    filter.type = 'search';
    filter.placeholder = text('Search this page', 'Поиск на этой странице');
    filter.setAttribute('aria-label', filter.placeholder);
    filter.className = 'mb-2 block w-full rounded-md border p-2 bg-token-bg-primary text-token-text-primary';
    filter.addEventListener('input', renderDialog);
    const list = document.createElement('select');
    list.size = 7;
    list.setAttribute('aria-label', text('Available connections', 'Доступные подключения'));
    list.className = 'block w-full rounded border p-1';
    list.addEventListener('dblclick', () => apply.click());
    list.addEventListener('change', renderDialog);
    list.addEventListener('keydown', event => {
      if (event.key === 'Enter') { event.preventDefault(); apply.click(); }
    });
    const nav = document.createElement('div');
    nav.className = 'my-2 flex flex-wrap gap-2';
    const previous = makeButton(text('Previous', 'Назад'), () => submit('page', { page: state.page - 1 }));
    const next = makeButton(text('Next', 'Далее'), () => submit('page', { page: state.page + 1 }));
    const apply = makeButton(text('Select', 'Выбрать'), () => {
      const profile = list.value;
      if (!guid.test(profile)) return;
      if (scope === 'global') submit('default', { profile });
      else if (currentView?.threadId) {
        const label = list.selectedOptions[0]?.textContent || '';
        showConsent(profile, label, opener);
      } else if (currentView) {
        submit('draft', { profile, viewKey: currentView.key });
      }
    });
    const files = makeButton(text('Profile folder', 'Папка профиля'), () => {
      const target = profileActionScope(scope);
      if (target) submit('files', target);
    });
    const defaults = makeButton(text('Save profile defaults…', 'Сохранить настройки профиля…'), () => {
      const target = profileActionScope(scope);
      const requestId = crypto.randomUUID();
      if (target && submit('defaults', { ...target, requestId })) {
        dialog.defaultsRequestId = requestId;
        dialog.defaultsError = null;
        renderDialog();
      }
    });
    const followDefault = makeButton(text('Follow default', 'Как по умолчанию'), () => {
      if (scope === 'chat' && currentView && !currentView.threadId)
        submit('draft', { profile: null, viewKey: currentView.key });
    });
    const close = makeButton(text('Close', 'Закрыть'), () => closeDialog());
    const advanced = document.createElement('details');
    const summary = document.createElement('summary');
    summary.textContent = text('More actions', 'Дополнительные действия');
    summary.className = 'cursor-pointer text-xs';
    advanced.append(summary, files, defaults, followDefault);
    nav.append(apply, close);
    const pages = document.createElement('div');
    pages.className = 'flex gap-2';
    pages.append(previous, next);
    node.append(label, status, filter, list, pages, nav, advanced);
    document.body.appendChild(node);
    dialog = { node, opener, scope, status, filter, list, previous, next, apply, files, defaults, followDefault, rendered: null };
    renderDialog();
    node.showModal();
    filter.focus();
  }

  function showDefaults(settings) {
    const { opener, scope } = dialog;
    closeDialog(false);
    const node = document.createElement('dialog');
    node.setAttribute(dialogMarker, 'defaults');
    node.style.background = 'Canvas';
    node.style.color = 'CanvasText';
    node.className = 'fixed m-auto w-[440px] max-w-[90vw] rounded-xl border p-4 shadow-xl';
    const title = document.createElement('h2');
    title.textContent = text('Defaults for ', 'Настройки профиля ') + settings.label;
    title.className = 'mb-2 text-sm font-semibold';
    node.setAttribute('aria-label', title.textContent);
    const model = document.createElement('select');
    const effort = document.createElement('select');
    model.setAttribute('aria-label', text('Model', 'Модель'));
    effort.setAttribute('aria-label', text('Reasoning effort', 'Усилие рассуждения'));
    for (const select of [model, effort]) select.className = 'rounded border p-1';
    for (const available of settings.models) model.add(new Option(available.label, available.model));
    if (settings.model) model.value = settings.model;
    const fillEffort = () => {
      effort.replaceChildren();
      const selected = settings.models.find(option => option.model === model.value);
      for (const value of selected?.efforts ?? []) effort.add(new Option(value, value));
      const initial = selected?.model === settings.model ? settings.effort ?? selected?.defaultEffort : selected?.defaultEffort;
      if (initial && [...effort.options].some(option => option.value === initial)) effort.value = initial;
    };
    model.addEventListener('change', fillEffort);
    fillEffort();
    const status = document.createElement('p');
    status.setAttribute('role', 'status');
    const close = makeButton(text('Close', 'Закрыть'), () => closeDialog());
    const apply = makeButton(text('Save defaults', 'Сохранить настройки'), async button => {
      if (!model.value) return;
      button.disabled = true;
      const edits = [{ keyPath: 'model', value: model.value, mergeStrategy: 'upsert' }];
      if (effort.value) edits.push({ keyPath: 'model_reasoning_effort', value: effort.value, mergeStrategy: 'upsert' });
      const response = await saveNativeDefaults(settings.ticket, edits);
      setLabel(status, response ? text('Saved for new work.', 'Сохранено для новых задач.')
        : text('Could not save. Open the profile defaults again.', 'Запись не удалась. Откройте настройки профиля снова.'));
    });
    const controls = document.createElement('div');
    controls.className = 'my-2 flex flex-wrap gap-2';
    controls.append(model, effort, apply, close);
    node.append(title, controls, status);
    node.addEventListener('close', () => { if (dialog?.node === node) closeDialog(); }, { once: true });
    document.body.appendChild(node);
    dialog = { node, opener, scope: 'defaults', defaultsScope: scope, defaultsRequestId: settings.requestId, status };
    node.showModal();
    model.focus();
  }

  function saveNativeDefaults(ticket, edits) {
    const id = 'ccc-defaults-' + crypto.randomUUID();
    return new Promise(resolve => {
      const finish = result => {
        clearTimeout(timeout);
        window.removeEventListener('message', receive);
        resolve(result);
      };
      const receive = event => {
        const reply = event.data;
        if (reply?.type !== 'mcp-response' || reply.hostId !== 'local' || reply.message?.id !== id) return;
        finish(reply.message.result?.status === 'ok');
      };
      const timeout = setTimeout(() => finish(false), 35000);
      window.addEventListener('message', receive);
      window.electronBridge.sendMessageFromView({ type: 'mcp-request', hostId: 'local', request: {
        id, method: 'config/batchWrite', params: { edits, expectedVersion: ticket, filePath: null, reloadUserConfig: false }
      }}).catch(() => finish(false));
    });
  }

  function showConsent(profile, label, opener) {
    if (!currentView?.threadId) return;
    const view = currentView;
    const scope = { nonce: state.nonce, revision: state.revision, chatId: state.chatId };
    closeDialog();
    const node = document.createElement('dialog');
    node.setAttribute(dialogMarker, 'consent');
    node.style.background = 'Canvas';
    node.style.color = 'CanvasText';
    node.className = 'fixed m-auto max-w-[460px] rounded-xl border p-4 shadow-xl';
    const notice = document.createElement('p');
    notice.textContent = text(
      'Allow the selected provider to receive this chat’s context on future requests? If a new session is needed, the original will be archived and this chat’s link will still work.',
      'Разрешить выбранному провайдеру получать контекст этого чата при последующих запросах? Если понадобится новая сессия, исходная будет архивирована, а ссылка на чат продолжит работать.');
    const name = document.createElement('strong');
    const unbound = !state.chatId;
    name.textContent = (state.chatLabel || text('Unknown connection', 'Владелец неизвестен')) + ' → ' + label;
    const status = document.createElement('p');
    status.setAttribute('role', 'status');
    const confirm = makeButton(unbound ? text('Attach chat', 'Подключить чат')
      : text('Change connection', 'Сменить подключение'), () => {
      mount();
      if (dialog?.node !== node || dialog.requestId) return;
      const requestId = crypto.randomUUID();
      if (!submit('replace', { profile, viewKey: view.key, threadId: view.threadId, requestId })) return;
      dialog.requestId = requestId;
      confirm.disabled = cancel.disabled = true;
      setLabel(status, text('Changing connection…', 'Подключение меняется…'));
    });
    const cancel = makeButton(text('Cancel', 'Отмена'), closeDialog);
    node.addEventListener('cancel', event => {
      if (dialog?.node === node && dialog.requestId) event.preventDefault();
    });
    node.addEventListener('close', () => { if (dialog?.node === node) closeDialog(); }, { once: true });
    node.append(notice, name, status, cancel, confirm);
    document.body.appendChild(node);
    dialog = { node, opener, scope: 'consent', consent: scope, status, confirm, cancel };
    node.showModal();
    cancel.focus();
  }

  function renderDialog() {
    if (!dialog || !state) return;
    if (dialog.scope === 'defaults') return;
    if (dialog.scope === 'consent') {
      const consent = dialog.consent;
      if (!dialog.requestId && (state.nonce !== consent.nonce || state.revision !== consent.revision ||
          state.chatId !== consent.chatId || state.viewKey !== currentView?.key || state.threadId !== currentView?.threadId || state.busy)) {
        closeDialog();
        return;
      }
      const reply = state.replacement;
      if (!dialog.requestId || reply?.requestId !== dialog.requestId) return;
      if (reply.succeeded) {
        closeDialog();
      } else {
        dialog.requestId = null;
        dialog.confirm.disabled = dialog.cancel.disabled = false;
        setLabel(dialog.status, reply.message || text('Connection change unavailable.', 'Смена подключения недоступна.'));
      }
      return;
    }
    const configuration = dialog.scope === 'global' ? state.defaultConfiguration : state.chatConfiguration;
    const statusText = ({
      Current: text('Local configuration checked; connection readiness is separate.',
        'Локальная конфигурация проверена. Это не подтверждает готовность подключения.'),
      Pending: text('Configuration applies when idle', 'Конфигурация применится после завершения работы'),
      InvalidSource: text('Check config.toml', 'Проверьте config.toml'),
      BindingChanged: text('Connection changed', 'Подключение изменилось'),
      RuntimeUnverified: text('Connection is unverified', 'Подключение не подтверждено'),
    })[configuration];
    const existing = dialog.scope === 'chat' && currentView?.threadId;
    const hint = existing && state.busy ? text('Finish the active turn before changing this connection.',
      'Дождитесь завершения активного хода, прежде чем менять подключение.') : existing && !state.chatId ? text(
      'The original connection is unknown. This chat is read-only until you choose a connection and confirm attachment.',
      'Исходное подключение неизвестно. Чат доступен только для чтения, пока вы не выберете подключение и не подтвердите присоединение.') : '';
    setLabel(dialog.status, dialog.defaultsError || (dialog.defaultsRequestId ? text('Loading settings…', 'Загрузка настроек…') :
      state.message) || (state.total === 0 ? text(
      'Enable a connection in Control Center to start new work.',
      'Включите подключение в Control Center, чтобы начать новую задачу.') : hint || statusText || ''));
    if (!dialog.list) return;
    const selected = dialog.scope === 'global' ? state.defaultId : state.chatId;
    const filter = dialog.filter.value.trim().toLocaleLowerCase();
    const signature = JSON.stringify([state.profiles, selected, filter]);
    if (dialog.rendered !== signature) {
      const selectedChanged = dialog.selected !== selected;
      const current = selectedChanged ? selected : dialog.list.value || selected;
      const matching = state.profiles.filter(profile => profile.label.toLocaleLowerCase().includes(filter));
      const groups = [false, true].flatMap(api => {
        const profiles = matching.filter(profile => profile.api === api);
        if (!profiles.length) return [];
        const group = document.createElement('optgroup');
        group.label = api ? text('API providers', 'API-провайдеры') : text('ChatGPT accounts', 'Аккаунты ChatGPT');
        for (const profile of profiles) {
          const option = document.createElement('option');
          option.value = profile.id;
          option.textContent = (selected === profile.id ? '✓ ' : '') + profile.label +
            (profile.available ? '' : text(' · unavailable', ' · недоступно'));
          option.disabled = !profile.available;
          group.append(option);
        }
        return [group];
      });
      dialog.list.replaceChildren(...groups);
      dialog.list.value = current || '';
      dialog.selected = selected;
      dialog.rendered = signature;
    }
    dialog.previous.hidden = state.page === 0;
    dialog.next.hidden = !state.more;
    const choice = dialog.list.selectedOptions[0];
    dialog.apply.disabled = !choice || choice.disabled || (dialog.scope !== 'global' && state.busy);
    setLabel(dialog.apply, existing ? (state.chatId ? text('Continue', 'Продолжить')
      : text('Attach chat…', 'Подключить чат…')) : text('Select', 'Выбрать'));
    const actionable = profileActionScope(dialog.scope) !== null;
    dialog.files.disabled = !actionable;
    dialog.defaults.disabled = !actionable || !!dialog.defaultsRequestId;
    dialog.followDefault.hidden = dialog.scope !== 'chat' || !currentView || !!currentView.threadId || !draftPin;
  }

  function mount() {
    schedule = 0;
    if (disposed || !state || !isWorkPage()) return;
    const profile = readFooter();
    const view = readComposer();
    if (currentView?.key !== view?.key || currentView?.threadId !== view?.threadId) {
      if (action?.kind === 'replace') action = null;
      currentView = view;
      if (draftPin?.key !== view?.key || view?.threadId) draftPin = null;
      if (dialog?.scope === 'chat' || dialog?.scope === 'consent') closeDialog();
      if (dialog?.scope === 'defaults' && dialog.defaultsScope === 'chat') closeDialog();
    } else currentView = view;
    refreshComposerQueries();

    const hasProfileAnchor = !!profile?.parentElement;
    // Keep the default connection and its actions for future use. The host currently exposes only chat switching.
    if (hasProfileAnchor && state.showGlobalConnectionPicker === true) {
      footer ??= makeButton('', button => showDialog('global', button));
      footer.setAttribute(marker, 'global');
      footer.setAttribute('aria-haspopup', 'dialog');
      const label = text('Default', 'По умолчанию') + ': ' + (state.defaultLabel || text('Choose connection', 'Выбрать подключение'));
      setLabel(footer, label);
      footer.title = label;

      // The native profile button already fills the footer row. Keep it intact and give the
      // selector its own line; the rule applies only while the owned button is mounted there.
      if (!footerLayout) {
        footerLayout = document.createElement('style');
        footerLayout.textContent = `
          :has(> button[${marker}="global"]) { flex-wrap: wrap; }
          button[${marker}="global"] {
            flex: 0 0 100%; min-inline-size: 0; max-inline-size: 100%; box-sizing: border-box;
            text-align: start; white-space: nowrap; overflow: hidden; text-overflow: ellipsis;
          }`;
        document.head.appendChild(footerLayout);
      }
      if (footer.parentElement !== profile.parentElement || footer.nextElementSibling !== profile)
        profile.before(footer);

      const controls = profile.getAttribute('aria-controls');
      const nativeMenu = controls && document.getElementById(controls);
      if (nativeMenu?.matches('[role=menu][data-radix-menu-content]') && visible(nativeMenu)) {
        menuRow ??= makeButton('', button => showDialog('global', button));
        menuRow.setAttribute(marker, 'menu');
        setLabel(menuRow, footer.textContent);
        move(menuRow, nativeMenu);
      } else menuRow?.remove();
    } else {
      footer?.remove();
      menuRow?.remove();
      footerLayout?.remove();
      footerLayout = null;
      if (dialog?.scope === 'global' || dialog?.scope === 'defaults' && dialog.defaultsScope === 'global')
        closeDialog(false);
    }
    const usageViewMatches = (view?.key ?? null) === (state.viewKey ?? null) &&
      (view?.threadId ?? null) === (state.threadId ?? null);
    publishUsageScope(!awaitingDefault && hasProfileAnchor && usageViewMatches ? state.usageScope : null);

    if (view) {
      if (!composer) {
        composer = makeButton('', button => showDialog('chat', button));
        composer.setAttribute(marker, 'chat');
      }
      const relevant = view.key === state.viewKey && view.threadId === state.threadId;
      composer.setAttribute('aria-haspopup', 'dialog');
      setLabel(composer, text('Chat', 'Чат') + ': ' + (relevant && view.threadId && !state.chatId
        ? text('Attach connection', 'Подключить чат') : relevant && state.chatLabel
        ? state.chatLabel : text('Choose connection', 'Выбрать подключение')));
      composer.disabled = !relevant || !!view.draftId && !(draftManager && draftManager.forHost === managedForHost);
      move(composer, view.bar);
    } else composer?.remove();
    renderDialog();
  }

  const observer = new MutationObserver(() => {
    if (!schedule) schedule = requestAnimationFrame(mount);
  });
  observer.observe(document.documentElement, { childList: true, subtree: true, attributes: true,
    attributeFilter: ['aria-controls', 'data-state'] });

  function clear() {
    publishUsageScope(null);
    closeDialog(false);
    footer?.remove();
    composer?.remove();
    menuRow?.remove();
    state = null;
    action = null;
    awaitingDefault = false;
    blockedDraft = null;
    draftStarts.clear();
    if (draftManager && draftManager.forHost === managedForHost) draftManager.forHost = originalForHost;
    draftManager = originalForHost = managedForHost = null;
    composerQueries = composerCacheView = null;
  }

  return {
    consume() {
      if (disposed || !isWorkPage()) return null;
      mount();
      const request = action;
      action = null;
      return { context: currentView ? { key: currentView.key, threadId: currentView.threadId, draftId: currentView.draftId } : null,
        request, anchored: !!readFooter()?.parentElement, composer: !!composer?.isConnected,
        connected: typeof window.electronBridge?.sendMessageFromView === 'function' };
    },
    update(next) {
      if (disposed || !next || !Array.isArray(next.profiles) || next.profiles.length > 40) return;
      if (state && state.nonce !== next.nonce) {
        closeDialog(false);
        action = null;
        blockedDraft = null;
        draftStarts.clear();
      }
      // The host reads the action and responds in order on this renderer connection.
      if (!action) awaitingDefault = false;
      state = next;
      const grant = next.draftStart;
      if (guid.test(grant?.draftId) && next.viewKey === 'draft-' + grant.draftId && /^[0-9a-f]{32}$/.test(grant.ticket)) {
        if (blockedDraft === grant.draftId && !action) blockedDraft = null;
        if (draftStarts.get(grant.draftId)?.ticket !== grant.ticket) {
          if (draftStarts.size >= 16 && !draftStarts.has(grant.draftId)) draftStarts.delete(draftStarts.keys().next().value);
          draftStarts.set(grant.draftId, { ticket: grant.ticket, used: false, followsDefault: next.draftProfile == null });
        }
      } else if (next.viewKey?.startsWith('draft-')) {
        draftStarts.delete(next.viewKey.slice(6));
        if (blockedDraft === next.viewKey.slice(6) && !action) blockedDraft = null;
      }
      draftPin = next.draftProfile ? { key: next.viewKey, profile: next.draftProfile } : null;
      clearTimeout(disconnectTimer);
      disconnectTimer = setTimeout(clear, 12000);
      mount();
      attachDraftManager();
      const reply = next.defaults;
      if (dialog?.scope === 'defaults') {
        if (reply?.requestId !== dialog.defaultsRequestId) closeDialog(false);
      } else if (reply && dialog?.defaultsRequestId === reply.requestId) {
        if (reply.ticket) showDefaults(reply);
        else {
          dialog.defaultsRequestId = null;
          dialog.defaultsError = reply.error || text('Settings unavailable.', 'Настройки недоступны.');
          renderDialog();
        }
      }
    },
    cleanup() {
      disposed = true;
      clearTimeout(disconnectTimer);
      observer.disconnect();
      if (schedule) cancelAnimationFrame(schedule);
      clear();
      footerLayout?.remove();
    }
  };
})()
