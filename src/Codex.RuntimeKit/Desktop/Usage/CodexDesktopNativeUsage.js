(() => {
  const factory = /* CODEX_NATIVE_USAGE_FACTORY */ null;
  const runtime = /* CODEX_NATIVE_USAGE_RUNTIME */ null;
  const railSelector = "[data-app-navigation-rail]";
  const sidebarSelector = "[data-slate-sidebar-content]";
  const rootAttribute = "data-codex-control-center-api-balance-native";
  const scopeAttribute = "data-ccc-managed-api-usage-scope";
  const scopeChanged = "ccc-managed-api-usage-scope";
  const leaseMilliseconds = 12000;
  let components, initialization, current, surface, lease, managedScope;
  let disposed = false;

  const displayText = (value, maximum) => typeof value === "string" && value.trim().length > 0 &&
    value.length <= maximum && !/[\u0000-\u001f\u007f]/.test(value);
  const safeSegment = (segment) => displayText(segment?.tooltip, 192) &&
    (segment.fill === null || Number.isFinite(segment.fill) && segment.fill >= 0 && segment.fill <= 100);
  const safeRows = (rows, maximum) => Array.isArray(rows) && rows.length <= maximum && rows.every((row) =>
    displayText(row?.label, 192) && (row.value === "" || displayText(row.value, 192)));
  const safeSections = (sections) => Array.isArray(sections) && sections.length <= 6 && sections.every((section) =>
    displayText(section?.title, 120) && (section.note == null || displayText(section.note, 240)) &&
    safeRows(section.rows, 24) && (section.activity == null || Array.isArray(section.activity) &&
      section.activity.length <= 31 && section.activity.every(point => displayText(point?.label, 48) &&
        displayText(point.value, 64) && Number.isFinite(point.percent) && point.percent >= 0 && point.percent <= 100)));
  const safeAnalytics = (report) => displayText(report?.title, 96) && displayText(report.scope, 192) &&
    displayText(report.status, 192) && displayText(report.openLabel, 96) && displayText(report.closeLabel, 96) &&
    displayText(report.periodLabel, 96) && safeSections(report.summary) && Array.isArray(report.periods) &&
    report.periods.length > 0 && report.periods.length <= 4 && report.periods.every(period =>
      displayText(period?.label, 64) && safeSections(period.sections));
  const safePayload = (value) => displayText(value?.compact, 192) && displayText(value.title, 96) &&
    safeSegment(value.primary) && safeSegment(value.secondary) && safeRows(value.rows, 16);

  const removeSurface = () => {
    const previous = surface;
    surface = undefined;
    try {
      previous?.root.unmount();
    } finally {
      previous?.container.remove();
    }
  };

  const clear = () => {
    clearTimeout(lease);
    current = managedScope = undefined;
    removeSurface();
  };

  const ownsScope = (scope) => typeof scope === "string" && /^[0-9a-f]{64}$/.test(scope) &&
    document.documentElement.getAttribute(scopeAttribute) === scope;
  const clearChangedScope = () => {
    if (managedScope !== undefined && !ownsScope(managedScope)) clear();
  };
  window.addEventListener(scopeChanged, clearChangedScope);

  const isVisible = (element) => {
    const rect = element.getBoundingClientRect();
    const style = getComputedStyle(element);
    return rect.width > 0 && rect.height > 0 && style.visibility !== "hidden" && style.display !== "none";
  };

  const hostFiber = (element) => {
    const keys = Object.getOwnPropertyNames(element).filter((key) => key.startsWith("__reactFiber$"));
    return keys.length === 1 ? element[keys[0]] : null;
  };

  const isProfileButton = (button) => {
    let node = hostFiber(button);
    for (let depth = 0; node && depth < 32; depth++, node = node.return) {
      if (typeof node.type !== "function") continue;
      const source = Function.prototype.toString.call(node.type);
      if (source.includes("codex.profileFooter.openProfileMenu") && source.includes("codex.profileFooter.openSettings")) return true;
    }
    return false;
  };

  const findProfileAnchor = () => {
    for (const selector of [railSelector, sidebarSelector]) {
      const sidebars = [...document.querySelectorAll(selector)].filter(isVisible);
      if (sidebars.length !== 1) continue;
      const sidebar = sidebars[0];
      const buttons = sidebar.querySelectorAll("button[aria-label]");
      if (buttons.length > 256) continue;
      const profiles = [...buttons].filter((button) => isVisible(button) && isProfileButton(button));
      if (profiles.length !== 1) continue;

      // The rail stacks the native controls above the final profile slot.
      // The wider sidebar uses a single profile row in its vertical footer.
      const button = profiles[0];
      const slot = button.closest(".sidebar-item")?.parentElement;
      const row = slot?.parentElement;
      if (row && sidebar.contains(row)) {
        const vertical = getComputedStyle(row).flexDirection === "column";
        const anchor = vertical ? slot : row.parentElement;
        if (anchor?.parentElement && sidebar.contains(anchor) && anchor !== sidebar &&
            getComputedStyle(anchor.parentElement).flexDirection === "column") return { anchor, button, vertical };
      }

      for (let anchor = button; anchor.parentElement && anchor.parentElement !== sidebar; anchor = anchor.parentElement) {
        const style = getComputedStyle(anchor.parentElement);
        if (style.display.endsWith("flex") && style.flexDirection === "column") return { anchor, button, vertical: true };
      }
    }
    // Work uses a profile footer outside the Codex navigation rail.
    const workEditors = [...document.querySelectorAll("main [data-codex-composer]")].filter(isVisible);
    if (workEditors.length !== 1) return null;
    const profileButtons = [...document.querySelectorAll("button[aria-label][data-state]")]
      .filter(button => isVisible(button) && !button.closest("main") && isProfileButton(button));
    if (profileButtons.length !== 1) return null;
    const button = profileButtons[0];
    for (let anchor = button; anchor.parentElement && !anchor.parentElement.contains(workEditors[0]); anchor = anchor.parentElement) {
      const style = getComputedStyle(anchor.parentElement);
      if (style.display.endsWith("flex") && style.flexDirection === "column")
        return { anchor, button, vertical: true };
    }
    return null;
  };

  const withNativeContext = (anchor, child) => {
    const { Scopes, React } = components;
    const intlContext = window.__REACT_INTL_CONTEXT__;
    const values = new Map();
    let intl;
    // Keep the closest value for each context from the verified footer ancestry.
    let node = hostFiber(anchor);
    for (let depth = 0; node && depth < 256; depth++, node = node.return) {
      const context = node.type;
      if (context?.$$typeof !== Symbol.for("react.context")) continue;
      const value = node.memoizedProps?.value;
      if (value instanceof Map && !values.has(context)) values.set(context, value);
      if (!intl && context === intlContext && value) intl = { context, value };
    }

    const providers = new Set();
    for (const [context, value] of values)
      if (Scopes.some(scope => typeof scope?.id === "symbol" && scope.__scopeBrand === context.displayName && value.has(scope.id)))
        providers.add(context);
    if (!providers.size) return null;

    // Native subscriptions resolve their instance through a separate scope registry.
    // Bridge the registry only when it points to a verified scope provider.
    const registry = [...values].find(([, value]) =>
      Scopes.some(scope => typeof scope?.id === "symbol" && providers.has(value.get(scope.id))));
    if (registry) {
      for (const context of registry[1].values())
        if (values.has(context)) providers.add(context);
      providers.add(registry[0]);
    }

    if (intl) child = React.createElement(intl.context, { value: intl.value }, child);
    for (const context of providers) child = React.createElement(context, { value: values.get(context) }, child);
    return child;
  };

  const AnalyticsDetails = ({ report, period, setPeriod }) => {
    const { React, Menu, Row } = components;
    const { createElement: h } = React;
    const sections = [...report.summary, ...report.periods[period].sections];
    return h("div", { "data-ccc-api-activity": "", style: { maxHeight: "55vh", overflowY: "auto" } },
      h(Menu.Section, {}, [
        Row({ label: report.scope, value: { text: "" } }, "scope"),
        Row({ label: report.status, value: { text: "" } }, "status"),
        h("label", { key: "period", className: "flex items-center justify-between gap-2 px-row-x py-1 text-sm" },
          report.periodLabel,
          h("select", { value: String(period), className: "rounded-md bg-token-bg-secondary px-2 py-1 focus-visible:outline",
            onChange: event => setPeriod(Number(event.currentTarget.value)) },
          ...report.periods.map((option, index) => h("option", { value: String(index), key: option.label }, option.label)))),
      ]),
      ...sections.map((section, index) => h(Menu.Section, { key: index }, [
        h(Menu.Title, { key: "title", wrap: true }, section.title),
        ...(section.note ? [h("div", { key: "note", className: "px-row-x pb-1 text-xs text-token-text-secondary" }, section.note)] : []),
        ...section.rows.map(({ label, value }, row) => Row({ label, value: { text: value } }, row)),
        ...(section.activity?.length ? [h("ul", { key: "activity", className: "list-none space-y-0.5 px-row-x pb-2 text-xs" },
          ...section.activity.map(point => h("li", { key: point.label, className: "grid items-center gap-2", style: { gridTemplateColumns: "4.5rem 1fr auto" } },
            h("span", null, point.label),
            h("progress", { "aria-hidden": true, max: 100, value: point.percent, className: "h-1 w-full accent-current" }),
            h("span", { className: "tabular-nums" }, point.value))))] : []),
      ])));
  };

  const ProviderUsage = ({ payload, container, profile }) => {
    const { React, Indicator, Glyph, Popup, PopupOptions, Menu, Row, Trigger, Tooltip, UsageLabels } = components;
    const { createElement: h } = React;
    const [open, setOpen] = React.useState(false);
    const [expanded, setExpanded] = React.useState(false);
    const [selectedPeriod, setPeriod] = React.useState(1);
    const report = safeAnalytics(payload.analytics) ? payload.analytics : null;
    React.useLayoutEffect(() => {
      const buttons = [...container.querySelectorAll("button[aria-label]")]
        .filter((button) => button.getAttribute("aria-label") === payload.compact && isVisible(button));
      const button = buttons.length === 1 ? buttons[0] : null;
      const aboveProfile = container.nextElementSibling === profile.anchor && button &&
        [...button.children].some(isVisible) && button.getBoundingClientRect().bottom <= profile.button.getBoundingClientRect().top + 1;
      container.toggleAttribute(rootAttribute, !!aboveProfile);
      container.inert = !aboveProfile;
      container.style.opacity = aboveProfile ? "" : "0";
    }, [container, profile, payload.compact]);

    const indicator = h(Indicator, {
      primary: payload.primary.fill ?? 0,
      secondary: payload.secondary.fill ?? 0,
      interactive: !open,
      children: Glyph ? h(Glyph, { kind: "included" }) : null,
    });
    const trigger = h(Trigger, { "aria-label": payload.compact, children: indicator });
    const rows = payload.rows.map(({ label, value }, index) => Row({ label, value: { text: value } }, index));
    return h(UsageLabels.Provider, { value: payload }, h(Tooltip.Provider, { delayDuration: 350, skipDelayDuration: 0 }, h(Popup, {
      ...PopupOptions,
      open,
      onOpenChange: value => { setOpen(value); if (!value) setExpanded(false); },
      triggerButton: trigger,
    },
    h(Menu.Title, { wrap: true }, expanded && report ? report.title : payload.title),
    h(Menu.Separator),
    expanded && report
      ? h(AnalyticsDetails, { report, period: Math.min(selectedPeriod, report.periods.length - 1), setPeriod })
      : h(Menu.Section, {}, rows),
    report ? h(Menu.Section, {}, h("button", {
      type: "button", "aria-expanded": expanded,
      className: "w-full rounded-md px-row-x py-1 text-start text-sm hover:bg-token-bg-tertiary focus-visible:outline",
      onClick: event => { event.stopPropagation(); setExpanded(!expanded); },
    }, expanded ? report.closeLabel : report.openLabel)) : null)));
  };

  const render = () => {
    clearChangedScope();
    const isWorkPage = location.href === "app://-/index.html" || location.href === "app://-/index.html?restoreLastRoute=1";
    if (disposed || !components || !current || !isWorkPage) return;
    const profile = findProfileAnchor();
    if (!profile || document.querySelector("[data-ambient-usage-label]")) {
      removeSurface();
      return;
    }

    if (surface?.anchor !== profile.anchor || !surface.container.isConnected) {
      removeSurface();
      const container = document.createElement("div");
      container.style.display = "inline-flex";
      container.style.opacity = "0";
      container.inert = true;
      if (!profile.vertical) container.className = "self-start px-row-x";
      container.style.setProperty("-webkit-app-region", "no-drag");
      profile.anchor.before(container);
      const root = components.createRoot(container, {
        onUncaughtError: () => queueMicrotask(() => {
          if (surface?.container === container) clear();
        }),
      });
      surface = { anchor: profile.anchor, container, root };
    } else if (surface.container.nextElementSibling !== profile.anchor) {
      profile.anchor.before(surface.container);
    }

    const { container, root } = surface;
    const view = withNativeContext(profile.button, components.React.createElement(ProviderUsage, { payload: current, container, profile }));
    if (view) root.render(view);
    else removeSurface();
  };

  const loadComponents = async () => {
    const url = new URL(runtime.entry, location.href);
    const scripts = [...document.scripts].filter((script) =>
      script.type === "module" && script.src === url.href);
    if (scripts.length !== 1 || typeof factory !== "function") return;

    const { __webpack_require__: require } = await import(url.href);
    if (typeof require !== "function" || typeof require.e !== "function") return;
    await Promise.all(runtime.chunks.map((chunk) => require.e(chunk)));
    if (disposed || typeof require(runtime.usage).AmbientUsageRailMenu !== "function") return;

    const usage = {};
    const labels = {};
    factory({ exports: usage }, usage, require, labels);
    const { React, Menu, Tooltip, Scopes } = usage;
    const { createRoot } = require(runtime.dom);
    if (typeof usage.Indicator !== "function" || typeof usage.Row !== "function" ||
        typeof usage.Popup !== "function" || typeof createRoot !== "function" ||
        typeof React?.createContext !== "function" || typeof React.useContext !== "function" ||
        !usage.Trigger || !Tooltip?.Provider || !Menu?.Title || !Menu.Separator || !Menu.Section || !Array.isArray(Scopes)) return;

    // The native component can memoize its tooltip element by the fill percentage.
    // Context updates the label even when the key's amount changes at the same fill.
    const UsageLabels = React.createContext(null);
    const Label = ({ segment }) => React.useContext(UsageLabels)?.[segment]?.tooltip ?? null;
    labels.primary = React.createElement(Label, { segment: "primary" });
    labels.secondary = React.createElement(Label, { segment: "secondary" });
    components = { ...usage, createRoot, UsageLabels };
    render();
  };

  return {
    update(input) {
      const scope = input?.managedScope;
      if (scope !== undefined && !ownsScope(scope)) return;
      const payload = scope === undefined ? input : input.presentation;
      if (disposed || !safePayload(payload)) {
        clear();
        return;
      }

      managedScope = scope;
      current = payload;
      clearTimeout(lease);
      lease = setTimeout(clear, leaseMilliseconds);
      if (components) render();
      else initialization ||= loadComponents().catch(removeSurface).finally(() => { initialization = null; });
    },
    cleanup() {
      disposed = true;
      window.removeEventListener(scopeChanged, clearChangedScope);
      clear();
    },
  };
})()
