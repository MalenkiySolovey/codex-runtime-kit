(() => {
  const marker = 'data-ccc-open-profile-folder';
  const selector = '[data-app-shell-header-toolbar]';
  let button;
  let scheduled = false;
  let active = true;
  const visible = element => {
    const box = element.getBoundingClientRect();
    return box.width > 0 && box.height > 0 && getComputedStyle(element).visibility !== 'hidden';
  };
  const mount = () => {
    scheduled = false;
    if (!active) return;
    const anchors = [...document.querySelectorAll(selector)].filter(visible);
    if (anchors.length !== 1) {
      button?.remove();
      return;
    }
    if (!button) {
      const russian = document.documentElement.lang.toLowerCase().startsWith('ru');
      button = document.createElement('button');
      button.type = 'button';
      button.setAttribute(marker, '');
      button.textContent = russian ? 'Папка профиля' : 'Profile folder';
      button.title = russian ? 'Открыть папку конфигурации профиля' : 'Open profile configuration folder';
      button.setAttribute('aria-label', button.title);
      button.addEventListener('click', () => {
        button.setAttribute('data-open-request', '1');
      });
    }
    if (button.parentElement !== anchors[0]) anchors[0].append(button);
  };
  const observer = new MutationObserver(() => {
    if (!scheduled) {
      scheduled = true;
      requestAnimationFrame(mount);
    }
  });
  observer.observe(document.documentElement, { childList: true, subtree: true });
  mount();
  return {
    cleanup() {
      active = false;
      observer.disconnect();
      button?.remove();
    },
  };
})()
