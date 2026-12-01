(() => {
  const marker = 'data-ccc-managed-profiles';
  const dialogMarker = 'data-ccc-managed-profile-dialog';
  const guid = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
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

  let state, action, dialog, footer, composer, menuRow, disconnectTimer;
  let schedule = 0;
  let disposed = false;
  let draftPin = null;
  let currentView;
  let shownDefaults;
  const editorKeys = new WeakMap();
  let nextEditorKey = 0;

  function readComposer() {
    const editor = one('main [data-codex-composer][contenteditable=true]');
    if (!editor) return null;
    const bar = editor.closest('[data-composer-footer-responsive]');
    if (!bar || !one('[data-selected-reasoning-effort]', bar)) return null;

    // The Work window uses a memory router. The same location provider supplies the native
    // editor and its thread route even though the window URL remains app://-/index.html.
    let local = false, draft = null;
    const conversations = [];
    for (let node = fiber(editor), depth = 0; node && depth < 160; node = node.return, depth++) {
      const props = node.memoizedProps;
      if (props?.executionTargetHostId === 'local') local = true;
      if (typeof props?.browserConversationId === 'string' && /^[a-z0-9_-]{1,41}$/i.test(props.browserConversationId))
        draft ??= props.browserConversationId;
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
        return { bar, key: location.key, threadId: id?.toLowerCase() || null };
    }
    // Work's local editor can sit outside the router. Its native composer providers carry
    // a matching conversation ID (or an explicit null for a draft) under the local host.
    if (local && conversations.length >= 2 && conversations.every(id => id === conversations[0])) {
      const threadId = conversations[0];
      if (threadId) return { bar, key: threadId, threadId };
      if (!editorKeys.has(editor)) editorKeys.set(editor, 'draft-' + ++nextEditorKey);
      return { bar, key: draft ? 'draft-' + draft : editorKeys.get(editor), threadId: null };
    }
    return null;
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
    if (!state?.nonce || action) return false;
    action = { kind, nonce: state.nonce, revision: state.revision, page: state.page, ...fields };
    return true;
  }

  function closeDialog() {
    if (!dialog) return;
    const opener = dialog.opener;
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
    const label = document.createElement('h2');
    label.textContent = node.getAttribute('aria-label');
    label.className = 'mb-2 text-sm font-semibold';
    const status = document.createElement('p');
    status.setAttribute('role', 'status');
    status.className = 'my-2 text-xs';
    const list = document.createElement('select');
    list.size = 7;
    list.setAttribute('aria-label', text('Available connections', 'Доступные подключения'));
    list.className = 'block w-full rounded border p-1';
    list.addEventListener('dblclick', () => apply.click());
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
      if (scope === 'global') submit('files', { scope });
      else if (currentView) submit('files', { scope, viewKey: currentView.key, threadId: currentView.threadId });
    });
    const defaults = makeButton(text('Save profile defaults…', 'Сохранить настройки профиля…'), () => {
      if (scope === 'global') submit('defaults', { scope });
      else if (currentView) submit('defaults', { scope, viewKey: currentView.key, threadId: currentView.threadId });
    });
    const followDefault = makeButton(text('Follow default', 'Как по умолчанию'), () => {
      if (scope === 'chat' && currentView && !currentView.threadId)
        submit('draft', { profile: null, viewKey: currentView.key });
    });
    const close = makeButton(text('Close', 'Закрыть'), closeDialog);
    nav.append(apply, files, defaults, followDefault, close);
    const pages = document.createElement('div');
    pages.className = 'flex gap-2';
    pages.append(previous, next);
    node.append(label, status, list, pages, nav);
    document.body.appendChild(node);
    dialog = { node, opener, scope, status, list, previous, next, apply, files, defaults, followDefault, rendered: null };
    renderDialog();
    node.showModal();
    list.focus();
  }

  function showDefaults(settings) {
    const opener = dialog?.opener;
    closeDialog();
    const node = document.createElement('dialog');
    node.setAttribute(dialogMarker, 'defaults');
    node.style.background = 'Canvas';
    node.style.color = 'CanvasText';
    node.className = 'fixed m-auto w-[440px] max-w-[90vw] rounded-xl border p-4 shadow-xl';
    const title = document.createElement('h2');
    title.textContent = text('Defaults for ', 'Настройки профиля ') + settings.label;
    title.className = 'mb-2 text-sm font-semibold';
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
    const close = makeButton(text('Close', 'Закрыть'), () => {
      submit('close-defaults');
      closeDialog();
    });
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
    dialog = { node, opener, scope: 'defaults', status };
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
    closeDialog();
    const node = document.createElement('dialog');
    node.setAttribute(dialogMarker, 'consent');
    node.style.background = 'Canvas';
    node.style.color = 'CanvasText';
    node.className = 'fixed m-auto max-w-[460px] rounded-xl border p-4 shadow-xl';
    const notice = document.createElement('p');
    notice.textContent = text(
      'Change this chat’s connection and allow the selected provider to receive its conversation context on future requests?',
      'Сменить подключение чата и разрешить новому провайдеру получать его контекст при последующих запросах?');
    const name = document.createElement('strong');
    name.textContent = label;
    const status = document.createElement('p');
    status.setAttribute('role', 'status');
    const confirm = makeButton(text('Change connection', 'Сменить подключение'), () =>
      submit('replace', { profile, viewKey: view.key, threadId: view.threadId }));
    const cancel = makeButton(text('Cancel', 'Отмена'), closeDialog);
    node.addEventListener('close', () => { if (dialog?.node === node) closeDialog(); }, { once: true });
    node.append(notice, name, status, cancel, confirm);
    document.body.appendChild(node);
    dialog = { node, opener, scope: 'consent', status };
    node.showModal();
    cancel.focus();
  }

  function renderDialog() {
    if (!dialog || !state) return;
    if (dialog.scope === 'defaults') return;
    const configuration = dialog.scope === 'global' ? state.defaultConfiguration : state.chatConfiguration;
    const statusText = ({
      Current: text('Configuration verified', 'Конфигурация проверена'),
      Pending: text('Configuration applies when idle', 'Конфигурация применится после завершения работы'),
      InvalidSource: text('Check config.toml', 'Проверьте config.toml'),
      BindingChanged: text('Connection changed', 'Подключение изменилось'),
      RuntimeUnverified: text('Connection is unverified', 'Подключение не подтверждено'),
    })[configuration];
    setLabel(dialog.status, state.message || (state.total === 0 ? text(
      'Enable a connection in Control Center to start new work.',
      'Включите подключение в Control Center, чтобы начать новую задачу.') : statusText || ''));
    if (!dialog.list) return;
    const selected = dialog.scope === 'global' ? state.defaultId : state.chatId;
    const signature = JSON.stringify([state.profiles, selected]);
    if (dialog.rendered !== signature) {
      const current = dialog.list.value || selected;
      const options = state.profiles.map(profile => {
        const option = document.createElement('option');
        option.value = profile.id;
        const availability = profile.available ? '' : text(' · unavailable', ' · недоступно');
        option.textContent = profile.label + (profile.api ? ' · API' : ' · ChatGPT') + availability;
        option.disabled = !profile.available;
        return option;
      });
      dialog.list.replaceChildren(...options);
      if (current) dialog.list.value = current;
      dialog.rendered = signature;
    }
    dialog.previous.hidden = state.page === 0;
    dialog.next.hidden = !state.more;
    dialog.apply.disabled = state.total === 0 || (dialog.scope !== 'global' && state.busy);
    dialog.files.disabled = !selected;
    dialog.defaults.disabled = !selected;
    dialog.followDefault.hidden = dialog.scope !== 'chat' || !currentView || !!currentView.threadId || !draftPin;
  }

  function mount() {
    schedule = 0;
    if (disposed || !state || location.href !== 'app://-/index.html') return;
    const profile = readFooter();
    const view = readComposer();
    if (currentView?.key !== view?.key || currentView?.threadId !== view?.threadId) {
      currentView = view;
      if (draftPin?.key !== view?.key || view?.threadId) draftPin = null;
      if (dialog?.scope === 'chat' || dialog?.scope === 'consent') closeDialog();
      if (dialog?.scope === 'defaults') closeDialog();
    } else currentView = view;

    if (profile?.parentElement) {
      footer ??= makeButton('', button => showDialog('global', button));
      footer.setAttribute(marker, 'global');
      setLabel(footer, text('Default', 'По умолчанию') + ': ' + (state.defaultLabel || text('Choose connection', 'Выбрать подключение')));
      if (footer.parentElement !== profile.parentElement || footer.previousElementSibling !== profile)
        profile.after(footer);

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
    }

    if (view) {
      if (!composer) {
        composer = makeButton('', button => showDialog('chat', button));
        composer.setAttribute(marker, 'chat');
      }
      const relevant = view.key === state.viewKey && view.threadId === state.threadId;
      setLabel(composer, text('Chat', 'Чат') + ': ' + (relevant && state.chatLabel
        ? state.chatLabel : text('Choose connection', 'Выбрать подключение')));
      composer.disabled = !relevant;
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
    closeDialog();
    footer?.remove();
    composer?.remove();
    menuRow?.remove();
    state = null;
    action = null;
  }

  return {
    consume() {
      if (disposed || location.href !== 'app://-/index.html') return null;
      mount();
      const request = action;
      action = null;
      return { context: currentView ? { key: currentView.key, threadId: currentView.threadId } : null,
        request, anchored: !!footer?.isConnected, composer: !!composer?.isConnected,
        connected: typeof window.electronBridge?.sendMessageFromView === 'function' };
    },
    update(next) {
      if (disposed || !next || !Array.isArray(next.profiles) || next.profiles.length > 40) return;
      state = next;
      draftPin = next.draftProfile ? { key: next.viewKey, profile: next.draftProfile } : null;
      clearTimeout(disconnectTimer);
      disconnectTimer = setTimeout(clear, 12000);
      mount();
      if (next.defaults && next.defaults.ticket !== shownDefaults) {
        shownDefaults = next.defaults.ticket;
        showDefaults(next.defaults);
      } else if (!next.defaults && dialog?.scope === 'defaults') closeDialog();
    },
    cleanup() {
      disposed = true;
      clearTimeout(disconnectTimer);
      observer.disconnect();
      if (schedule) cancelAnimationFrame(schedule);
      clear();
    }
  };
})()
