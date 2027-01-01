import assert from "node:assert/strict";
import vm from "node:vm";
import test from "node:test";

import { APP_JS, STYLES } from "./render.mjs";

test("renderer follows Primer and canvas theme tokens with system color-scheme fallbacks", () => {
  assert.match(STYLES, /--bg: var\(--bgColor-default, var\(--background-color-default, var\(--fallback-bg\)\)\)/);
  assert.match(STYLES, /--fg: var\(--fgColor-default, var\(--text-color-default, var\(--fallback-fg\)\)\)/);
  assert.match(STYLES, /--muted: var\(--fgColor-muted, var\(--text-color-muted, var\(--fallback-muted\)\)\)/);
  assert.match(STYLES, /--border: var\(--borderColor-default, var\(--border-color-default, var\(--fallback-border\)\)\)/);
  assert.match(STYLES, /--focus: var\(--focus-outlineColor, var\(--color-focus-outline, var\(--fallback-focus\)\)\)/);
  assert.match(STYLES, /--white: var\(--fgColor-onEmphasis, var\(--color-white, #ffffff\)\)/);
  assert.match(STYLES, /@media \(prefers-color-scheme: dark\) \{[\s\S]*?--fallback-bg: #0d1117/);
  assert.match(STYLES, /:root\[data-color-mode="light"\] \{[\s\S]*?--fallback-bg: #ffffff/);
  assert.match(STYLES, /:root\[data-color-mode="dark"\] \{[\s\S]*?--fallback-bg: #0d1117/);
  assert.match(STYLES, /--surface: color-mix\(in srgb, var\(--bg\), var\(--fg\) 5%\)/);
  assert.match(STYLES, /data-color-mode="light".*color-scheme: light/);
  assert.match(STYLES, /data-color-mode="dark".*color-scheme: dark/);
  assert.match(STYLES, /color: color-mix\(in srgb, var\(--pill-tone\), var\(--fg\) 25%\)/);
  assert.match(STYLES, /\.ent-badge \{[\s\S]*?color: color-mix\(in srgb, var\(--blue\), var\(--fg\) 25%\)/);
  assert.match(STYLES, /--shadow-floating: var\(--shadow-floating-small,/);
  assert.match(STYLES, /\.cb-menu \{[\s\S]*?box-shadow: var\(--shadow-floating\)/);
  // Deterministic load bar replaced the looping indeterminate one (no glow, no paintfill).
  assert.match(STYLES, /\.loadbar \{[\s\S]*?transition: width/);
  assert.doesNotMatch(STYLES, /animation: paintfill/);
  assert.doesNotMatch(STYLES, /box-shadow: 0 0 8px/);
  assert.doesNotMatch(STYLES, /var\(--n-/);
  assert.match(STYLES, /\.refresh-pref\.active \{/);
  assert.match(STYLES, /\.update-ready\[hidden\] \{ display: none; \}/);
  assert.match(STYLES, /\.live-tooltip::after \{[\s\S]*?content: attr\(data-tooltip\)/);
  assert.match(STYLES, /\.live-tooltip:hover::after, \.live-tooltip:focus-visible::after/);
});

test("render keeps the current dashboard visible and surfaces later load errors", () => {
  const { app, api } = createRendererHarness();

  api.setState({
    authenticated: true,
    accounts: [],
    activeAccounts: [],
    notifications: [],
  });
  api.setView("accounts");
  api.setLoadError("GitHub API 500 unavailable");
  api.render();

  assert.match(app.innerHTML, /GitHub API 500 unavailable/);
  assert.match(app.innerHTML, /GitHub accounts/);
});

test("layout selector saves rows without rebuilding cards and can switch back to grid", async () => {
  const requests = [];
  const select = {
    value: "grid", disabled: false, listeners: {},
    addEventListener(event, handler) { this.listeners[event] = handler; },
  };
  const { app, api } = createRendererHarness({
    elements: { "layout-select": select },
    fetch: async (path, options) => {
      if (String(path) !== "api/layout") return new Promise(() => {});
      requests.push({ path: String(path), body: JSON.parse(options.body) });
      return jsonResponse({ prefs: { ...rendererPrefs(), layout: requests.at(-1).body.layout, layoutRevision: requests.length } });
    },
  });
  api.setState(reviewDashboard(12));
  api.setPrefs(rendererPrefs());
  api.render();
  const cards = app.innerHTML;
  assert.match(cards, /aria-label="Dashboard layout"/);
  assert.equal(app.classList.contains("rows-view"), false);
  select.value = "rows";
  await select.listeners.change();
  assert.equal(app.classList.contains("rows-view"), true);
  assert.equal(select.value, "rows");
  assert.equal(select.disabled, false);
  assert.equal(app.innerHTML, cards, "switching layout preserves card nodes and action state");
  select.value = "grid";
  await select.listeners.change();
  assert.equal(app.classList.contains("rows-view"), false);
  assert.deepEqual(requests, [
    { path: "api/layout", body: { layout: "rows" } },
    { path: "api/layout", body: { layout: "grid" } },
  ]);
});

test("layout selection waits for preferences to load", async () => {
  const requests = [];
  const { app, api } = createRendererHarness({
    fetch: (path) => {
      requests.push(String(path));
      return new Promise(() => {});
    },
  });
  assert.match(app.innerHTML, /id="layout-select" aria-label="Dashboard layout" disabled/);
  await api.setLayout("rows");
  assert.deepEqual(requests, ["api/state"]);
  assert.equal(api.getPrefs(), null);
});

test("saved and pushed layouts apply in every mode without replacing the current view", () => {
  const { app, api } = createRendererHarness();
  for (const mode of ["review", "issues", "ship", "health"]) {
    const dashboard = mode === "health" ? healthDashboard([], emptyHealthCounts(), true)
      : { ...reviewDashboard(12), mode, lanes: [] };
    api.setState(dashboard);
    api.setPrefs({ ...rendererPrefs(), layout: "rows" });
    api.render();
    assert.equal(app.classList.contains("rows-view"), true);
    assert.match(app.innerHTML, /value="rows" selected/);
    const markup = app.innerHTML;
    api.onPreferences({ ...rendererPrefs(), layout: "grid" });
    assert.equal(app.classList.contains("rows-view"), false);
    assert.equal(app.innerHTML, markup);
  }
  api.setView("settings");
  api.render();
  const settings = app.innerHTML;
  api.onPreferences({ ...rendererPrefs(), layout: "rows" });
  assert.equal(app.innerHTML, settings, "shared layout updates must not discard unsaved settings");
});

test("rows preserve the complete grid content, item counts, ordering, limits, and actions in every mode", () => {
  const review = reviewDashboard(25);
  const items = [...review.attention.focus, ...review.attention.focusRemainder];
  for (const [index, item] of items.entries()) {
    item.pr.number = 100 - index;
    item.reason = "Reason for " + item.pr.number;
    item.signals = [{ label: "CI failing", tone: "danger" }];
  }
  review.attention.forMe = items.slice(0, 9);
  review.attention.focusExclusions = items.slice(10, 23);
  review.attention.community = items.slice(20);
  review.attention.buckets = [{ label: "CI failing", tone: "danger", items: items.slice(0, 4) }];
  const issues = {
    ...review, mode: "issues",
    lanes: [{
      id: "assigned", label: "Assigned to you",
      items: items.slice(0, 5).map((item) => ({
        issue: { ...item.pr, linkedPullRequests: [{ ...items[6].pr, state: "OPEN" }] },
        signals: item.signals,
      })),
    }],
  };
  const ship = {
    ...review, mode: "ship",
    lanes: [{ id: "ready", label: "Ready to ship", items: items.slice(5, 12) }],
  };
  const health = healthDashboard(items.slice(0, 3).map((item) => ({
    id: "github:" + item.pr.number, provider: "github", state: "failing",
    name: item.pr.title, repository: "example/repo-" + item.pr.number,
    url: item.pr.url, branch: "main", daysSinceSuccess: 2, failureStreak: 3,
    reasons: [{ summary: item.reason }],
    evidence: [{ label: "Build", detail: "Failed validation", url: item.pr.url }],
  })), { ...emptyHealthCounts(), total: 3, failing: 3 }, true);

  for (const dashboard of [review, issues, ship, health]) {
    const renderLayout = (layout) => {
      const { app, api } = createRendererHarness({ fetch: () => new Promise(() => {}) });
      api.setState(dashboard);
      api.setPrefs({ ...rendererPrefs(), layout });
      api.render();
      // Community and attention buckets start collapsed and defer their cards; expand them so both
      // layouts are compared with every section populated.
      api.collapsedLanes.clear();
      api.render();
      return app.innerHTML.slice(app.innerHTML.indexOf('<div class="viewport">'));
    };
    const grid = renderLayout("grid");
    const rows = renderLayout("rows");
    const count = dashboard.mode === "review" ? 6 + 10 + 10 + 5 + 4
      : dashboard.mode === "issues" ? 5 : dashboard.mode === "ship" ? 7 : 3;
    // The Health overview lists each watched repository as a block of lane rows.
    const cardPattern = dashboard.mode === "health" ? /class="health-unit ci-repo-tab"/g : /<div class="card">/g;
    assert.equal([...grid.matchAll(cardPattern)].length, count, dashboard.mode + " must exercise populated sections");
    assert.equal(rows, grid, dashboard.mode + " must change presentation only, including after reload");
  }
});

test("failed layout saves restore the previous layout and display the error", async () => {
  let rejectSave;
  const select = { value: "grid", addEventListener() {} };
  const { app, api, elements } = createRendererHarness({
    elements: { "layout-select": select },
    fetch: () => new Promise((_, reject) => { rejectSave = reject; }),
  });
  api.setState(reviewDashboard(2));
  api.setPrefs(rendererPrefs());
  api.render();
  const saving = api.setLayout("rows");
  assert.equal(select.disabled, true);
  assert.equal(app.classList.contains("rows-view"), true);
  await api.setLayout("grid");
  rejectSave(new Error("Could not save layout"));
  await saving;
  assert.equal(select.disabled, false);
  assert.equal(select.value, "grid");
  assert.equal(app.classList.contains("rows-view"), false);
  assert.equal(elements["load-errbar"].hidden, false);
  assert.equal(elements["load-errbar-message"].textContent, "Could not save layout");
});

test("layout saves keep the newest cross-canvas preference when responses arrive late", async () => {
  for (const event of ["preferences", "snapshot"]) {
    let resolveSave;
    const { app, api } = createRendererHarness({
      fetch: (path) => String(path) === "api/layout"
        ? new Promise((resolve) => { resolveSave = resolve; })
        : new Promise(() => {}),
    });
    const initial = { ...rendererPrefs(), layout: "grid", layoutRevision: 10 };
    api.applyPushedState({ dashboard: { ...reviewDashboard(1), seq: 1 }, prefs: initial });
    const saving = api.setLayout("rows");
    const deliver = (nextPrefs) => event === "preferences"
      ? api.onPreferences(nextPrefs)
      : api.onSnapshot({ seq: 1, prefs: nextPrefs });

    deliver(initial);
    assert.equal(api.getPrefs().layout, "rows", event + ": older event must not undo the pending choice");
    deliver({ ...initial, layout: "rows", layoutRevision: 11 });
    deliver({ ...initial, layout: "grid", layoutRevision: 12, release: "newer" });
    resolveSave(jsonResponse({ prefs: { ...initial, layout: "rows", layoutRevision: 11 } }));
    await saving;

    assert.equal(api.getPrefs().layout, "grid", event);
    assert.equal(api.getPrefs().layoutRevision, 12, event);
    assert.equal(api.getPrefs().release, "newer", event);
    assert.equal(app.classList.contains("rows-view"), false, event);
  }
});

test("a successful layout save supersedes an older preference event", async () => {
  let resolveSave;
  const { api } = createRendererHarness({
    fetch: (path) => String(path) === "api/layout"
      ? new Promise((resolve) => { resolveSave = resolve; })
      : new Promise(() => {}),
  });
  api.setState(reviewDashboard(1));
  const initial = { ...rendererPrefs(), layout: "grid", layoutRevision: 3 };
  api.setPrefs(initial);
  const saving = api.setLayout("rows");
  api.onPreferences(initial);
  resolveSave(jsonResponse({ prefs: { ...initial, layout: "rows", layoutRevision: 4 } }));
  await saving;
  assert.equal(api.getPrefs().layout, "rows");
  assert.equal(api.getPrefs().layoutRevision, 4);
});

test("layout save responses do not replace newer non-layout preferences", async () => {
  let resolveSave;
  const { api } = createRendererHarness({
    fetch: (path) => String(path) === "api/layout"
      ? new Promise((resolve) => { resolveSave = resolve; })
      : new Promise(() => {}),
  });
  api.setState(reviewDashboard(1));
  api.setPrefs({ ...rendererPrefs(), layout: "grid", layoutRevision: 0 });
  const saving = api.setLayout("rows");
  api.onPreferences({ ...rendererPrefs(), layout: "rows", layoutRevision: 1 });
  api.onPreferences({ ...rendererPrefs(), layout: "rows", layoutRevision: 1, release: "newer" });
  resolveSave(jsonResponse({ prefs: { ...rendererPrefs(), layout: "rows", layoutRevision: 1 } }));
  await saving;
  assert.equal(api.getPrefs().release, "newer");
});

test("a failed layout save keeps a newer cross-canvas layout", async () => {
  let rejectSave;
  const { app, api, elements } = createRendererHarness({
    fetch: (path) => String(path) === "api/layout"
      ? new Promise((_, reject) => { rejectSave = reject; })
      : new Promise(() => {}),
  });
  api.setState(reviewDashboard(1));
  api.setPrefs({ ...rendererPrefs(), layout: "grid", layoutRevision: 0 });
  api.render();
  const saving = api.setLayout("rows");
  api.onPreferences({ ...rendererPrefs(), layout: "rows", layoutRevision: 1 });
  rejectSave(new Error("Could not save layout"));
  await saving;
  assert.equal(api.getPrefs().layout, "rows");
  assert.equal(api.getPrefs().layoutRevision, 1);
  assert.equal(app.classList.contains("rows-view"), true);
  assert.equal(elements["load-errbar"].hidden, false);
});

test("a newer dashboard cannot restore an older layout preference", () => {
  const { app, api } = createRendererHarness({ fetch: () => new Promise(() => {}) });
  const initial = { ...rendererPrefs(), layout: "grid", layoutRevision: 0 };
  api.applyPushedState({ dashboard: { ...reviewDashboard(1), seq: 1 }, prefs: initial });
  api.onPreferences({ ...initial, layout: "rows", layoutRevision: 1 });
  api.applyPushedState({ dashboard: { ...reviewDashboard(2), seq: 2 }, prefs: initial });
  assert.equal(api.getPrefs().layout, "rows");
  assert.equal(api.getPrefs().layoutRevision, 1);
  assert.equal(app.classList.contains("rows-view"), true);
});

test("reconnecting applies a layout change even when dashboard data has not changed", () => {
  const { app, api } = createRendererHarness({ fetch: () => new Promise(() => {}) });
  api.setPrefs({ ...rendererPrefs(), layout: "grid" });
  api.applyPushedState({ dashboard: { ...reviewDashboard(3), seq: 1 }, prefs: rendererPrefs() });
  const markup = app.innerHTML;
  api.onSnapshot({ seq: 1, prefs: { ...rendererPrefs(), layout: "rows" } });
  assert.equal(app.classList.contains("rows-view"), true);
  assert.equal(app.innerHTML, markup);
  assert.equal(api.getAppliedSeq(), 1);
});

test("returning from a form keeps newer layout preferences when applying a deferred dashboard", () => {
  for (const view of ["settings", "accounts"]) {
    for (const event of ["preferences", "snapshot"]) {
      const { app, api } = createRendererHarness({ fetch: () => new Promise(() => {}) });
      api.applyPushedState({ dashboard: { ...reviewDashboard(3), seq: 1 }, prefs: rendererPrefs() });
      api.goView(view);
      api.applyPushedState({ dashboard: { ...reviewDashboard(4), seq: 2 }, prefs: rendererPrefs() });
      const form = app.innerHTML;
      const nextPrefs = { ...rendererPrefs(), layout: "rows" };
      if (event === "preferences") api.onPreferences(nextPrefs);
      else api.onSnapshot({ seq: 1, prefs: nextPrefs });
      assert.equal(app.innerHTML, form);
      api.goView("queue");
      assert.equal(api.getAppliedSeq(), 2);
      assert.equal(api.getPrefs().layout, "rows", view + ": " + event);
      assert.equal(app.classList.contains("rows-view"), true);
      assert.match(app.innerHTML, /value="rows" selected/);
    }
  }
});

test("failed layout saves preserve settings edits made while the request was pending", async () => {
  const draft = {
    "release-input": { value: "13.4-preview" },
    "s-drafts": { checked: true },
    "s-detached": { checked: true },
    "n-review": { checked: false },
    "n-ready": { checked: true },
    "n-changes": { checked: false },
    "n-ci": { checked: false },
  };
  const elements = structuredClone(draft);
  const app = {
    html: "",
    get innerHTML() { return this.html; },
    set innerHTML(value) {
      this.html = value;
      if (value.includes("<h2>Settings</h2>")) {
        for (const [id, field] of Object.entries(elements)) {
          if (id === "release-input") field.value = "13.1";
          else field.checked = false;
        }
      }
    },
    removeAttribute() {},
    classList: classList(),
  };
  let rejectSave;
  const { api, elements: renderedElements } = createRendererHarness({
    app, elements,
    fetch: (path) => String(path) === "api/layout"
      ? new Promise((_, reject) => { rejectSave = reject; })
      : new Promise(() => {}),
  });
  api.setState(reviewDashboard(3));
  api.setPrefs(rendererPrefs());
  api.render();
  const saving = api.setLayout("rows");
  api.goView("settings");
  api.applyPushedState({
    dashboard: { ...reviewDashboard(4), seq: 2 },
    prefs: { ...rendererPrefs(), layout: "rows" },
  });
  for (const [id, field] of Object.entries(draft)) Object.assign(elements[id], field);
  rejectSave(new Error("Could not save layout"));
  await saving;
  assert.deepEqual(elements, draft);
  assert.match(app.innerHTML, /<h2>Settings<\/h2>/);
  assert.equal(renderedElements["load-errbar"].hidden, false);
  assert.equal(renderedElements["load-errbar-message"].textContent, "Could not save layout");
  assert.equal(app.classList.contains("rows-view"), false);
  assert.equal(api.getPrefs().layout, "grid");
  api.goView("queue");
  assert.equal(api.getAppliedSeq(), 2);
  assert.equal(api.getPrefs().layout, "grid");
  assert.equal(app.classList.contains("rows-view"), false);
});

test("failed layout saves and error dismissal preserve Accounts repository drafts", async () => {
  const accountId = "acct:github.com/octo";
  const addInput = { value: "" };
  const editInput = { value: "" };
  const app = {
    html: "",
    renders: 0,
    get innerHTML() { return this.html; },
    set innerHTML(value) {
      this.html = value;
      this.renders++;
      if (value.includes("<h2>GitHub accounts</h2>")) {
        addInput.value = "";
        editInput.value = "microsoft/aspire";
      }
    },
    removeAttribute() {},
    classList: classList(),
  };
  let rejectSave;
  const { api, elements } = createRendererHarness({
    app,
    fetch: (path) => String(path) === "api/layout"
      ? new Promise((_, reject) => { rejectSave = reject; })
      : new Promise(() => {}),
  });
  const account = {
    id: accountId, login: "octo", status: "ok", active: true,
    repos: ["microsoft/aspire"], accessible: 1, total: 1, sources: [],
  };
  api.setState({ ...reviewDashboard(1), accounts: [account], activeAccounts: [account] });
  api.setPrefs(rendererPrefs());
  api.render();
  const saving = api.setLayout("rows");
  api.goView("accounts");
  api.editingByAcct[accountId] = 0;
  api.render();
  assert.match(app.innerHTML, /class="repo-add-input"/);
  assert.match(app.innerHTML, /class="repo-edit-input"/);
  addInput.value = "example/new";
  editInput.value = "example/edited";
  const renders = app.renders;

  rejectSave(new Error("Could not save layout"));
  await saving;
  assert.equal(app.renders, renders);
  assert.equal(addInput.value, "example/new");
  assert.equal(editInput.value, "example/edited");
  assert.equal(elements["load-errbar"].hidden, false);
  assert.equal(elements["load-errbar-message"].textContent, "Could not save layout");
  elements["load-errbar-dismiss"].click();
  assert.equal(app.renders, renders);
  assert.equal(addInput.value, "example/new");
  assert.equal(editInput.value, "example/edited");
  assert.equal(elements["load-errbar"].hidden, true);
});

test("row layout flattens masonry columns in queue order and restores grid columns", () => {
  function node(isCard = false) {
    return {
      children: [], clientWidth: 900, classList: classList(),
      get firstChild() { return this.children[0]; },
      appendChild(child) {
        child.parent?.removeChild(child);
        this.children.push(child);
        child.parent = this;
      },
      removeChild(child) {
        this.children.splice(this.children.indexOf(child), 1);
        child.parent = null;
      },
      isCard,
    };
  }
  const cards = Array.from({ length: 12 }, () => node(true));
  cards.forEach((card) => card.classList.add("card"));
  const grid = node();
  cards.forEach((card) => grid.appendChild(card));
  const { api, document } = createRendererHarness({
    querySelectorAll: (selector) => selector === ".grid" ? [grid] : [],
  });
  document.createElement = () => node();
  api.setPrefs({ layout: "grid" });
  api.layoutGrids();
  assert.equal(grid.children.length, 3);
  assert.equal(grid.classList.contains("mcol"), true);
  for (const width of [280, 600, 900, 1400]) {
    grid.clientWidth = width;
    api.onPreferences({ layout: "rows" });
    assert.deepEqual(grid.children, cards, "every original card must become a row in the same order");
    assert.equal(grid.classList.contains("mcol"), false);
    api.onPreferences({ layout: "grid" });
    const columns = Math.max(1, Math.floor((width + 12) / 292));
    assert.equal(grid.children.length, columns === 1 ? cards.length : columns);
    const restored = columns === 1 ? grid.children : grid.children.flatMap((column) => column.children);
    assert.deepEqual(restored, cards, "switching back must preserve every original card and its position");
  }
});

test("PR queue renders only its prefix and offers a collapsed, action-free remainder for position lookup", () => {
  const { app, api } = createRendererHarness({ fetch: () => new Promise(() => {}) });
  for (const [layout, count] of ["grid", "rows"].flatMap((layout) => [0, 4, 10, 11, 25].map((count) => [layout, count]))) {
    api.setPrefs({ ...rendererPrefs(), layout });
    api.setState(reviewDashboard(count));
    api.render();
    const queue = app.innerHTML.match(/<ol class="focus-queue"[^>]*>([\s\S]*?)<\/ol>/);
    const positions = Array.from({ length: count }, (_, index) => index + 1);
    assert.deepEqual([...queue?.[1].matchAll(/<li value="(\d+)">/g) || []].map((match) => Number(match[1])), positions.slice(0, 10));
    const remainder = app.innerHTML.match(/<section class="sect-group collapsible collapsed" data-sect="later-in-queue">([\s\S]*?)<\/section>/);
    assert.equal(!!remainder, count > 10);
    if (remainder) {
      assert.match(remainder[1], /aria-controls="later-in-queue-body" aria-expanded="false"/);
      assert.match(remainder[1], /id="later-in-queue-body" inert/);
      assert.match(remainder[1], new RegExp('<span class="sect-count">' + (count - 10) + "</span>"));
      assert.match(remainder[1], /Prioritize the first 10 in PR queue for review/);
      assert.deepEqual([...remainder[1].matchAll(/<li value="(\d+)">/g)].map((match) => Number(match[1])), positions.slice(10));
      assert.equal([...remainder[1].matchAll(/<a href=/g)].length, count - 10);
      assert.equal([...remainder[1].matchAll(/class="card-actions"/g)].length, 0);
    }
    assert.match(app.innerHTML, /Urgent PRs first; first readiness, oldest first within each group\./);
  }
  assert.match(STYLES, /\.focus-queue \{[^}]*display: grid;[^}]*grid-template-columns: repeat\(auto-fill, minmax\(min\(100%, 280px\), 1fr\)\)/);
});

test("PR queue leads the review board even when personal picks exist", () => {
  const { app, api } = createRendererHarness({ fetch: () => new Promise(() => {}) });
  const dashboard = reviewDashboard(11);
  dashboard.attention.forMe = [dashboard.attention.focus[0]];
  api.setState(dashboard);
  api.render();
  assert.deepEqual([...app.innerHTML.matchAll(/<section class="(?:qpanel|sect-group)[^"]*" data-(?:q|sect)="([^"]+)"/g)]
    .map((match) => match[1]), ["pr-queue", "later-in-queue", "for-you", "outside-focus"]);
  assert.match(app.innerHTML, /<span class="qtitle">PR queue<\/span>/);
  assert.match(app.innerHTML, />11<\/b> in PR queue/);
  assert.doesNotMatch(app.innerHTML, /Needs attention|needs attention/);
});

test("urgent queue cards and collapsed lookup entries have visible text badges without adding full cards", () => {
  const { app, api } = createRendererHarness({ fetch: () => new Promise(() => {}) });
  const dashboard = reviewDashboard(14);
  const all = [...dashboard.attention.focus, ...dashboard.attention.focusRemainder];
  for (const item of all.slice(0, 12)) item.urgent = true;
  api.setState(dashboard);
  api.render();
  const queue = app.innerHTML.match(/<ol class="focus-queue"[^>]*>([\s\S]*?)<\/ol>/)[1];
  const remainder = app.innerHTML.match(/data-sect="later-in-queue">([\s\S]*?)<\/section>/)[1];
  assert.equal([...queue.matchAll(/class="card card-urgent"/g)].length, 10);
  assert.equal([...queue.matchAll(/class="urgent-badge"[^>]*>Urgent<\/span>/g)].length, 10);
  assert.match(queue, /title="review-urgent, urgent-review, or fixes-ci label: prioritized ahead of regular eligible PRs\."/);
  assert.equal([...remainder.matchAll(/class="urgent-badge"[^>]*>Urgent<\/span>/g)].length, 2);
  assert.match(remainder, /aria-expanded="false"/);
  assert.deepEqual([...remainder.matchAll(/<li value="(\d+)">/g)].map((match) => Number(match[1])), [11, 12, 13, 14]);
  assert.equal([...remainder.matchAll(/class="card(?: |")/g)].length, 0);
  assert.match(app.innerHTML, /aria-label="PR queue, urgent first, then first-readiness order"/);
  api.setPrefs(rendererPrefs());
  api.setView("settings");
  api.render();
  assert.match(app.innerHTML, /Eligible PRs labeled <b>review-urgent<\/b>, <b>urgent-review<\/b>, or <b>fixes-ci<\/b> come first/);
  assert.match(app.innerHTML, /Removing the label restores first-readiness order/);
});

test("remainder expansion and collapse survive refresh, including a remainder that arrives after initial load", () => {
  const body = { inert: true };
  const section = {
    classList: classList(),
    querySelector: (selector) => selector === ".collapse-body" ? body : null,
  };
  section.classList.add("collapsed");
  const button = {
    dataset: { collapse: "later-in-queue" },
    listeners: {},
    addEventListener(event, handler) { this.listeners[event] = handler; },
    closest: () => section,
    setAttribute(name, value) { this[name] = value; },
  };
  const { app, api } = createRendererHarness({
    fetch: () => new Promise(() => {}),
    querySelectorAll: (selector) => selector === "[data-collapse]" ? [button] : [],
  });
  api.setPrefs(rendererPrefs());
  api.setState(reviewDashboard(10));
  api.render();
  api.applyPushedState({ dashboard: { ...reviewDashboard(12), seq: 1 }, prefs: rendererPrefs() });
  assert.match(app.innerHTML, /collapsible collapsed" data-sect="later-in-queue"/);
  button.listeners.click();
  assert.equal(button["aria-expanded"], "true");
  assert.equal(body.inert, false);
  api.applyPushedState({ dashboard: { ...reviewDashboard(13), seq: 2 }, prefs: rendererPrefs() });
  assert.match(app.innerHTML, /collapsible" data-sect="later-in-queue"/);
  assert.match(app.innerHTML, /id="later-in-queue-body"><div/);
  button.listeners.click();
  assert.equal(button["aria-expanded"], "false");
  assert.equal(body.inert, true);
  api.applyPushedState({ dashboard: { ...reviewDashboard(10), seq: 3 }, prefs: rendererPrefs() });
  api.applyPushedState({ dashboard: { ...reviewDashboard(11), seq: 4 }, prefs: rendererPrefs() });
  assert.match(app.innerHTML, /collapsible collapsed" data-sect="later-in-queue"/);
  assert.match(app.innerHTML, /id="later-in-queue-body" inert/);
});

test("resizing the review board cannot redistribute PR queue into masonry columns", () => {
  // Only legacy .grid panels participate in the JavaScript column redistribution.
  // The ordered list keeps its DOM/tab order at every responsive width.
  const queried = [];
  const { app, api, document } = createRendererHarness({
    fetch: () => new Promise(() => {}),
    querySelectorAll: (selector) => { queried.push(selector); return []; },
  });
  const items = [1, 2, 3].map((position) => ({
    queuePosition: position,
    pr: { number: position, title: `PR ${position}`, url: `https://github.com/microsoft/aspire/pull/${position}`, repository: "microsoft/aspire", author: "davidfowl" },
  }));
  const markup = api.queuePanel({ id: "pr-queue", title: "PR queue", items, numbered: true });
  api.setState(reviewDashboard(13));
  api.render();
  const board = app.innerHTML;
  for (const width of [280, 600, 900]) {
    document.documentElement.clientWidth = width;
    queried.length = 0;
    api.layoutGrids();
    assert.deepEqual(queried, [".grid"]);
    assert.equal(api.queuePanel({ id: "pr-queue", title: "PR queue", items, numbered: true }), markup);
    api.render();
    assert.equal(app.innerHTML, board);
  }
  const personal = api.queuePanel({ id: "for-you", title: "For you", items });
  assert.match(personal, /<div class="grid"><div class="card">/);
});

test("remainder lookup escapes PR text and rejects non-web links", () => {
  const { app, api } = createRendererHarness({ fetch: () => new Promise(() => {}) });
  const dashboard = reviewDashboard(11);
  dashboard.attention.focusRemainder[0].pr = {
    number: 11, title: '<script>alert("PR")</script>', repository: "<repo>",
    url: "javascript:alert(1)",
  };
  api.setState(dashboard);
  api.render();
  const remainder = app.innerHTML.match(/data-sect="later-in-queue">([\s\S]*?)<\/section>/)[1];
  assert.match(remainder, /<a href="#"/);
  assert.match(remainder, /&lt;script&gt;alert\(&quot;PR&quot;\)&lt;\/script&gt;/);
  assert.match(remainder, /&lt;repo&gt; #11/);
});

test("an unauthenticated initial load keeps Settings, Accounts, and Health navigation available", async () => {
  const message = "GitHub CLI was not found. Install gh or make it available on PATH.";
  const dashboard = {
    seq: 1,
    authenticated: false,
    mode: "review",
    accounts: [],
    activeAccounts: [],
    message,
    githubDiscoveryError: message,
    errors: [`GitHub account discovery: ${message}`],
  };
  const prefs = {
    release: "9.5",
    showDrafts: false,
    azurePipelines: [],
    notifications: { reviewRequested: true, readyToMerge: true, changesRequested: true, ciFailing: true },
  };
  const button = (dataset = {}) => ({
    dataset,
    listeners: {},
    addEventListener(event, handler) { this.listeners[event] = handler; },
  });
  const gear = button();
  const account = button();
  const back = button();
  const health = button({ mode: "health" });
  const { app, api } = createRendererHarness({
    elements: { "gear-btn": gear, "acct-btn": account, "back-btn": back },
    querySelectorAll: (selector) => selector === ".tab" ? [health] : [],
    fetch: async (url, options = {}) => {
      if (String(url) === "api/mode") {
        assert.equal(JSON.parse(options.body).mode, "health");
        return jsonResponse({
          dashboard: { ...dashboard, seq: 2, mode: "health", health: { items: [], counts: {} } },
          prefs,
        });
      }
      assert.equal(String(url), "api/state");
      return jsonResponse({ dashboard, prefs });
    },
  });

  await api.load();
  assert.equal(api.getState().authenticated, false);
  assert.match(app.innerHTML, /GitHub credentials unavailable/);
  assert.match(app.innerHTML, /GitHub CLI was not found/);
  assert.match(app.innerHTML, /id="rescan-btn"/);
  assert.match(app.innerHTML, /id="gear-btn"/);
  assert.match(app.innerHTML, /data-mode="health"/);

  account.listeners.click();
  assert.match(app.innerHTML, /GitHub accounts/);
  assert.match(app.innerHTML, /GitHub CLI was not found/);
  back.listeners.click();
  gear.listeners.click();
  assert.match(app.innerHTML, /id="pipeline-url-input"/);
  back.listeners.click();
  await health.listeners.click();
  assert.equal(api.getState().mode, "health");
  assert.match(app.innerHTML, /No health sources configured/);
});

test("tab clicks request cached destinations without waiting for older loads", async () => {
  const requests = [];
  const { app, api } = createRendererHarness({
    fetch: (url, options) => {
      if (["api/state", "api/ci-report"].includes(String(url))) return new Promise(() => {});
      assert.equal(String(url), "api/mode");
      const mode = JSON.parse(options.body).mode;
      return new Promise((resolve) => requests.push({ mode, resolve }));
    },
  });
  api.setState({ ...reviewDashboard(1), seq: 1 });
  api.setPrefs({ notifications: {}, azurePipelines: [], release: "13.5" });
  api.render();

  const issues = api.setMode("issues");
  assert.match(app.innerHTML, /class="tab active" data-mode="issues"/);
  assert.match(app.innerHTML, /Loading Issues/);
  const ship = api.setMode("ship");
  const health = api.setMode("health");
  assert.deepEqual(requests.map((request) => request.mode), ["issues", "ship", "health"]);
  assert.match(app.innerHTML, /class="tab active" data-mode="health"/);
  assert.match(app.innerHTML, /Loading Health/);
  api.goView("settings");
  assert.match(app.innerHTML, /id="pipeline-url-input"/);
  api.goView("queue");

  requests[2].resolve(jsonResponse({
    dashboard: { ...healthDashboard([], emptyHealthCounts(), true), seq: 4 },
    prefs: { notifications: {}, azurePipelines: [] },
  }));
  await health;
  assert.equal(api.getState().mode, "health");
  assert.match(app.innerHTML, /No health sources configured/);
  requests[0].resolve(jsonResponse({
    dashboard: { ...reviewDashboard(1), mode: "issues", seq: 2 },
    prefs: { notifications: {}, azurePipelines: [] },
  }));
  requests[1].resolve(jsonResponse({
    dashboard: { ...reviewDashboard(1), mode: "ship", seq: 3 },
    prefs: { notifications: {}, azurePipelines: [] },
  }));
  await Promise.all([issues, ship]);
  assert.equal(api.getState().mode, "health");
  assert.match(app.innerHTML, /No health sources configured/);
});

test("navigation is available before the first dashboard and a completed tab renders only once", async () => {
  const requests = [];
  const app = countingApp();
  const { api } = createRendererHarness({
    app,
    fetch: (url, options) => {
      if (["api/state", "api/ci-report"].includes(String(url))) return new Promise(() => {});
      return new Promise((resolve) => requests.push({ mode: JSON.parse(options.body).mode, resolve }));
    },
  });
  assert.match(app.innerHTML, /data-mode="health"/);
  const loading = api.setMode("health");
  assert.equal(requests[0].mode, "health");
  assert.match(app.innerHTML, /Loading Health/);
  api.applyPushedState({
    dashboard: { ...healthDashboard([], emptyHealthCounts(), true), loading: true, seq: 1 },
    prefs: rendererPrefs(),
  });
  assert.equal(api.getState().mode, "health");
  const beforeCompletion = app.renders;
  requests[0].resolve(jsonResponse({
    dashboard: { ...healthDashboard([], emptyHealthCounts(), true), loading: false, seq: 2 },
    prefs: rendererPrefs(),
  }));
  await loading;
  assert.equal(app.renders, beforeCompletion + 1);
  assert.match(app.innerHTML, /No health sources configured/);
});

test("settings load independently and keep edits while the first dashboard arrives", async () => {
  const stateRequests = [];
  const app = countingApp();
  const { api } = createRendererHarness({
    app,
    fetch: (url) => {
      if (String(url) === "api/prefs") return Promise.resolve(jsonResponse({ prefs: rendererPrefs() }));
      assert.equal(String(url), "api/state");
      return new Promise((resolve) => stateRequests.push(resolve));
    },
  });

  api.goView("settings");
  await api.loadSettingsPrefs();
  assert.match(app.innerHTML, /<h2>Settings<\/h2>/);
  assert.match(app.innerHTML, /id="release-input" value="13\.1"/);
  const settings = app.innerHTML;
  const renders = app.renders;

  const loading = api.load();
  stateRequests[1](jsonResponse({ dashboard: { ...reviewDashboard(1), seq: 1 }, prefs: rendererPrefs() }));
  await loading;
  assert.equal(app.renders, renders);
  assert.equal(app.innerHTML, settings);
  assert.equal(api.getState(), null);
  api.applyPushedState({ dashboard: { ...reviewDashboard(2), seq: 2 }, prefs: rendererPrefs() });
  assert.equal(app.renders, renders);
  assert.equal(app.innerHTML, settings);

  api.goView("queue");
  assert.equal(api.getState().seq, 2);
  assert.match(app.innerHTML, /PR 2/);
});

test("settings use pushed preferences without repainting when the initial read finishes", async () => {
  for (const source of ["preferences", "snapshot"]) {
    let resolvePrefs;
    const app = countingApp();
    const { api } = createRendererHarness({
      app,
      fetch: (url) => String(url) === "api/prefs"
        ? new Promise((resolve) => { resolvePrefs = resolve; })
        : new Promise(() => {}),
    });

    api.goView("settings");
    assert.match(app.innerHTML, /Loading settings/);
    if (source === "preferences") api.onPreferences(rendererPrefs());
    else api.onSnapshot({ seq: 1, prefs: rendererPrefs() });
    assert.match(app.innerHTML, /<h2>Settings<\/h2>/);
    const renders = app.renders;
    const reading = api.loadSettingsPrefs();
    resolvePrefs(jsonResponse({ prefs: rendererPrefs() }));
    await reading;
    assert.equal(app.renders, renders);
  }
});

test("initial settings report a preference read failure and allow retry", async () => {
  let attempts = 0;
  const { app, api } = createRendererHarness({
    fetch: (url) => {
      if (String(url) !== "api/prefs") return new Promise(() => {});
      attempts++;
      return Promise.resolve(attempts === 1
        ? jsonResponse({ error: "Preferences unavailable" }, { ok: false, status: 500 })
        : jsonResponse({ prefs: rendererPrefs() }));
    },
  });

  api.goView("settings");
  await api.loadSettingsPrefs();
  assert.match(app.innerHTML, /Preferences unavailable/);
  assert.match(app.innerHTML, /id="retry-btn"/);
  await api.loadSettingsPrefs();
  assert.match(app.innerHTML, /<h2>Settings<\/h2>/);
});

test("partial updates keep a useful board stable until the complete result arrives", () => {
  const app = countingApp();
  const { api } = createRendererHarness({ app, fetch: () => new Promise(() => {}) });
  const push = (count, seq, loading) => api.applyPushedState({
    dashboard: { ...reviewDashboard(count), seq, loading },
    prefs: rendererPrefs(),
  });
  push(0, 1, true);
  const emptyRenders = app.renders;
  push(0, 2, true);
  assert.equal(app.renders, emptyRenders);
  push(1, 3, true);
  assert.match(app.innerHTML, /PR 1/);
  const usefulRenders = app.renders;
  push(2, 4, true);
  assert.equal(app.renders, usefulRenders);
  assert.doesNotMatch(app.innerHTML, /PR 2/);
  push(2, 5, false);
  assert.equal(app.renders, usefulRenders + 1);
  assert.match(app.innerHTML, /PR 2/);
  assert.match(app.innerHTML, /class="view ">/);
});

test("a partial error does not prevent later useful results from appearing", () => {
  const { app, api } = createRendererHarness({ fetch: () => new Promise(() => {}) });
  api.applyPushedState({
    dashboard: { ...reviewDashboard(0), seq: 1, loading: true, errors: ["A repository is unavailable"] },
    prefs: rendererPrefs(),
  });
  api.applyPushedState({
    dashboard: { ...reviewDashboard(1), seq: 2, loading: true, errors: ["A repository is unavailable"] },
    prefs: rendererPrefs(),
  });
  assert.match(app.innerHTML, /PR 1/);
});

test("a tab result arriving during settings editing is applied only after returning", async () => {
  let resolveMode;
  const app = countingApp();
  const { api } = createRendererHarness({
    app,
    fetch: (url) => String(url) === "api/state" ? new Promise(() => {}) :
      new Promise((resolve) => { resolveMode = resolve; }),
  });
  api.setState({ ...reviewDashboard(1), seq: 1 });
  api.setPrefs(rendererPrefs());
  api.render();
  const loading = api.setMode("health");
  api.goView("settings");
  const settings = app.innerHTML;
  const renders = app.renders;
  resolveMode(jsonResponse({
    dashboard: { ...healthDashboard([], emptyHealthCounts(), true), seq: 2 },
    prefs: rendererPrefs(),
  }));
  await loading;
  assert.equal(app.renders, renders);
  assert.equal(app.innerHTML, settings);
  api.goView("queue");
  assert.equal(api.getState().mode, "health");
  assert.match(app.innerHTML, /No health sources configured/);
});

test("collapsed review sections build their cards only when opened", () => {
  function control(dataset, id) {
    const section = { dataset: { deferred: "true" }, classList: classList(), querySelector: () => null };
    section.classList.add("collapsed");
    const button = {
      dataset: { [dataset]: id },
      listeners: {},
      addEventListener(name, handler) { this.listeners[name] = handler; },
      closest() { return section; },
      setAttribute() {},
    };
    return button;
  }
  const community = control("collapse", "community");
  const breakdown = control("collapse", "attention-breakdown");
  const lane = control("laneToggle", "b-sample-signal");
  const { app, api } = createRendererHarness({
    fetch: () => new Promise(() => {}),
    querySelectorAll: (selector) => selector === "[data-collapse]" ? [community, breakdown] :
      selector === ".lane-head" ? [lane] : [],
  });
  api.setState(reviewDashboard(0));
  api.render();
  const dashboard = reviewDashboard(0);
  const item = (title, number) => ({
    pr: { number, title, url: `https://github.com/microsoft/aspire/pull/${number}`,
      repository: "microsoft/aspire", author: "octo", review: { state: "waiting" } },
    signals: [],
  });
  dashboard.attention.community = [item("Community card", 31)];
  dashboard.attention.buckets = [{ label: "Sample signal", items: [item("Breakdown card", 32)] }];
  api.setState(dashboard);
  api.render();
  assert.match(app.innerHTML, /data-sect="community" data-deferred="true"/);
  assert.match(app.innerHTML, /data-sect="attention-breakdown" data-deferred="true"/);
  assert.doesNotMatch(app.innerHTML, /Community card|Breakdown card/);
  community.listeners.click();
  assert.match(app.innerHTML, /Community card/);
  breakdown.listeners.click();
  assert.match(app.innerHTML, /data-lane="b-sample-signal" data-deferred="true"/);
  assert.doesNotMatch(app.innerHTML, /Breakdown card/);
  lane.listeners.click();
  assert.match(app.innerHTML, /Breakdown card/);
});

test("partial boards show loaded cards without claiming empty queues are complete", () => {
  const { app, api } = createRendererHarness({ fetch: () => new Promise(() => {}) });
  api.setState({ ...reviewDashboard(0), loading: true });
  api.render();
  assert.match(app.innerHTML, /checking more repositories/);
  assert.match(app.innerHTML, /Still checking watched repositories/);
  assert.doesNotMatch(app.innerHTML, /Nothing is waiting on a reviewer right now/);

  api.setState({ ...reviewDashboard(1), loading: true });
  api.render();
  assert.match(app.innerHTML, /PR 1/);
  assert.match(app.innerHTML, /checking more repositories/);

  api.setState({ ...reviewDashboard(0), mode: "issues", attention: null, lanes: [], loading: true });
  api.render();
  assert.match(app.innerHTML, /Checking watched repositories/);
  assert.doesNotMatch(app.innerHTML, /All clear/);

  const source = { id: "github:github.com/microsoft/one", provider: "github", name: "microsoft/one",
    state: "healthy", reasons: [], evidence: [] };
  api.setState({ ...healthDashboard([source], emptyHealthCounts(), true), loading: true });
  api.render();
  assert.match(app.innerHTML, /draggable="false" disabled data-health-drag/);
});

test("a failed tab load restores the last complete board and allows another attempt", async () => {
  let fails = true;
  const { app, api } = createRendererHarness({
    fetch: async (url) => {
      if (String(url) === "api/state") return new Promise(() => {});
      if (fails) throw new Error("Connection to GitHub timed out.");
      return jsonResponse({
        dashboard: { ...healthDashboard([], emptyHealthCounts(), true), seq: 2 },
        prefs: {},
      });
    },
  });
  api.setState({ ...reviewDashboard(1), seq: 1 });
  await api.setMode("health");
  assert.equal(api.getState().mode, "review");
  assert.match(app.innerHTML, /class="tab active" data-mode="review"/);
  assert.match(app.innerHTML, /Connection to GitHub timed out/);
  fails = false;
  await api.setMode("health");
  assert.equal(api.getState().mode, "health");
  assert.equal(api.getLoadError(), null);
});

test("deleteRepo completes once when both the animation and fallback timeout fire", () => {
  const row = {
    classList: { add() {} },
    addEventListener(_event, handler) { this.animationEnd = handler; },
  };
  const timers = [];
  const { api } = createRendererHarness({ setTimeout: (handler) => { timers.push(handler); return timers.length; } });
  api.draftReposByAcct["acct:github.com/octo"] = ["microsoft/aspire", "microsoft/dcp", "microsoft/aspire.dev"];

  api.deleteRepo("acct:github.com/octo", 0, row);
  row.animationEnd();
  for (const timer of timers) timer();

  assert.deepEqual(api.draftReposByAcct["acct:github.com/octo"], ["microsoft/dcp", "microsoft/aspire.dev"]);
});

test("failed repo saves show the API error and revert the optimistic draft", async () => {
  const id = "acct:github.com/octo";
  const previousRepos = ["microsoft/aspire"];
  const errEl = errorElement();
  const { api } = createRendererHarness({
    fetch: async (url) => {
      if (String(url) === "api/account/repos") {
        return jsonResponse({ error: "GitHub API 500 unavailable" }, { ok: false, status: 500 });
      }
      return new Promise(() => {});
    },
    querySelector(selector) {
      return selector === '.repo-err[data-err="acct\\:github\\.com\\/octo"]' ? errEl : null;
    },
  });
  api.draftReposByAcct[id] = ["microsoft/aspire", "microsoft/dcp"];
  api.editingByAcct[id] = -1;

  await api.persistAccountRepos(id, previousRepos);

  assert.deepEqual(api.draftReposByAcct[id], previousRepos);
  assert.equal(errEl.textContent, "Couldn't save repositories: GitHub API 500 unavailable");
  assert.equal(errEl.classList.has("show"), true);
});

test("forYouCardActions maps pick labels (and layered signals) to actions", () => {
  const { api } = createRendererHarness();

  const resolve = api.forYouCardActions({ action: "Resolve conflicts" });
  assert.equal(resolve.length, 1);
  assert.equal(resolve[0].kind, "resolve-conflicts");

  const review = api.forYouCardActions({ action: "Review this" });
  assert.equal(review.length, 1);
  assert.equal(review[0].kind, "review");
  assert.equal(review[0].label, "Review");

  const fixCi = api.forYouCardActions({ action: "Fix CI" });
  assert.equal(fixCi.length, 1);
  assert.equal(fixCi[0].kind, "fix-ci");
  assert.equal(fixCi[0].label, "Evaluate CI failures");

  // "Respond here" (your PR has feedback waiting) now offers Address feedback + Discuss review.
  const respond = api.forYouCardActions({ action: "Respond here" });
  assert.equal(respond.map((a) => a.kind).join(","), "address-feedback,discuss-review");
  assert.equal(respond[0].label, "Address feedback");

  // A pick that also carries a problem signal surfaces the matching action, deduped by kind:
  // "Resolve conflicts" pick + "merge conflicts" signal is still a single resolve-conflicts button.
  const deduped = api.forYouCardActions({ action: "Resolve conflicts", signals: [{ label: "merge conflicts" }] });
  assert.equal(deduped.map((a) => a.kind).join(","), "resolve-conflicts");

  assert.equal(api.forYouCardActions({ action: "Needs your attention" }), null);
  assert.equal(api.forYouCardActions(null), null);
});

test("signalActions surfaces conflict / CI / unresolved actions from a card's signal pills", () => {
  const { api } = createRendererHarness();

  assert.equal(api.signalActions({ signals: [{ label: "merge conflicts" }] }).map((a) => a.kind).join(","), "resolve-conflicts");
  assert.equal(api.signalActions({ signals: [{ label: "CI failing \u00b7 2 checks" }] }).map((a) => a.kind).join(","), "fix-ci");

  // Every unresolved-feedback pill maps to the address-feedback agent action, surfaced as "Resolve".
  // The pill text varies by surface: "{n} unresolved" (createAttentionSignals), the "Unresolved
  // feedback" bucket / focus-exclusion reason label, "{n} unresolved thread" (reviewSignal), and
  // the "resolve feedback" action pill all mean the same open-threads state.
  for (const label of ["3 unresolved", "Unresolved feedback", "2 unresolved threads", "resolve feedback"]) {
    const resolve = api.signalActions({ signals: [{ label }] });
    assert.equal(resolve.length, 1, label);
    assert.equal(resolve[0].kind, "address-feedback", label);
    assert.equal(resolve[0].label, "Resolve", label);
  }

  // A "review debt" pill (aged without an approving review) offers Address review + Discuss review,
  // and a "re-review" pill (author pushed after a review) offers Review. These surface wherever the
  // pill appears — including your own PRs — so a labelled card never renders without its button.
  const debt = api.signalActions({ pr: { isMine: false }, signals: [{ label: "review debt" }] });
  assert.equal(debt.map((a) => a.kind).join(","), "review-debt,discuss-review");
  const reReview = api.signalActions({ pr: { isMine: false }, signals: [{ label: "re-review" }] });
  assert.equal(reReview.map((a) => a.kind).join(","), "review");
  assert.equal(api.signalActions({ pr: { isMine: true }, signals: [{ label: "review debt" }] }).map((a) => a.kind).join(","), "review-debt,discuss-review");
  assert.equal(api.signalActions({ pr: { isMine: true }, signals: [{ label: "re-review" }] }).map((a) => a.kind).join(","), "review");
  assert.equal(api.signalActions({}).length, 0);
});

test("focusCardActions layers review-debt / review context with signal actions", () => {
  const { api } = createRendererHarness();

  // Review-debt card: Address review + Discuss review.
  const debt = api.focusCardActions({ reviewDebt: true, pr: { isMine: false } });
  assert.equal(debt.map((a) => a.kind).join(","), "review-debt,discuss-review");

  // Your OWN review-debt PR now offers Address review + Discuss review too. Focus cards carry a
  // reviewDebt flag (the "review debt" pill is often truncated off the displayed signals), and the
  // user asked that a review-debt card always carry its action — a self-review before others weigh
  // in is still useful.
  const mineDebt = api.focusCardActions({ reviewDebt: true, pr: { isMine: true } });
  assert.equal(mineDebt.map((a) => a.kind).join(","), "review-debt,discuss-review");

  // ...with a signal-driven fix layered on for your own review-debt PR.
  const mineDebtConflict = api.focusCardActions({ reviewDebt: true, pr: { isMine: true }, signals: [{ label: "merge conflicts" }] });
  assert.equal(mineDebtConflict.map((a) => a.kind).join(","), "review-debt,discuss-review,resolve-conflicts");

  // Changes requested takes precedence over review debt on your own PR: the ball is in your court.
  const mineDebtChanges = api.focusCardActions({ reviewDebt: true, pr: { isMine: true, review: { state: "changes_requested" } } });
  assert.equal(mineDebtChanges.map((a) => a.kind).join(","), "address-feedback,discuss-review");

  // Someone else's PR: Test + Review, plus a layered conflict action from its signal.
  const other = api.focusCardActions({ pr: { isMine: false }, signals: [{ label: "merge conflicts" }] });
  assert.equal(other.map((a) => a.kind).join(","), "test,review,resolve-conflicts");

  // Your own PR with no problem signal and no requested changes: no buttons (you don't review your
  // own work, and there's no feedback waiting on you).
  assert.equal(api.focusCardActions({ pr: { isMine: true } }), null);

  // Your own PR that is failing CI still offers the signal-driven fix action.
  const mineCi = api.focusCardActions({ pr: { isMine: true }, signals: [{ label: "CI failing" }] });
  assert.equal(mineCi.map((a) => a.kind).join(","), "fix-ci");

  // Your own PR with changes requested is waiting on you to respond, so it offers Address feedback
  // + Discuss review (mirroring the "Respond here" For You pick) instead of rendering actionless.
  const mineChanges = api.focusCardActions({ pr: { isMine: true, review: { state: "changes_requested" } } });
  assert.equal(mineChanges.map((a) => a.kind).join(","), "address-feedback,discuss-review");
  assert.equal(mineChanges[0].label, "Address feedback");

  // The "Your PRs outside PR queue" lane tags the same case with an "Author response" pill,
  // which also qualifies even without review state on the card.
  const mineAuthorPill = api.focusCardActions({ pr: { isMine: true }, signals: [{ label: "Author response" }] });
  assert.equal(mineAuthorPill.map((a) => a.kind).join(","), "address-feedback,discuss-review");
});

test("laneCardActions keys breakdown-lane actions off the lane label", () => {
  const { api } = createRendererHarness();
  const other = { pr: { isMine: false } };
  const mine = { pr: { isMine: true } };

  assert.equal(api.laneCardActions({ label: "Needs review" }, other).map((a) => a.kind).join(","), "test,review");
  assert.equal(api.laneCardActions({ label: "Re-review needed" }, other).map((a) => a.kind).join(","), "review");
  assert.equal(api.laneCardActions({ label: "Unresolved feedback" }, other).map((a) => a.kind).join(","), "address-feedback,discuss-review");

  // Test/Review are withheld on your own PRs.
  assert.equal(api.laneCardActions({ label: "Needs review" }, mine), null);

  // Conflict lane carries the hoisted "merge conflicts" pill, so the button comes from signalActions.
  assert.equal(
    api.laneCardActions({ label: "Merge conflicts" }, { pr: { isMine: false }, signals: [{ label: "merge conflicts" }] }).map((a) => a.kind).join(","),
    "resolve-conflicts",
  );

  // The CI-failing pill is not hoisted and can be truncated off a stacked PR's card, so the CI lane
  // is mapped explicitly: it offers "Evaluate CI failures" even when no "CI failing" signal survives.
  assert.equal(
    api.laneCardActions({ label: "CI failing" }, { pr: { isMine: false }, signals: [{ label: "release 9.0" }, { label: "regression" }] }).map((a) => a.kind).join(","),
    "fix-ci",
  );
  // Fixing CI is the author's job, so the CI lane offers the action on your own PR too.
  assert.equal(
    api.laneCardActions({ label: "CI failing" }, { pr: { isMine: true }, signals: [] }).map((a) => a.kind).join(","),
    "fix-ci",
  );

  // Unresolved-feedback lane card that also carries the "N unresolved" pill stays a single
  // address-feedback button (Address feedback wins over the signal's "Resolve" by dedup).
  const unresolved = api.laneCardActions(
    { label: "Unresolved feedback" },
    { pr: { isMine: false }, signals: [{ label: "2 unresolved" }] },
  );
  assert.equal(unresolved.map((a) => a.kind).join(","), "address-feedback,discuss-review");
  assert.equal(unresolved[0].label, "Address feedback");
});

test("queuePanel reports the prefix count and the total queue size", () => {
  const { api } = createRendererHarness();
  const items = [1, 2, 3, 4].map((n) => ({ pr: { url: "", title: "t" + n, author: "a", repository: "o/r", number: n } }));

  assert.match(api.queuePanel({ id: "q", title: "Q", items, cappedTotal: 9 }), /top 4 of 9/);
  assert.match(api.queuePanel({ id: "q", title: "Q", items, cappedTotal: 4 }), /4 shown/);
});

test("cardActionBtn re-renders a disabled button while its action's POST is still in flight", () => {
  const { api } = createRendererHarness();
  const pr = { url: "https://github.com/o/r/pull/1", number: 1, repository: "o/r", title: "t", author: "a" };
  const action = { kind: "review", label: "Review", done: "Review requested", icon: "" };

  // Default render: the split button is enabled so the user can click it.
  const enabled = api.cardActionBtn(pr, action);
  assert.match(enabled, /data-target="new-session"/);
  assert.doesNotMatch(enabled, /disabled/);

  // Mark this exact (kind, PR) action as in flight, then re-render the card the way a streamed
  // 'state' event would. The replacement main button and caret must come back disabled so a click
  // can't re-queue the same agent action mid-request.
  api.inflightActions.add(api.actionKey(action.kind, pr.url, pr.repository, pr.number));
  const busy = api.cardActionBtn(pr, action);
  assert.match(busy, /class="card-btn cb-main busy" data-target="new-session" aria-live="polite" disabled/);
  assert.match(busy, /class="card-btn cb-caret"[^>]*disabled/);

  // A different action on the same PR is unaffected — only the in-flight split is locked.
  const other = api.cardActionBtn(pr, { kind: "test", label: "Test", done: "Testing requested", icon: "" });
  assert.doesNotMatch(other, /disabled/);
});

test("sidebar PR and Health actions have disabled buttons and focusable explanations", () => {
  const reason = "Agent actions require an active repository session.";
  const { api } = createRendererHarness({ agentActions: { available: false, reason } });
  for (const url of ["https://github.com/o/r/pull/1", "https://ghe.example.com/o/r/pull/1"]) {
    for (const action of [
      { kind: "review", label: "Review" },
      { kind: "test", label: "Test" },
      { kind: "resolve-conflicts", label: "Resolve conflicts" },
    ]) {
      const html = api.cardActionBtn({ url, number: 1, repository: "o/r" }, action);
      assert.equal(html.split(" data-kind=")[0],
        '<div class="cb-split" role="group" tabindex="0" aria-disabled="true"' +
        ' aria-label="' + reason + '" aria-describedby="agent-action-tooltip" data-tooltip="' + reason + '"');
      assert.match(html, /class="card-btn cb-main"[^>]* disabled/);
      assert.doesNotMatch(html, /cb-caret|cb-menu/);
    }
  }

  for (const canOpenRepoSession of [true, false]) {
    const health = api.healthCard({
      id: "github:github.com/microsoft/aspire",
      provider: "github",
      repository: "microsoft/aspire",
      state: "failing",
      reasons: [],
      canOpenRepoSession,
    }, 0, 1);
    assert.match(health, /Diagnose here/);
    assert.match(health, canOpenRepoSession ? /Fix in repo/ : /Work fix here/);
    assert.equal((health.match(/aria-disabled="true"/g) ?? []).length, 2);
    assert.equal((health.match(/class="card-btn cb-main"[^>]* disabled/g) ?? []).length, 2);
  }
});

test("sidebar action handlers never post work even when called directly", async () => {
  const requests = [];
  const { api } = createRendererHarness({
    agentActions: { available: false, reason: "An active session is required." },
    fetch: async (path) => {
      requests.push(path);
      return jsonResponse({ dashboard: null, prefs: null });
    },
  });
  const mainBtn = { classList: classList() };
  const split = {
    dataset: { kind: "review", prRepo: "o/r", prNumber: "1", prUrl: "https://github.com/o/r/pull/1" },
    querySelector(selector) { return selector === ".cb-main" ? mainBtn : null; },
  };
  await api.onCardAction(split, "new-session");
  await api.onCardAction(split, "current-session");
  split.dataset = { kind: "fix-health", sourceId: "github:github.com/o/r" };
  await api.onCardAction(split, "new-session");
  assert.deepEqual(requests, ["api/state"]);
  assert.equal(api.inflightActions.size, 0);
});

test("card pills explain review debt and the review progress shown in the queue", () => {
  const { api } = createRendererHarness();
  const debt = "The PR is not currently approved and its relevant activity is at least 14 days old. Reviews have been waiting too long; this does not mean nobody has reviewed it. Address review to run a fresh review, or Discuss review to work through existing feedback.";
  assert.equal(api.signalExplanation({ label: "Review debt" }), debt);

  const html = api.prCard({
    pr: { url: "https://github.com/microsoft/aspire/pull/1", title: "PR", author: "octo", repository: "microsoft/aspire", number: 1 },
    signals: [
      { label: "finish review", tone: "accent" },
      { label: "newer", tone: "muted" },
      { label: "open 7d", tone: "warning" },
      { label: "3 reviewers · 0 approvals", tone: "accent" },
    ],
  });
  assert.match(html, /tabindex="0" aria-describedby="agent-action-tooltip" data-tooltip="Review activity exists, but the PR has not reached approval\. Finish the review or clarify what is still needed\.">finish review<\/span>/);
  assert.match(html, /data-tooltip="The PR&#39;s relevant activity is less than 12 hours old\./);
  assert.match(html, /<span class="pill warning">open 7d<\/span>/);
  assert.match(html, /data-tooltip="Reviewers have submitted reviews, but no approving review submissions are recorded\./);
});

test("variable signal counts retain their meaning and expected action", () => {
  const { api } = createRendererHarness();
  for (const [label, expected] of [
    ["3 unresolved", /^Review conversations remain unresolved\. Address each thread/],
    ["1 change request", /^Changes have been requested\. Address the feedback/],
    ["2 approvals", /^Number of recorded approving review submissions, including earlier reviews from the same reviewer\. This is not a count of current approvers\. Confirm the latest reviews/],
    ["3 review comments", /^Number of comment-only submitted reviews, not individual comments or approvals\./],
    ["approved 3d", /^The PR is approved and its approval reference is at least 2 days old\./],
    ["reviewed 1d", /^Time since the latest submitted review\. Check for newer commits/],
    ["idle 7d", /^Time since the item's last update\. Follow up with the owner/],
    ["release 13.5", /^The current release is mentioned/],
    ["base release/13.4", /^The PR targets the named release branch\./],
    ["2 open PRs", /^Open PRs are linked to this issue\. Track their progress/],
  ]) {
    assert.match(api.signalExplanation({ label }), expected, label);
  }
});

test("PR and issue card help targets are siblings of their navigation links", () => {
  const { api } = createRendererHarness();
  const item = {
    url: "https://github.com/microsoft/aspire/pull/1",
    title: "PR",
    author: "octo",
    repository: "microsoft/aspire",
    number: 1,
  };
  const signals = [{ label: "review debt", tone: "accent" }];
  for (const html of [
    api.prCard({ pr: item, signals }),
    api.issueCard({ issue: { ...item, url: "https://github.com/microsoft/aspire/issues/1" }, signals }),
  ]) {
    const links = html.match(/<a\b[^>]*>[\s\S]*?<\/a>/g);
    assert.equal(links.length, 1);
    assert.equal((links[0].match(/tabindex=/g) || []).length, 0);
    assert.match(html, /<\/a><div class="pills"><span class="pill accent" tabindex="0" aria-describedby="agent-action-tooltip"/);
    assert.match(html, />review debt<\/span><\/div><\/div>$/);
  }
});

test("open-age and CI status pills remain plain tags", () => {
  const { api } = createRendererHarness();
  for (const label of ["open 7d", "open 2h", "CI running", "CI failing", "CI failing · 2 checks"]) {
    assert.equal(api.signalExplanation({ label }), null);
    assert.equal(api.pill({ label, tone: "warning" }), '<span class="pill warning">' + label + "</span>");
  }
});

test("raw repository labels are explained as labels and escaped in pill markup", () => {
  const { api } = createRendererHarness();
  assert.equal(
    api.signalExplanation({ label: "review debt", kind: "repo-label" }),
    'GitHub repository label: "review debt". Use the repository label guidance for meaning and follow-up; this is not a computed dashboard status.',
  );
  const html = api.issueCard({
    issue: { url: "https://github.com/microsoft/aspire/issues/1", title: "Issue", author: "octo", repository: "microsoft/aspire", number: 1 },
    signals: [{ label: 'a"><script>', kind: "repo-label", tone: "accent" }],
  });
  assert.match(html, /data-tooltip="GitHub repository label: &quot;a&quot;&gt;&lt;script&gt;&quot;\. Use the repository label guidance/);
  assert.match(html, />a&quot;&gt;&lt;script&gt;<\/span>/);
});

test("agent tooltips follow pointer and focus lifecycles and dismiss stale anchors", () => {
  assertTooltipLifecycle(".cb-split[data-tooltip]");
});

test("pill tooltips follow pointer and focus lifecycles and dismiss stale anchors", () => {
  assertTooltipLifecycle(".pill[data-tooltip]");
});

function assertTooltipLifecycle(selector) {
  const timers = new Map();
  let nextTimer = 1;
  const flushTimers = () => {
    for (const [id, handler] of timers) {
      timers.delete(id);
      handler();
    }
  };
  let tooltipHovered = false;
  const tooltip = {
    hidden: true,
    textContent: "",
    style: {},
    contains(target) { return target === this; },
    matches() { return tooltipHovered; },
    getBoundingClientRect() { return { width: 360, height: 80 }; },
  };
  const owner = {
    dataset: { tooltip: "Open this canvas from a repository session." },
    closest(selectors) { return selectors.split(", ").includes(selector) ? this : null; },
    contains(target) { return target === this; },
    matches() { return false; },
    getBoundingClientRect() { return { left: 700, top: 560, bottom: 585 }; },
  };
  const { api, events, document } = createRendererHarness({
    elements: { "agent-action-tooltip": tooltip },
    setTimeout(handler, delay) {
      assert.equal(delay, 300);
      const id = nextTimer++;
      timers.set(id, handler);
      return id;
    },
    clearTimeout(id) { timers.delete(id); },
  });
  const dispatch = (type, event = {}) => {
    for (const handler of events[type] ?? []) handler(event);
  };

  dispatch("pointerover", { target: owner });
  assert.equal(tooltip.hidden, false);
  assert.equal(tooltip.textContent, owner.dataset.tooltip);
  assert.deepEqual(tooltip.style, { left: "432px", top: "472px" });
  dispatch("pointerout", { target: owner, relatedTarget: owner });
  assert.equal(tooltip.hidden, false);
  dispatch("pointerout", { target: owner, relatedTarget: null });
  assert.equal(tooltip.hidden, false, "crossing the gap must not immediately hide the tooltip");
  tooltipHovered = true;
  dispatch("pointerover", { target: tooltip });
  assert.equal(timers.size, 0, "entering the tooltip cancels its pending dismissal");
  flushTimers();
  assert.equal(tooltip.hidden, false);
  tooltipHovered = false;
  dispatch("pointerout", { target: tooltip, relatedTarget: null });
  dispatch("pointerover", { target: owner });
  assert.equal(timers.size, 0, "returning across the gap to the action cancels dismissal");
  dispatch("pointerout", { target: owner, relatedTarget: tooltip });
  assert.equal(timers.size, 0, "moving directly to the tooltip needs no dismissal");
  dispatch("pointerout", { target: tooltip, relatedTarget: null });
  flushTimers();
  assert.equal(tooltip.hidden, true);

  document.activeElement = owner;
  dispatch("focusin", { target: owner });
  assert.equal(tooltip.hidden, false);
  dispatch("pointerout", { target: owner, relatedTarget: null });
  flushTimers();
  assert.equal(tooltip.hidden, false, "leaving with the pointer must preserve a focused tooltip");
  document.activeElement = null;
  tooltipHovered = true;
  dispatch("focusout", { target: owner, relatedTarget: null });
  flushTimers();
  assert.equal(tooltip.hidden, false, "losing focus must preserve a hovered tooltip");
  tooltipHovered = false;
  dispatch("pointerout", { target: tooltip, relatedTarget: null });
  flushTimers();
  assert.equal(tooltip.hidden, true);

  owner.getBoundingClientRect = () => ({ left: 20, top: 100, bottom: 130 });
  dispatch("pointerover", { target: owner });
  assert.deepEqual(tooltip.style, { left: "20px", top: "138px" });
  for (const type of ["keydown", "scroll", "resize"]) {
    dispatch("pointerover", { target: owner });
    dispatch("pointerout", { target: owner, relatedTarget: null });
    dispatch(type, { key: "Escape" });
    assert.equal(tooltip.hidden, true, `${type} must dismiss the tooltip`);
    assert.equal(timers.size, 0, `${type} must cancel delayed dismissal`);
  }

  dispatch("pointerover", { target: owner });
  dispatch("pointerout", { target: owner, relatedTarget: null });
  api.render();
  assert.equal(tooltip.hidden, true, "render must not leave a tooltip anchored to a removed card");
  assert.equal(timers.size, 0);
  assert.match(STYLES, /\.agent-action-tooltip \{[^}]*pointer-events: auto;/);
}

test("card actions remain available while another dashboard is loading", () => {
  const { api } = createRendererHarness();
  const pr = { url: "https://github.com/o/r/pull/1", number: 1, repository: "o/r", title: "t", author: "a" };
  const action = { kind: "review", label: "Review", done: "Review requested", icon: "" };

  api.setRefreshing(true);
  const html = api.cardActionBtn(pr, action);
  assert.match(html, /class="card-btn cb-main" data-target="new-session" aria-live="polite">/);
  assert.match(html, /<span class="cb-label">Review<\/span>/);
  assert.match(html, /class="card-btn cb-caret"[^>]*>/);
  assert.doesNotMatch(html, /\bdisabled\b/);
});

test("cardActionBtn defaults a GHES/EMU card to the current session with no new-session option", () => {
  const { api } = createRendererHarness();
  const action = { kind: "review", label: "Review", done: "Review requested", icon: "" };

  // A github.com PR gets the full split: the main button opens a new session and the caret menu
  // offers both new- and current-session targets.
  const dotcom = api.cardActionBtn({ url: "https://github.com/o/r/pull/1", number: 1, repository: "o/r", title: "t", author: "a" }, action);
  assert.match(dotcom, /data-target="new-session"/);
  assert.match(dotcom, /cb-caret/);
  assert.match(dotcom, /Open in new session/);

  // A GHES/EMU PR can't open a sub-session (open_pr_session targets github.com), so the server
  // degrades new-session to current-session. Render a single current-session button up front —
  // no caret and no misleading "Open in new session" item the user would only discover on click.
  const ghes = api.cardActionBtn({ url: "https://ghe.example.com:8443/o/r/pull/1", number: 1, repository: "o/r", title: "t", author: "a" }, action);
  assert.match(ghes, /data-target="current-session"/);
  assert.doesNotMatch(ghes, /new-session/);
  assert.doesNotMatch(ghes, /cb-caret/);
  assert.doesNotMatch(ghes, /Open in new session/);
});

test("withRefresh ignores a late older response so overlapping refreshes can't roll state back", async () => {
  // The module-init load() calls fetch("api/state"); a never-resolving fetch keeps it pending so it
  // can't clobber `state` mid-test. withRefresh takes its data from the fn argument, not fetch.
  const { api } = createRendererHarness({ fetch: () => new Promise(() => {}) });
  // authenticated:false keeps render() on the safe authPicker path; seq/marker are what we assert on.
  const dash = (seq, marker) => ({ dashboard: { seq, marker, authenticated: false, accounts: [], message: "" }, prefs: {} });

  // A newer refresh applies and advances lastAppliedSeq.
  await api.withRefresh(async () => dash(5, "new"));
  assert.equal(api.getState().seq, 5);
  assert.equal(api.getState().marker, "new");

  // An older forced load that resolves after the newer one must NOT overwrite the newer state:
  // applying it would roll state and lastAppliedSeq backward and show stale data.
  await api.withRefresh(async () => dash(3, "old"));
  assert.equal(api.getState().seq, 5);
  assert.equal(api.getState().marker, "new");

  // A strictly newer refresh still applies.
  await api.withRefresh(async () => dash(7, "newest"));
  assert.equal(api.getState().seq, 7);

  // Legacy payloads without a seq still apply (back-compat with pre-seq servers).
  await api.withRefresh(async () => ({ dashboard: { marker: "legacy", authenticated: false, accounts: [], message: "" }, prefs: {} }));
  assert.equal(api.getState().marker, "legacy");
});

test("withRefresh suppresses a stale older failure so it can't clobber newer valid state", async () => {
  // The module-init load() calls fetch("api/state"); a never-resolving fetch keeps it pending so it
  // can't clobber `state` mid-test. withRefresh takes its data from the fn argument, not fetch.
  const { api } = createRendererHarness({ fetch: () => new Promise(() => {}) });
  api.setLoadError(null);

  // Two overlapping refreshes. The older one (started first) rejects; the newer one succeeds first.
  // A rejection carries no seq, so without a generation gate the older catch would set loadError and
  // paint a failure banner over the newer valid state.
  let rejectOld;
  const oldRefresh = api.withRefresh(() => new Promise((_, reject) => { rejectOld = reject; }));
  const newRefresh = api.withRefresh(async () => ({ dashboard: { seq: 9, marker: "fresh", authenticated: false, accounts: [], message: "" }, prefs: {} }));
  await newRefresh;
  assert.equal(api.getState().marker, "fresh");
  assert.equal(api.getLoadError(), null);

  // The older refresh rejects late. Its failure must be suppressed because a newer refresh started
  // after it, leaving the newer valid state and a null error banner intact.
  rejectOld(new Error("stale network blip"));
  await oldRefresh;
  assert.equal(api.getLoadError(), null);
  assert.equal(api.getState().marker, "fresh");

  // A rejection from the latest-started refresh still surfaces (the gate only drops superseded ones).
  await api.withRefresh(async () => { throw new Error("current failure"); });
  assert.equal(api.getLoadError(), "current failure");
});


test("load ignores a stale GET /api/state response so it can't rewind lastAppliedSeq", async () => {
  // GET /api/state may be served stale-while-revalidate: the cached payload (seq 3) can settle after
  // the background stream already delivered a newer snapshot (seq 5). fetch always returns the stale
  // seq-3 payload here to model that race.
  const stale = { dashboard: { seq: 3, marker: "stale", authenticated: false, accounts: [], message: "" }, prefs: {} };
  const { api } = createRendererHarness({ fetch: async () => jsonResponse(stale) });

  // Establish a newer applied revision (seq 5). withRefresh takes its data from fn, not fetch.
  await api.withRefresh(async () => ({ dashboard: { seq: 5, marker: "fresh", authenticated: false, accounts: [], message: "" }, prefs: {} }));
  assert.equal(api.getState().seq, 5);
  assert.equal(api.getAppliedSeq(), 5);

  // A stale forced load must be gated out — applying it would roll state and lastAppliedSeq backward.
  await api.load();
  assert.equal(api.getState().seq, 5);
  assert.equal(api.getState().marker, "fresh");
  assert.equal(api.getAppliedSeq(), 5);
});

test("load suppresses its failure when a newer revision was applied while the GET was pending", async () => {
  // A GET served stale-while-revalidate can still be in flight when an SSE 'state' event applies a
  // newer snapshot (advancing lastAppliedSeq). Model that: this load()'s fetch stays pending until we
  // reject it, and in between a newer snapshot lands via withRefresh. The late GET failure must not
  // paint an error banner over the newer valid state.
  let rejectFetch;
  const { api } = createRendererHarness({ fetch: () => new Promise((_, reject) => { rejectFetch = reject; }) });
  api.setLoadError(null);

  // Start the GET; its fetch stays pending (rejectFetch now targets this call, not the module-init one).
  const pending = api.load();

  // A newer snapshot lands while the GET is pending, advancing lastAppliedSeq past load()'s start seq.
  await api.withRefresh(async () => ({ dashboard: { seq: 12, marker: "fresh", authenticated: false, accounts: [], message: "" }, prefs: {} }));
  assert.equal(api.getAppliedSeq(), 12);

  // The GET now fails, but its error is suppressed because a newer revision was applied since it began.
  rejectFetch(new Error("stale GET blip"));
  await pending;
  assert.equal(api.getLoadError(), null);
  assert.equal(api.getState().marker, "fresh");
});

test("persistAccountRepos ignores a stale save response so it can't roll lastAppliedSeq back", async () => {
  // The save response's dashboard must be seq-gated like every adoption path: a save that resolves
  // after a newer refresh/SSE snapshot already applied must not roll state/lastAppliedSeq backward.
  const staleSave = { dashboard: { seq: 4, marker: "stale-save", authenticated: false, accounts: [], message: "" }, prefs: {} };
  const { api } = createRendererHarness({
    fetch: async (url) => String(url) === "api/account/repos" ? jsonResponse(staleSave) : new Promise(() => {}),
  });

  // Establish a newer applied revision (seq 9). withRefresh takes its data from fn, not fetch.
  await api.withRefresh(async () => ({ dashboard: { seq: 9, marker: "fresh", authenticated: false, accounts: [], message: "" }, prefs: {} }));
  assert.equal(api.getAppliedSeq(), 9);

  // A repo save whose response carries an older seq (4) must be gated out — no rollback.
  api.draftReposByAcct["acct1"] = ["owner/repo"];
  await api.persistAccountRepos("acct1", []);
  assert.equal(api.getState().marker, "fresh");
  assert.equal(api.getAppliedSeq(), 9);
});

test("rescanAccounts ignores a stale /api/accounts response so it can't roll lastAppliedSeq back", async () => {
  // The rescan response must be seq-gated too: if a newer refresh/SSE snapshot applied while the
  // rescan was in flight, adopting its older dashboard would roll state/lastAppliedSeq backward.
  const staleRescan = { dashboard: { seq: 4, marker: "stale-rescan", authenticated: false, accounts: [], message: "" }, prefs: {} };
  const { api } = createRendererHarness({
    fetch: async (url) => String(url) === "api/accounts" ? jsonResponse(staleRescan) : new Promise(() => {}),
  });

  // Establish a newer applied revision (seq 9).
  await api.withRefresh(async () => ({ dashboard: { seq: 9, marker: "fresh", authenticated: false, accounts: [], message: "" }, prefs: {} }));
  assert.equal(api.getAppliedSeq(), 9);

  // A rescan whose response carries an older seq (4) must be gated out — no rollback.
  await api.rescanAccounts();
  assert.equal(api.getState().marker, "fresh");
  assert.equal(api.getAppliedSeq(), 9);
});

test("onCardAction recovers a detached card by re-rendering, but only while the queue is showing", async () => {
  // The action POST resolves; api/state stays pending so the module-init load() can't render mid-test
  // and pollute the assertions below.
  const fetchMock = async (path) =>
    String(path).includes("api/agent/action")
      ? jsonResponse({ queued: false, target: "new-session" })
      : new Promise(() => {});
  const { app, api } = createRendererHarness({ fetch: fetchMock });
  // A queue-renderable state so render() produces output (render() early-returns when state is null).
  // Empty lanes/counts render the "All clear" queue, which is enough for a non-empty innerHTML.
  const queueState = () => ({
    authenticated: true,
    viewer: "octo",
    mode: "review",
    attention: null,
    lanes: [],
    accounts: [],
    activeAccounts: [],
    notifications: [],
    repos: [],
    counts: { prs: 0, drafts: 0, needsReview: 0, readyToMerge: 0, ciFailing: 0 },
    fetchedAt: Date.now(),
    showDrafts: true,
    errors: [],
  });

  const makeBtn = () => {
    const cls = new Set();
    return {
      disabled: false,
      innerHTML: "",
      classList: { add: (c) => cls.add(c), remove: (c) => cls.delete(c), contains: (c) => cls.has(c) },
    };
  };
  const makeSplit = (connected) => {
    const main = makeBtn();
    const caret = makeBtn();
    return {
      isConnected: connected,
      dataset: { kind: "review", prUrl: "https://github.com/o/r/pull/1", prRepo: "o/r", prNumber: "1" },
      querySelector: (sel) => (sel === ".cb-main" ? main : sel === ".cb-caret" ? caret : null),
    };
  };

  // Detached split while the queue is showing: a streamed 'state' event replaced the card while the
  // POST was pending, so the visible replacement was rendered disabled. Settling must re-render the
  // queue so the button reflects the cleared inflight key instead of staying stuck disabled.
  api.setState(queueState());
  api.setView("queue");
  app.innerHTML = "";
  await api.onCardAction(makeSplit(false), "new-session");
  assert.notEqual(app.innerHTML, "");

  // Detached split while a non-queue form is open (Accounts/Settings/Filters): the recovery render is
  // suppressed so it can't rebuild the open form and discard text the user hasn't committed yet.
  // goView() re-renders the queue when they navigate back, so the card is never left stuck.
  api.setState(queueState());
  api.setView("accounts");
  app.innerHTML = "";
  await api.onCardAction(makeSplit(false), "new-session");
  assert.equal(app.innerHTML, "");

  // Still-connected split in the queue: keep the deliberate no-re-render behavior so the inline
  // confirmation stays.
  api.setState(queueState());
  api.setView("queue");
  app.innerHTML = "";
  await api.onCardAction(makeSplit(true), "new-session");
  assert.equal(app.innerHTML, "");
});

test("onCardAction retry inside the failure-restore window starts clean and isn't clobbered by the stale timer", async () => {
  // Controllable timers: the harness default runs setTimeout synchronously, which would close the
  // ~3.2s failure-restore window instantly. Capture callbacks so we fire them on demand instead.
  const timers = new Map();
  let nextId = 1;
  const setTimeoutMock = (handler) => { const id = nextId++; timers.set(id, handler); return id; };
  const clearTimeoutMock = (id) => { timers.delete(id); };

  // First action POST fails (500 -> readJson throws); the retry succeeds. api/state stays pending so
  // the module-init load() can't render mid-test and pollute the assertions.
  let actionCalls = 0;
  const fetchMock = async (path) => {
    if (!String(path).includes("api/agent/action")) return new Promise(() => {});
    actionCalls += 1;
    return actionCalls === 1
      ? jsonResponse({ error: "boom" }, { ok: false, status: 500 })
      : jsonResponse({ queued: false, target: "new-session" });
  };

  const { api } = createRendererHarness({ fetch: fetchMock, setTimeout: setTimeoutMock, clearTimeout: clearTimeoutMock });

  // One stable split/button reused across both clicks (the same still-connected card being retried).
  const cls = new Set();
  const defaultLabel = '<span class="cb-label">Start review</span>';
  const main = {
    disabled: false,
    innerHTML: defaultLabel,
    classList: { add: (c) => cls.add(c), remove: (c) => cls.delete(c), contains: (c) => cls.has(c) },
  };
  const split = {
    isConnected: true,
    dataset: { kind: "review", prUrl: "https://github.com/o/r/pull/1", prRepo: "o/r", prNumber: "1" },
    querySelector: (sel) => (sel === ".cb-main" ? main : null),
  };
  // Drop any timers scheduled during module init so `timers` holds only what the actions schedule.
  timers.clear();

  // First attempt fails: the button shows the error, is re-enabled, and schedules a restore timer.
  await api.onCardAction(split, "new-session");
  assert.ok(cls.has("failed"), "first failure should mark the button .failed");
  assert.equal(main.disabled, false, "failed button is re-enabled so it can be retried");
  assert.match(main.innerHTML, /boom/);
  assert.equal(timers.size, 1, "a restore timer should be pending after the failure");

  // Retry inside the window succeeds. It must start from a clean slate: no inherited .failed styling.
  await api.onCardAction(split, "new-session");
  assert.ok(cls.has("done"), "retry success should mark the button .done");
  assert.ok(!cls.has("failed"), "retry must not inherit the prior attempt's failure styling");
  assert.match(main.innerHTML, /Requested/);

  // The stale first timer must have been cancelled; firing whatever remains must not revert the
  // retry's success label back to the default.
  for (const cb of timers.values()) { cb(); }
  assert.match(main.innerHTML, /Requested/, "a stale restore timer must not overwrite the retry's label");
  assert.ok(!cls.has("failed"));
});

test("setProgress doesn't fade the bar from a terminal SSE tick while another refresh is still in flight", () => {
  // The harness runs setTimeout synchronously, so endProgress()'s fade + reset run inline: a faded
  // bar ends with "active" removed and width "0". A non-faded bar stays "active" at width "100%".
  const cls = new Set();
  const loadbar = {
    style: { width: "" },
    classList: { add: (c) => cls.add(c), remove: (c) => cls.delete(c), contains: (c) => cls.has(c) },
  };
  const { api } = createRendererHarness({ loadbar });
  cls.clear();
  loadbar.style.width = "";

  // Two overlapping withRefresh() calls in flight: the first compute's terminal tick must NOT fade
  // the bar while the second is still fetching (the counter's "last operation settles" invariant).
  api.setRefreshInFlight(2);
  api.setProgress(1, 1);
  assert.ok(cls.has("active"), "bar must stay active while a second refresh is still in flight");
  assert.equal(loadbar.style.width, "100%");

  // Once only the last refresh remains, its terminal tick completes and fades the bar.
  cls.clear();
  loadbar.style.width = "";
  api.setRefreshInFlight(1);
  api.setProgress(1, 1);
  assert.ok(!cls.has("active"), "the last refresh's terminal tick should fade the bar");
  assert.equal(loadbar.style.width, "0");
});

test("an available background update leaves the board unchanged until it is applied", async () => {
  let stateReads = 0;
  const next = {
    dashboard: { seq: 8, marker: "complete", authenticated: false, accounts: [], message: "" },
    prefs: { autoApplyUpdates: false },
  };
  const { api } = createRendererHarness({
    fetch: async (url) => {
      if (String(url) !== "api/state") return new Promise(() => {});
      stateReads++;
      return stateReads === 1 ? new Promise(() => {}) : jsonResponse(next);
    },
  });
  api.setState({ seq: 4, marker: "visible", authenticated: false, accounts: [], message: "" });
  api.setPrefs({ autoApplyUpdates: false });
  api.onUpdateAvailable({ seq: 8, fetchedAt: "2026-08-06T00:00:00Z" });

  assert.equal(api.getState().marker, "visible");
  assert.equal(api.getUpdateAvailable().seq, 8);

  await api.applyAvailableUpdate();

  assert.equal(api.getState().marker, "complete");
  assert.equal(api.getAppliedSeq(), 8);
  assert.equal(api.getUpdateAvailable(), null);
});

test("the toolbar Auto switch persists without refreshing the board", async () => {
  let posted;
  const { api } = createRendererHarness({
    fetch: async (url, options) => {
      if (String(url) === "api/auto-apply") {
        posted = JSON.parse(options.body);
        return jsonResponse({ prefs: { autoApplyUpdates: false } });
      }
      return new Promise(() => {});
    },
  });
  api.setState({ seq: 3, marker: "visible", authenticated: false, accounts: [], message: "" });
  api.setPrefs({ autoApplyUpdates: true });

  await api.toggleAutoApply();

  assert.deepEqual(posted, { enabled: false });
  assert.equal(api.autoApplyEnabled(), false);
  assert.equal(api.getState().marker, "visible");
});

test("enabling Auto applies an update that was already waiting", async () => {
  let stateReads = 0;
  const { api } = createRendererHarness({
    fetch: async (url) => {
      if (String(url) === "api/auto-apply") {
        return jsonResponse({ prefs: { autoApplyUpdates: true } });
      }
      if (String(url) === "api/state") {
        stateReads++;
        if (stateReads === 1) return new Promise(() => {});
        return jsonResponse({
          dashboard: { seq: 9, marker: "applied", authenticated: false, accounts: [], message: "" },
          prefs: { autoApplyUpdates: true },
        });
      }
      return new Promise(() => {});
    },
  });
  api.setState({ seq: 5, marker: "visible", authenticated: false, accounts: [], message: "" });
  api.setPrefs({ autoApplyUpdates: false });
  api.onUpdateAvailable({ seq: 9 });

  await api.toggleAutoApply();

  assert.equal(api.autoApplyEnabled(), true);
  assert.equal(api.getState().marker, "applied");
  assert.equal(api.getUpdateAvailable(), null);
});

test("snapshot replay restores the pending indicator without replacing the board when Auto is off", () => {
  const { api } = createRendererHarness({ fetch: () => new Promise(() => {}) });
  api.setState({ seq: 5, marker: "visible", authenticated: false, accounts: [], message: "" });
  api.setPrefs({ autoApplyUpdates: true });

  api.onSnapshot({ seq: 9, prefs: { autoApplyUpdates: false } });

  assert.equal(api.getState().marker, "visible");
  assert.equal(api.autoApplyEnabled(), false);
  assert.equal(api.getUpdateAvailable().seq, 9);
});

test("refresh tooltip counts down to the server's next background poll", () => {
  const attributes = {};
  const refreshButton = {
    dataset: {},
    classList: classList(),
    addEventListener() {},
    setAttribute(name, value) { attributes[name] = value; },
  };
  let intervalMs;
  const { api } = createRendererHarness({
    elements: { "refresh-btn": refreshButton },
    setInterval(_handler, milliseconds) { intervalMs = milliseconds; return 1; },
  });

  api.onPollSchedule({ nextPollAt: Date.now() + 34_000 });

  assert.match(refreshButton.dataset.tooltip, /^Refresh now \(data will auto-update in 3[34]s\)$/);
  assert.equal(attributes["aria-label"], refreshButton.dataset.tooltip);
  assert.equal(intervalMs, 1000);
});

test("issueCard renders linked pull requests as separate safe new-tab links below the pills", () => {
  const { api } = createRendererHarness();
  const html = api.issueCard({
    issue: {
      repository: "microsoft/aspire",
      number: 42,
      title: "Issue title",
      url: "https://github.com/microsoft/aspire/issues/42",
      author: "octo",
      authorAvatarUrl: null,
      linkedPullRequests: [{
        repository: "microsoft/aspire",
        number: 99,
        title: "Cover single-file AppHost re-search fallback",
        url: "https://github.com/microsoft/aspire/pull/99",
        state: "OPEN",
      }, {
        repository: "microsoft/aspire",
        number: 100,
        title: "Merged implementation",
        url: "https://github.com/microsoft/aspire/pull/100",
        state: "MERGED",
      }, {
        repository: "microsoft/aspire",
        number: 101,
        title: "Closed implementation",
        url: "https://github.com/microsoft/aspire/pull/101",
        state: "CLOSED",
      }],
    },
    signals: [{ label: "Regression", tone: "danger" }],
  });

  assert.match(html, /class="card-main" href="https:\/\/github\.com\/microsoft\/aspire\/issues\/42" target="_blank" rel="noopener noreferrer"/);
  assert.match(html, /class="card-main linked-pr" href="https:\/\/github\.com\/microsoft\/aspire\/pull\/99" target="_blank" rel="noopener noreferrer"/);
  assert.match(html, /aria-label="Open pull request: Cover single-file AppHost re-search fallback"[\s\S]*linked-pr-icon open/);
  assert.match(html, /href="https:\/\/github\.com\/microsoft\/aspire\/pull\/100"[\s\S]*aria-label="Merged pull request: Merged implementation"[\s\S]*linked-pr-icon merged/);
  assert.doesNotMatch(html, /pull\/101|Closed implementation/);
  assert.doesNotMatch(html, /class="linked-prs"/);
  assert.ok(html.indexOf('class="pills"') < html.indexOf('class="card-main linked-pr"'));
});

test("openLinkedPr routes the canonical link through the in-app browser endpoint", async () => {
  let request;
  const { api } = createRendererHarness({
    fetch: async (url, options) => {
      if (String(url) === "api/open-pr") {
        request = { url: String(url), body: JSON.parse(options.body) };
        return jsonResponse({ ok: true, instanceId: "aspire-team-app-pr-microsoft-aspire-99" });
      }
      return new Promise(() => {});
    },
  });
  const link = {
    href: "https://github.com/microsoft/aspire/pull/99",
    classList: classList(),
  };

  await api.openLinkedPr(link);

  assert.deepEqual(request, {
    url: "api/open-pr",
    body: { url: "https://github.com/microsoft/aspire/pull/99" },
  });
  assert.equal(link.classList.contains("busy"), false);
});

test("signalActions detects review debt from the serialized flag when the pill is truncated", () => {
  const { api } = createRendererHarness();

  // A stacked card whose "review debt" pill was dropped by signalsFor's 4-pill cap still carries the
  // reviewDebt flag, so Address review + Discuss review must still surface (even on your own PRs).
  assert.equal(
    api.signalActions({ reviewDebt: true, pr: { isMine: true }, signals: [{ label: "released" }, { label: "regression" }] }).map((a) => a.kind).join(","),
    "review-debt,discuss-review",
  );
  // No flag and no pill -> no review-debt actions.
  assert.equal(api.signalActions({ pr: { isMine: false }, signals: [{ label: "released" }] }).length, 0);
});

test("signalActions ignores raw GitHub label pills so a repo label can't spoof a destructive action", () => {
  const { api } = createRendererHarness();

  // A repo label literally named like an action signal (kind "repo-label", set in model.mjs) must NOT
  // authorize the action; only app-computed semantic signals do.
  assert.equal(api.signalActions({ signals: [{ label: "merge conflicts", kind: "repo-label" }] }).length, 0);
  assert.equal(api.signalActions({ signals: [{ label: "CI failing", kind: "repo-label" }] }).length, 0);
  assert.equal(api.signalActions({ signals: [{ label: "3 unresolved", kind: "repo-label" }] }).length, 0);
  assert.equal(api.signalActions({ pr: { isMine: false }, signals: [{ label: "re-review", kind: "repo-label" }] }).length, 0);
  // A "review debt" label pill must not spoof Address review / Discuss review through isReviewDebtItem.
  assert.equal(api.signalActions({ pr: { isMine: false }, signals: [{ label: "review debt", kind: "repo-label" }] }).length, 0);
  assert.equal(
    api.focusCardActions({ pr: { isMine: false }, signals: [{ label: "review debt", kind: "repo-label" }] }).map((a) => a.kind).join(","),
    "test,review",
  );

  // The same labels as app-computed signals (no kind) still authorize their actions.
  assert.equal(api.signalActions({ signals: [{ label: "merge conflicts" }] }).map((a) => a.kind).join(","), "resolve-conflicts");
});

test("Health mode renders provider evidence and remains available without GitHub authentication", () => {
  const { app, api } = createRendererHarness();
  const github = {
    id: "github:github.com:microsoft/aspire-samples",
    provider: "github",
    name: "microsoft/aspire-samples",
    repository: "microsoft/aspire-samples",
    branch: "main",
    url: "https://github.com/microsoft/aspire-samples",
    state: "failing",
    latest: {
      id: "abcdef0123456789",
      at: "2026-01-08T00:00:00Z",
      actor: "dependabot[bot]",
      message: "Bump package <unsafe>",
    },
    daysSinceSuccess: 9,
    failureStreak: 7,
    canOpenRepoSession: true,
    reasons: [{
      tone: "danger",
      summary: "The failing head is a likely regression source <unsafe>.",
      url: "javascript:alert(1)",
    }],
    evidence: [{ label: "CI / build", detail: "failure & timeout", url: "https://github.com/microsoft/aspire-samples/actions" }],
  };
  const azure = {
    id: "azdo:dnceng:internal:1602",
    provider: "azure-devops",
    name: "microsoft-aspire",
    branch: "refs/heads/main",
    url: "https://dev.azure.com/dnceng/internal/_build?definitionId=1602",
    state: "degraded",
    latest: { id: 42, number: "20260108.1", at: "2026-01-08T01:00:00Z", result: "partiallySucceeded" },
    daysSinceSuccess: 1,
    failureStreak: 50,
    failureStreakLowerBound: true,
    canOpenRepoSession: false,
    reasons: [{ tone: "warning", summary: "Deployment is likely blocked upstream." }],
    evidence: [],
  };

  api.setState(healthDashboard([github, azure], {
    total: 2,
    healthy: 0,
    running: 0,
    degraded: 1,
    failing: 1,
    unavailable: 0,
    unknown: 0,
  }, false));
  api.setPrefs(rendererPrefs());
  api.render();

  assert.match(app.innerHTML, /data-mode="health"/);
  assert.match(app.innerHTML, /aria-label="Health pages"/);
  assert.match(app.innerHTML, /microsoft\/aspire-samples/);
  // Source cards (evidence and actions) render on each repository page, not the overview.
  const cards = [github, azure].map((item) => api.healthCard(item, 0, 1)).join("");
  assert.match(cards, /Failure streak<\/span><span class="v">7<\/span>/);
  assert.match(cards, /Failure streak<\/span><span class="v">50\+<\/span>/);
  assert.match(cards, /class="health-reason-banner"/);
  assert.match(cards, /likely regression source &lt;unsafe&gt;/);
  assert.doesNotMatch(cards, /<unsafe>/);
  assert.match(cards, /href="#"[^>]*>The failing head/);
  assert.match(cards, /data-kind="diagnose-health"[^>]*data-source-id="github:github\.com:microsoft\/aspire-samples"/);
  assert.match(cards, /Fix in repo/);
  assert.match(cards, /Work fix here/);
  assert.match(app.innerHTML, /class="health-drag"/);
  assert.match(app.innerHTML, /draggable="true"/);
  assert.match(app.innerHTML, /aria-label="Reorder microsoft\/aspire-samples\. Position 1 of 2\."/);
  assert.match(cards, /<details class="health-details"/);
  assert.match(cards, /class="health-details-chevron" aria-hidden="true"/);
  assert.match(cards, /class="health-metrics"/);
  assert.doesNotMatch(app.innerHTML, /No GitHub credentials detected/);
  assert.match(STYLES, /\.health-card:hover \{[\s\S]*?translateY\(-1px\)/);
  assert.match(STYLES, /\.health-unit\.dragging \{[\s\S]*?rotate\(\.35deg\)/);
  assert.match(STYLES, /\.health-drag-ghost \{[\s\S]*?var\(--shadow-floating\)/);
  assert.match(STYLES, /\.health-details\[open\] \.health-details-chevron \{ transform: rotate\(180deg\); \}/);
  assert.match(STYLES, /prefers-reduced-motion: reduce[\s\S]*?\.health-unit\.dragging/);
  assert.match(STYLES, /@media \(max-width: 470px\)[\s\S]*?button\.brand \{ display: none; \}[\s\S]*?#filters-btn \{ display: none; \}/);
});

test("Health mode groups related provider sources under one repository", () => {
  const groupId = "repository:github.com/microsoft/aspire";
  const github = {
    id: "github:github.com/microsoft/aspire",
    provider: "github",
    name: "microsoft/aspire",
    repository: "microsoft/aspire",
    host: "github.com",
    groupId,
    groupName: "microsoft/aspire",
    groupMatch: "canonical",
    branch: "main",
    url: "https://github.com/microsoft/aspire",
    state: "healthy",
    reasons: [],
    evidence: [],
  };
  const azure = {
    id: "azdo:dnceng/internal/1602",
    provider: "azure-devops",
    name: "microsoft-aspire",
    organizationName: "dnceng",
    project: "internal",
    groupId,
    groupName: "microsoft/aspire",
    groupMatch: "name",
    branch: "refs/heads/main",
    url: "https://dev.azure.com/dnceng/internal/_build?definitionId=1602",
    discovered: true,
    discovery: { kind: "azure-cli-default" },
    state: "failing",
    reasons: [],
    evidence: [],
  };
  const { app, api } = createRendererHarness();
  api.setState(healthDashboard([github, azure], {
    total: 2,
    healthy: 1,
    running: 0,
    degraded: 0,
    failing: 1,
    unavailable: 0,
    unknown: 0,
  }, true));
  api.setPrefs(rendererPrefs());

  api.render();

  const overview = app.innerHTML.slice(app.innerHTML.indexOf("What\u2019s broken"));
  assert.match(app.innerHTML, /class="health-unit ci-repo-tab" data-health-group-id="/);
  const rows = Array.from(overview.matchAll(/class="ci-lane-toggle"[^>]*>([^<]+)<\/button>/g), (match) => match[1]);
  assert.deepEqual(rows, ["microsoft-aspire"]);
  assert.match(overview, /Latest: Failing/);
  assert.match(api.healthCard(azure, 0, 1), /Azure DevOps \u00b7 dnceng\/internal/);
  assert.match(api.healthCard(azure, 0, 1), /Auto\u2011discovered/);
  assert.match(
    api.healthCard({ ...azure, discovery: { kind: "official-default" } }, 0, 1),
    /Official default/,
  );
  assert.match(app.innerHTML, /id="health-order-help">Drag or use the arrow keys to reorder repositories/);
  assert.equal((app.innerHTML.match(/data-health-drag=/g) || []).length, 1);
});

test("Health order saves optimistically and keeps the server-confirmed order", async () => {
  let request = null;
  const motionView = { classList: classList() };
  motionView.classList.add("no-motion");
  const { api } = createRendererHarness({
    querySelector: (selector) => selector === ".view" ? motionView : null,
    fetch: async (path, options) => {
      request = { path: String(path), body: JSON.parse(options.body) };
      return jsonResponse({
        dashboard: {
          ...healthDashboard([second, first], {
            total: 2,
            healthy: 1,
            running: 0,
            degraded: 0,
            failing: 1,
            unavailable: 0,
            unknown: 0,
          }, true),
          seq: 2,
        },
        prefs: { ...rendererPrefs(), healthOrder: [second.id, first.id] },
      });
    },
  });
  const first = {
    id: "github:github.com:microsoft/aspire",
    provider: "github",
    name: "microsoft/aspire",
    state: "healthy",
    reasons: [],
    evidence: [],
  };
  const second = {
    id: "azdo:dnceng:internal:1602",
    provider: "azure-devops",
    name: "Internal deployment",
    state: "failing",
    reasons: [],
    evidence: [],
  };
  api.setState({
    ...healthDashboard([first, second], {
      total: 2,
      healthy: 1,
      running: 0,
      degraded: 0,
      failing: 1,
      unavailable: 0,
      unknown: 0,
    }, true),
    seq: 1,
  });
  api.setPrefs(rendererPrefs());

  await api.commitHealthOrder([second, first], [first, second], second.id);

  assert.deepEqual(request, {
    path: "api/health/order",
    body: { order: [second.id, first.id] },
  });
  assert.deepEqual(JSON.parse(JSON.stringify(api.getState().health.items)), [second, first]);
  assert.deepEqual(JSON.parse(JSON.stringify(api.getPrefs().healthOrder)), [second.id, first.id]);
  assert.equal(motionView.classList.contains("no-motion"), false);
});

test("Health order rolls back when persistence fails", async () => {
  const first = {
    id: "github:github.com/microsoft/aspire",
    provider: "github",
    name: "microsoft/aspire",
    state: "healthy",
    reasons: [],
    evidence: [],
  };
  const second = {
    id: "azdo:dnceng:internal:1602",
    provider: "azure-devops",
    name: "Internal deployment",
    state: "failing",
    reasons: [],
    evidence: [],
  };
  const { app, api } = createRendererHarness({
    fetch: async () => jsonResponse({ error: "Preferences are read-only" }, { ok: false, status: 500 }),
  });
  api.setState({
    ...healthDashboard([first, second], {
      total: 2,
      healthy: 1,
      running: 0,
      degraded: 0,
      failing: 1,
      unavailable: 0,
      unknown: 0,
    }, true),
    seq: 1,
  });
  api.setPrefs(rendererPrefs());

  await api.commitHealthOrder([second, first], [first, second], second.id);

  assert.deepEqual(JSON.parse(JSON.stringify(api.getState().health.items)), [first, second]);
  assert.match(app.innerHTML, /Preferences are read-only/);
});

test("Health group reordering persists every related source as one contiguous unit", async () => {
  let request = null;
  const aspireGroup = "repository:github.com/microsoft/aspire";
  const docsGroup = "repository:github.com/microsoft/aspire.dev";
  const github = {
    id: "github:github.com/microsoft/aspire",
    provider: "github",
    name: "microsoft/aspire",
    groupId: aspireGroup,
    groupName: "microsoft/aspire",
    state: "healthy",
    reasons: [],
    evidence: [],
  };
  const azure = {
    id: "azdo:dnceng/internal/1602",
    provider: "azure-devops",
    name: "microsoft-aspire",
    groupId: aspireGroup,
    groupName: "microsoft/aspire",
    state: "failing",
    reasons: [],
    evidence: [],
  };
  const docs = {
    id: "github:github.com/microsoft/aspire.dev",
    provider: "github",
    name: "microsoft/aspire.dev",
    groupId: docsGroup,
    groupName: "microsoft/aspire.dev",
    state: "healthy",
    reasons: [],
    evidence: [],
  };
  const { app, api } = createRendererHarness({
    fetch: async (path, options) => {
      request = { path: String(path), body: JSON.parse(options.body) };
      return jsonResponse({ prefs: { ...rendererPrefs(), healthOrder: request.body.order } });
    },
  });
  api.setState({
    ...healthDashboard([github, azure, docs], {
      total: 3,
      healthy: 2,
      running: 0,
      degraded: 0,
      failing: 1,
      unavailable: 0,
      unknown: 0,
    }, true),
    seq: 1,
  });
  api.setPrefs(rendererPrefs());

  await api.dropHealthSource(docsGroup, aspireGroup, false);

  assert.deepEqual(request.body.order, [docs.id, github.id, azure.id]);
  assert.deepEqual(
    JSON.parse(JSON.stringify(api.getState().health.items.map((item) => item.id))),
    [docs.id, github.id, azure.id],
  );
  assert.match(app.innerHTML, /Moved microsoft\/aspire\.dev to position 1 of 2\./);
});

test("Health dragover keeps its marker stable while the pointer remains in the same drop zone", () => {
  const first = dragCard();
  const second = dragCard();
  first.dataset.healthGroupId = "first";
  second.dataset.healthGroupId = "second";
  const handle = dragHandle("first", first);
  const { api } = createRendererHarness({
    querySelectorAll: (selector) => {
      if (selector === ".health-unit" || selector === ".health-unit[data-health-group-id]") return [first, second];
      if (selector === "[data-health-drag]") return [handle];
      return [];
    },
  });

  api.wireHealthOrdering();
  handle.listeners.dragstart({
    dataTransfer: {
      effectAllowed: "",
      setData() {},
    },
  });
  const dragover = {
    clientX: 75,
    clientY: 50,
    preventDefault() {},
    dataTransfer: { dropEffect: "" },
  };
  second.listeners.dragover(dragover);
  const mutations = second.mutations;

  second.listeners.dragover(dragover);
  assert.equal(second.mutations, mutations);
  assert.equal(second.classList.has("drag-after"), true);

  second.listeners.dragover({ ...dragover, clientX: 50, clientY: 25 });
  assert.equal(second.classList.has("drag-after"), false);
  assert.equal(second.classList.has("drag-before"), true);
});

test("an equivalent order confirmation advances state without repainting the grid", () => {
  const first = {
    id: "github:github.com/microsoft/aspire",
    provider: "github",
    name: "microsoft/aspire",
    state: "healthy",
    reasons: [],
    evidence: [],
  };
  const initial = { ...healthDashboard([first], {
    total: 1,
    healthy: 1,
    running: 0,
    degraded: 0,
    failing: 0,
    unavailable: 0,
    unknown: 0,
  }, true), seq: 1 };
  const { app, api } = createRendererHarness();
  api.setState(initial);
  api.setPrefs(rendererPrefs());
  api.setHealthOrderSaving(true);
  app.innerHTML = "stable grid";

  api.applyPushedState({
    dashboard: { ...initial, seq: 2 },
    prefs: { ...rendererPrefs(), healthOrder: [first.id] },
  });

  assert.equal(app.innerHTML, "stable grid");
  assert.equal(api.getState().seq, 2);
  assert.equal(api.getAppliedSeq(), 2);
});

test("health actions post only the canonical source id to the dedicated endpoint", async () => {
  let request = null;
  const { api } = createRendererHarness({
    fetch: async (path, options) => {
      if (String(path) !== "api/health/action") return new Promise(() => {});
      request = { path: String(path), body: JSON.parse(options.body) };
      return jsonResponse({ queued: false, target: "current-session" });
    },
  });
  const classes = new Set();
  const main = {
    disabled: false,
    innerHTML: "Diagnose here",
    classList: {
      add(value) { classes.add(value); },
      remove(value) { classes.delete(value); },
      contains(value) { return classes.has(value); },
    },
  };
  const split = {
    isConnected: true,
    dataset: { kind: "diagnose-health", sourceId: "github:github.com:microsoft/aspire", doneLabel: "Requested" },
    querySelector(selector) { return selector === ".cb-main" ? main : null; },
  };

  await api.onCardAction(split, "current-session");

  assert.deepEqual(request, {
    path: "api/health/action",
    body: {
      kind: "diagnose-health",
      target: "current-session",
      source: { id: "github:github.com:microsoft/aspire" },
    },
  });
  assert.equal(classes.has("done"), true);
  assert.match(main.innerHTML, /Running in this session/);
});

test("Azure pipeline settings add and remove normalized sources without persisting credentials", async () => {
  const calls = [];
  const added = {
    id: "azdo:dnceng:internal:1602",
    name: "microsoft-aspire",
    url: "https://dev.azure.com/dnceng/internal/_build?definitionId=1602",
    branch: "refs/heads/release/13.1",
    definitionId: 1602,
  };
  const { app, api } = createRendererHarness({
    fetch: async (path, options) => {
      const endpoint = String(path);
      if (!endpoint.startsWith("api/health/pipeline/")) return new Promise(() => {});
      calls.push({ endpoint, body: JSON.parse(options.body) });
      const pipelines = endpoint.endsWith("/add") ? [added] : [];
      return jsonResponse({
        dashboard: { ...healthDashboard([], emptyHealthCounts(), true), seq: calls.length + 1 },
        prefs: { ...rendererPrefs(), azurePipelines: pipelines },
      });
    },
  });
  api.setState({ ...healthDashboard([], emptyHealthCounts(), true), seq: 1 });
  api.setPrefs(rendererPrefs());
  api.setView("settings");
  api.setPipelineDrafts(added.url, "release/13.1");

  await api.addAzurePipeline();

  assert.deepEqual(calls[0], {
    endpoint: "api/health/pipeline/add",
    body: { url: added.url, branch: "release/13.1" },
  });
  assert.equal(api.getPrefs().azurePipelines.length, 1);
  assert.equal(api.getPipelineDrafts().url, "");
  assert.equal(api.getPipelineDrafts().branch, "");
  assert.equal(api.getPipelineDrafts().error, "");
  assert.match(app.innerHTML, /microsoft-aspire/);
  assert.doesNotMatch(JSON.stringify(api.getPrefs()), /AZURE_DEVOPS_EXT_PAT|token|credential/i);

  await api.removeAzurePipeline(added.id);

  assert.deepEqual(calls[1], { endpoint: "api/health/pipeline/remove", body: { id: added.id } });
  assert.equal(api.getPrefs().azurePipelines.length, 0);
});

test("invalid Azure pipeline settings keep the draft and show the provider validation error", async () => {
  const { app, api } = createRendererHarness({
    fetch: async (path) => String(path) === "api/health/pipeline/add"
      ? jsonResponse({ error: "Only Azure DevOps pipeline or build URLs are supported" }, { ok: false, status: 400 })
      : new Promise(() => {}),
  });
  api.setState({ ...healthDashboard([], emptyHealthCounts(), true), seq: 1 });
  api.setPrefs(rendererPrefs());
  api.setView("settings");
  api.setPipelineDrafts("https://example.com/build/1", "");

  await api.addAzurePipeline();

  assert.equal(api.getPipelineDrafts().url, "https://example.com/build/1");
  assert.equal(api.getPipelineDrafts().branch, "");
  assert.equal(api.getPipelineDrafts().error, "Only Azure DevOps pipeline or build URLs are supported");
  assert.match(app.innerHTML, /Only Azure DevOps pipeline or build URLs are supported/);
  assert.match(app.innerHTML, /value="https:\/\/example\.com\/build\/1"/);
});

test("Azure pipeline mutations preserve unsaved settings fields across renders", async () => {
  const elements = {
    "release-input": { value: "13.4-preview" },
    "s-drafts": { checked: true },
    "s-detached": { checked: true },
    "n-review": { checked: false },
    "n-ready": { checked: true },
    "n-changes": { checked: false },
    "n-ci": { checked: false },
  };
  const resetToPersistedValues = () => {
    elements["release-input"].value = "13.1";
    elements["s-drafts"].checked = false;
    elements["s-detached"].checked = false;
    elements["n-review"].checked = true;
    elements["n-ready"].checked = false;
    elements["n-changes"].checked = true;
    elements["n-ci"].checked = true;
  };
  const app = {
    html: "",
    get innerHTML() { return this.html; },
    set innerHTML(value) {
      this.html = value;
      if (value.includes("<h2>Settings</h2>")) resetToPersistedValues();
    },
    removeAttribute() {},
    classList: classList(),
  };
  const added = {
    id: "azdo:dnceng:internal:1602",
    name: "microsoft-aspire",
    url: "https://dev.azure.com/dnceng/internal/_build?definitionId=1602",
    branch: "refs/heads/release/13.1",
    definitionId: 1602,
  };
  const { api } = createRendererHarness({
    app,
    elements,
    fetch: async (path) => String(path) === "api/health/pipeline/add"
      ? jsonResponse({
          dashboard: { ...healthDashboard([], emptyHealthCounts(), true), seq: 2 },
          prefs: { ...rendererPrefs(), azurePipelines: [added] },
        })
      : new Promise(() => {}),
  });
  api.setState({ ...healthDashboard([], emptyHealthCounts(), true), seq: 1 });
  api.setPrefs(rendererPrefs());
  api.setView("settings");
  api.setPipelineDrafts(added.url, "");

  await api.addAzurePipeline();

  assert.equal(elements["release-input"].value, "13.4-preview");
  assert.equal(elements["s-drafts"].checked, true);
  assert.equal(elements["s-detached"].checked, true);
  assert.equal(elements["n-review"].checked, false);
  assert.equal(elements["n-ready"].checked, true);
  assert.equal(elements["n-changes"].checked, false);
  assert.equal(elements["n-ci"].checked, false);
});

test("settings render the detached opt-in and save its selected value", async () => {
  let request;
  const { app, api } = createRendererHarness({
    elements: {
      "release-input": { value: "13.5" },
      "s-drafts": { checked: false },
      "s-detached": { checked: true },
      "n-review": { checked: true },
      "n-ready": { checked: true },
      "n-changes": { checked: false },
      "n-ci": { checked: true },
    },
    fetch: async (path, options) => {
      if (String(path) !== "api/prefs") return new Promise(() => {});
      request = { path: String(path), body: JSON.parse(options.body) };
      return jsonResponse({ dashboard: healthDashboard([], emptyHealthCounts(), true), prefs: rendererPrefs() });
    },
  });
  api.setState(healthDashboard([], emptyHealthCounts(), true));
  api.setPrefs(rendererPrefs());
  api.setView("settings");
  api.render();
  assert.match(app.innerHTML, /Create detached sessions/);
  assert.match(app.innerHTML, /id="s-detached"/);
  for (const [id, title] of [
    ["s-drafts", "Show draft PRs"],
    ["s-detached", "Create detached sessions"],
    ["n-review", "Review requested"],
    ["n-ready", "Your PR is ready to merge"],
    ["n-changes", "Changes requested on your PR"],
    ["n-ci", "CI failing on your PR"],
  ]) {
    assert.ok(app.innerHTML.includes('<span class="tl" id="' + id + '-label">' + title + "</span>"));
    assert.match(app.innerHTML, new RegExp('<input type="checkbox" id="' + id + '" aria-labelledby="' + id + '-label"'));
  }
  assert.match(app.innerHTML, /id="s-detached" aria-labelledby="s-detached-label"  \/>/);
  assert.match(app.innerHTML, /do not report back here/);
  assert.match(app.innerHTML, /association is not guaranteed/);
  await api.saveSettings();
  assert.deepEqual(request, {
    path: "api/prefs",
    body: {
      release: "13.5",
      showDrafts: false,
      detachedSessions: true,
      notifications: { reviewRequested: true, readyToMerge: true, changesRequested: false, ciFailing: true },
    },
  });
});

test("settings Enter shortcut leaves interactive controls to their native actions", () => {
  const source = APP_JS.match(/function isSettingsSaveShortcut\(event\) \{[\s\S]*?\n\}/)?.[0];
  assert.ok(source);
  const isSettingsSaveShortcut = vm.runInNewContext(`(${source})`);

  assert.equal(isSettingsSaveShortcut({ key: "Enter", target: { tagName: "BUTTON", id: "pipeline-add-btn" } }), false);
  assert.equal(isSettingsSaveShortcut({ key: "Enter", target: { tagName: "BUTTON", className: "pipeline-remove" } }), false);
  assert.equal(isSettingsSaveShortcut({ key: "Enter", target: { tagName: "INPUT", id: "release-input" } }), true);
});

test("turning Health off skips report reads and a cached report cannot appear without its repository", async () => {
  const requests = [];
  const timers = [];
  const repository = "microsoft/aspire";
  const { app, api } = createRendererHarness({
    setTimeout(handler) { timers.push(handler); return timers.length; },
    fetch: async (path) => {
      requests.push(path);
      if (path !== "api/ci-report") return new Promise(() => {});
      return jsonResponse({
        config: { repositories: {} },
        repositories: { [repository]: { report: { repository, cutoff: "2026-12-14T21:01:00Z", lanes: [] } } },
      });
    },
  });
  api.setState(healthDashboard([], emptyHealthCounts(), true));
  api.setPrefs({ ...rendererPrefs(), healthRefresh: "automatic" });
  api.render();
  api.setPrefs({ ...rendererPrefs(), healthRefresh: "off" });
  api.render();
  await Promise.all(timers.splice(0).map((fn) => fn()));
  assert.match(app.innerHTML, /Health is turned off\. Open Settings/);
  assert.doesNotMatch(app.innerHTML, /id="refresh-btn"/);
  assert.deepEqual(requests.filter((path) => path.startsWith("api/ci-report")), []);

  api.setPrefs({ ...rendererPrefs(), healthRefresh: "manual" });
  api.setState({ mode: "health", authenticated: false, message: "No cached Health results." });
  api.render();
  await Promise.all(timers.splice(0).map((fn) => fn()));
  assert.match(app.innerHTML, /id="refresh-btn"/);
  assert.match(app.innerHTML, /No cached Health results/);
  assert.doesNotMatch(app.innerHTML, /<h2>microsoft\/aspire<\/h2>|Latest source status|Cached CI reports/);
  assert.deepEqual(requests.filter((path) => path.startsWith("api/ci-report")), ["api/ci-report"]);
});

function reviewDashboard(count) {
  const items = Array.from({ length: count }, (_, index) => ({
    queuePosition: index + 1,
    pr: { number: index + 1, title: `PR ${index + 1}`, url: `https://github.com/microsoft/aspire/pull/${index + 1}`, repository: "microsoft/aspire", author: "davidfowl", review: { state: "waiting" } },
    signals: [],
  }));
  return {
    authenticated: true, mode: "review", accounts: [], activeAccounts: [], notifications: [],
    repos: ["microsoft/aspire"], counts: {}, errors: [],
    attention: { focus: items.slice(0, 10), focusRemainder: items.slice(10), focusTotal: count, forMe: [], focusExclusions: [], buckets: [] },
  };
}

test("watched snapshot lanes survive a missing live GitHub Health item, but not unwatching Aspire", () => {
  const { app, api } = createRendererHarness({ setTimeout: () => 1 });
  const repository = "microsoft/aspire";
  const groupId = "repository:github.com/" + repository;
  const source = { id: "azdo:dnceng/internal/42", provider: "azure-devops", name: "Custom pipeline",
    groupId, groupName: repository, state: "healthy" };
  api.setState(healthDashboard([source], { ...emptyHealthCounts(), total: 1 }, true));
  const watched = { ...rendererPrefs(), healthRefresh: "manual",
    accounts: { "acct:github.com/octo": { repos: [repository], active: true } } };
  api.setPrefs(watched);
  api.applyCiReport({
    config: { repositories: { [repository]: { collection: "full" } } },
    repositories: { [repository]: { report: { cutoff: "2026-12-14T17:00:00Z", lanes: [{
      id: "github-ci-main", label: "GitHub CI — main", critical: true, group: "Main", tone: "danger",
      current: null, runs: [
        { initial: "failure", failedTests: 2, failedTestsLowerBound: true, at: "2026-12-14T09:00:00Z" },
        { initial: "failure", failedTests: 2, at: "2026-12-14T10:00:00Z" },
      ],
      overview: { broken: true, window: "Latest observed first try", evaluated: 1, passed: 0 },
    }] } } },
  });
  api.render();
  assert.match(app.innerHTML, /What’s broken[\s\S]*GitHub CI — main/);
  api.openHealthPage(groupId, "github-ci-main");
  assert.match(app.innerHTML, /data-lane-detail="github-ci-main"/);
  assert.deepEqual(app.innerHTML.match(/Failed · (?:at least )?2 failed tests in published evidence/g), [
    "Failed · 2 failed tests in published evidence",
    "Failed · at least 2 failed tests in published evidence",
  ]);
  assert.match(app.innerHTML, /Latest source runs[\s\S]*Custom pipeline/);
  api.setPrefs({ ...watched, accounts: {} });
  api.render();
  assert.doesNotMatch(app.innerHTML, /GitHub CI — main/);
});

test("repository pages keep the latest GitHub source actions alongside its rolling lane", () => {
  const { app, api } = createRendererHarness({ setTimeout: () => 1 });
  const repository = "microsoft/aspire";
  const groupId = "repository:github.com/" + repository;
  const id = "github:github.com/" + repository;
  api.setState(healthDashboard([{ id, repository, groupId, groupName: repository, provider: "github",
    branch: "main", state: "healthy", canOpenRepoSession: true }], { ...emptyHealthCounts(), total: 1 }, true));
  api.applyCiReport({
    config: { repositories: { [repository]: { collection: "full" } } },
    repositories: { [repository]: { report: { repository, lanes: [{
      id: "github-ci-main", label: "GitHub CI — main", critical: true, group: "Main", tone: "success",
    }] } } },
  });
  api.openHealthPage(groupId);
  assert.match(app.innerHTML, /data-ci-lane="github-ci-main"/);
  for (const kind of ["diagnose-health", "fix-health"]) {
    assert.ok(app.innerHTML.includes(`data-kind="${kind}" data-source-id="${id}"`));
  }
});

function rendererPrefs() {
  return {
    mode: "health",
    release: "13.1",
    showDrafts: false,
    layout: "grid",
    layoutRevision: 0,
    azurePipelines: [],
    notifications: {
      assigned: true,
      reviewRequested: true,
      mention: true,
      changesRequested: true,
      ciFailing: true,
    },
  };
}

function emptyHealthCounts() {
  return { total: 0, healthy: 0, running: 0, degraded: 0, failing: 0, unavailable: 0, unknown: 0 };
}

function countingApp() {
  return {
    html: "",
    renders: 0,
    get innerHTML() { return this.html; },
    set innerHTML(value) { this.html = value; this.renders++; },
    removeAttribute() {},
    classList: classList(),
  };
}

function healthDashboard(items, counts, authenticated) {
  return {
    authenticated,
    viewer: authenticated ? "octo" : null,
    mode: "health",
    accounts: [],
    activeAccounts: [],
    notifications: [],
    repos: [],
    lanes: [],
    health: { items, counts },
    counts,
    errors: [],
    fetchedAt: "2026-01-08T02:00:00Z",
  };
}

function createRendererHarness(overrides = {}) {
  const events = {};
  const addEventListener = (type, handler) => { (events[type] ??= []).push(handler); };
  const elements = {
    "load-errbar": { hidden: true },
    "load-errbar-message": { textContent: "" },
    "load-errbar-dismiss": { addEventListener(type, handler) { if (type === "click") this.click = handler; } },
    ...overrides.elements,
  };
  const app = overrides.app ?? {
    innerHTML: "",
    removeAttribute() {},
    classList: classList(),
  };
  const document = {
    documentElement: { clientWidth: 800, clientHeight: 600 },
    activeElement: null,
    getElementById(id) {
      if (id === "app") return app;
      if (id === "loadbar") return overrides.loadbar ?? null;
      return elements[id] ?? null;
    },
    querySelector: overrides.querySelector ?? (() => null),
    querySelectorAll: overrides.querySelectorAll ?? (() => []),
    addEventListener,
  };
  const sandbox = {
    agentActions: overrides.agentActions ?? { available: true, reason: null },
    document,
    window: { CSS: { escape: cssEscape }, addEventListener },
    CSS: { escape: cssEscape },
    EventSource: function () { throw new Error("disabled"); },
    ResizeObserver: undefined,
    requestAnimationFrame(handler) { handler(); },
    fetch: overrides.fetch ?? (async () => jsonResponse({ dashboard: null, prefs: null })),
    setTimeout: overrides.setTimeout ?? ((handler) => { handler(); return 1; }),
    clearTimeout: overrides.clearTimeout ?? (() => {}),
    URL,
    Date: overrides.Date ?? Date,
    setInterval: overrides.setInterval ?? (() => 1),
    clearInterval: overrides.clearInterval ?? (() => {}),
    console,
  };

  vm.runInNewContext(`${APP_JS}\n;globalThis.__test = {\n  render,\n  layoutGrids,\n  withRefresh,\n  load,\n  loadSettingsPrefs,\n  rescanAccounts,\n  onCardAction,\n  applyPushedState,\n  onUpdateAvailable,\n  onPreferences,\n  onSnapshot,\n  onPollSchedule,\n  applyAvailableUpdate,\n  toggleAutoApply,\n  autoApplyEnabled,\n  openLinkedPr,\n  deleteRepo,\n  persistAccountRepos,\n  draftReposByAcct,\n  editingByAcct,\n  forYouCardActions,\n  focusCardActions,\n  laneCardActions,\n  signalActions,\n  mergeActions,\n  queuePanel,\n  cardActionBtn,\n  issueCard,\n  healthCard,\n  healthView,\n  healthRepositoryGroups,\n  openHealthPage,\n  applyCiReport,\n  refreshCiReports,\n  pipelineEditorHtml,\n  addAzurePipeline,\n  removeAzurePipeline,\n  commitHealthOrder,\n  moveHealthSource,\n  dropHealthSource,\n  setHealthDropMarker,\n  wireHealthOrdering,\n  actionKey,\n  inflightActions,\n  setProgress,\n  setState(value) { state = value; },\n  getState() { return state; },\n  getAppliedSeq() { return lastAppliedSeq; },\n  getUpdateAvailable() { return updateAvailable; },\n  setPrefs(value) { prefs = value; },\n  getPrefs() { return prefs; },\n  setHealthOrderSaving(value) { healthOrderSaving = !!value; },\n  setPipelineDrafts(url, branch) { pipelineUrlDraft = url; pipelineBranchDraft = branch; },\n  getPipelineDrafts() { return { url: pipelineUrlDraft, branch: pipelineBranchDraft, error: pipelineError }; },\n  setView(value) { view = value; },\n  setRefreshing(value) { refreshing = !!value; },\n  setRefreshInFlight(value) { refreshInFlight = value; },\n  setLoadError(value) { loadError = value; },\n  getLoadError() { return loadError; },\n};`, sandbox);

  sandbox.__test.saveSettings = vm.runInNewContext("saveSettings", sandbox);
  Object.assign(sandbox.__test, vm.runInNewContext("({ signalExplanation, prCard, pill, setLayout, setMode, goView, collapsedLanes, generateCiReport, onPreferences, loadCiReport, applyAvailableUpdate })", sandbox));
  return { app, api: sandbox.__test, events, document, elements };
}

function dragCard() {
  const classes = new Set();
  const card = {
    dataset: {},
    listeners: {},
    mutations: 0,
    addEventListener(event, handler) { this.listeners[event] = handler; },
    getBoundingClientRect() { return { left: 0, top: 0, width: 100, height: 100 }; },
    classList: {
      add(...values) {
        for (const value of values) classes.add(value);
        this.owner.mutations++;
      },
      remove(...values) {
        for (const value of values) classes.delete(value);
        this.owner.mutations++;
      },
      contains(value) { return classes.has(value); },
      has(value) { return classes.has(value); },
      owner: null,
    },
  };
  card.classList.owner = card;
  return card;
}

function dragHandle(id, card) {
  return {
    dataset: { healthDrag: id },
    listeners: {},
    addEventListener(event, handler) { this.listeners[event] = handler; },
    setAttribute() {},
    removeAttribute() {},
    closest() { return card; },
  };
}

test("cb-menu keyboard model lets Tab traverse out of the menu instead of trapping focus", () => {
  // Escape still cancels the default and returns focus to the caret (menu-button pattern).
  assert.match(APP_JS, /e\.key === "Escape"\)\s*\{\s*e\.preventDefault\(\);\s*closeCbMenus\(\);\s*caret\.focus\(\);/);
  // Tab has its own branch that closes the menu and re-anchors on the caret, but must NOT call
  // preventDefault so the browser's native Tab moves focus to the next element rather than
  // trapping the keyboard user inside the portaled menu.
  const tabBranch = APP_JS.match(/e\.key === "Tab"\)\s*\{([^}]*)\}/);
  assert.ok(tabBranch, "expected a dedicated Tab keydown branch");
  assert.match(tabBranch[1], /closeCbMenus\(\)/);
  assert.doesNotMatch(tabBranch[1], /preventDefault/);
  // The old combined branch that trapped Tab alongside Escape is gone.
  assert.doesNotMatch(APP_JS, /"Escape" \|\| e\.key === "Tab"/);
});

function jsonResponse(body, options = {}) {
  return {
    ok: options.ok ?? true,
    status: options.status ?? 200,
    statusText: options.statusText ?? "OK",
    json: async () => body,
  };
}

function errorElement() {
  const classes = new Set();
  return {
    textContent: "",
    classList: {
      add(name) { classes.add(name); },
      remove(name) { classes.delete(name); },
      has(name) { return classes.has(name); },
    },
  };
}

function classList() {
  const classes = new Set();
  return {
    add(name) { classes.add(name); },
    remove(name) { classes.delete(name); },
    toggle(name, on) { if (on) classes.add(name); else classes.delete(name); },
    contains(name) { return classes.has(name); },
  };
}

function cssEscape(value) {
  return String(value).replace(/[^a-zA-Z0-9_-]/g, (ch) => `\\${ch}`);
}

test("Health footer shows compact data ages, exact timestamps, and refresh problems", () => {
  const now = Date.parse("2026-12-14T23:00:00Z");
  const { app, api } = createRendererHarness({ Date: class extends Date { static now() { return now; } } });
  const repository = "microsoft/aspire";
  const item = { id: "github:github.com/" + repository, provider: "github", name: repository,
    repository, url: "https://github.com/" + repository, branch: "main", state: "healthy",
    groupId: "repo:aspire", groupName: repository };
  api.setState(healthDashboard([item], { ...emptyHealthCounts(), total: 1 }, true));
  const footer = (entry) => {
    api.applyCiReport({
      config: { repositories: { [repository]: { collection: "full", critical: [] } } },
      repositories: { [repository]: entry },
    });
    api.render();
    assert.ok(app.innerHTML.indexOf("What\u2019s broken") < app.innerHTML.indexOf('id="ci-fresh"'));
    return app.innerHTML.match(/<p class="ci-fresh"[^>]*>([\s\S]*?)<\/p>/)[1];
  };
  const report = (cutoff) => ({ report: { repository, audit: "a", auditDir: "/runs/a", cutoff, renderedAt: cutoff, lanes: [] } });

  const recent = footer(report("2026-12-14T22:58:00Z"));
  assert.match(recent, /<span class="" title="GitHub: .+ ET">GitHub 2m ago<\/span>/);
  assert.match(app.innerHTML, /<\/nav><span class="ci-age"[^>]*><span class="" title="[^"]+">Updated 2m ago<\/span>/);

  const age = report("2026-12-14T22:00:00Z");
  age.report.azureCutoff = age.report.cutoff;
  age.report.cutoff = "2026-12-14T20:00:00Z";
  assert.match(footer(age), /<span class=""[^>]*>GitHub 3h ago · Azure 1h ago<\/span>/);
  assert.match(app.innerHTML, /id="ci-age"[^>]*><span class=""[^>]*>Updated 1h ago<\/span>/);
  api.openHealthPage("repo:aspire");
  assert.match(app.innerHTML, /<div class="ci-alerts" id="ci-alerts"><\/div>/);
  age.report.renderedAt = "2026-12-14T21:59:59.999Z";
  api.openHealthPage("");
  assert.match(footer(age), /<span class="ci-age-old"[^>]*>GitHub 3h ago · Azure 1h ago<\/span>/);
  assert.match(app.innerHTML, /id="ci-age"[^>]*><span class="ci-age-old"[^>]*>Updated 1h ago<\/span>/);
  api.openHealthPage("repo:aspire");
  assert.match(app.innerHTML, /<div class="ci-alerts" id="ci-alerts"><\/div>/);
  api.openHealthPage("");

  assert.match(footer({ ...report("2026-12-14T21:01:00Z"), generation: { running: true } }), /refreshing CI data/);
  assert.match(app.innerHTML, /id="ci-age"[^>]*><span[^>]*>Updating…<\/span>/);
  const unavailable = report("2026-12-14T21:01:00Z");
  unavailable.report.azureAccess = { reason: "sign_in_required" };
  assert.match(footer(unavailable), />GitHub [^<]+ ago<\/span> · <span class="ci-fresh-old">No Azure DevOps access \(Azure CLI sign-in required\)<\/span>/);
  delete unavailable.report.azureAccess;
  unavailable.report.azureCutoff = "2026-12-14T22:00:00Z";
  assert.match(footer(unavailable), /title="GitHub: .+ ET · Azure: .+ ET">GitHub [^<]+ ago · Azure [^<]+ ago<\/span>/);
  assert.match(app.innerHTML, /id="ci-age"[^>]*><span[^>]* title="GitHub: [^"]+ ET · Azure: [^"]+ ET">Updated /);
});

test("Health toolbar retries a recent credential failure or GitHub-only report immediately", async () => {
  const repository = "microsoft/aspire";
  const item = { id: "github:github.com/" + repository, provider: "github", name: repository,
    repository, url: "https://github.com/" + repository, branch: "main", state: "healthy",
    groupId: "repo:aspire", groupName: repository };
  const now = new Date().toISOString();
  const report = { repository, audit: "a", auditDir: "/runs/a", cutoff: now, renderedAt: now, lanes: [] };
  const data = (last, azureAccess) => ({
    config: { repositories: { [repository]: { collection: "full", critical: [] } } },
    repositories: { [repository]: { report: { ...report, azureAccess }, generation: { running: false, last } } },
  });
  let posts = 0;
  const { api } = createRendererHarness({
    setTimeout: () => 1,
    fetch: async (url, options) => {
      if (String(url) === "api/state") return new Promise(() => {});
      if (options?.method === "POST") posts++;
      return jsonResponse(data({ ok: true, finishedAt: now }));
    },
  });
  api.setState(healthDashboard([item], { ...emptyHealthCounts(), total: 1 }, true));
  api.setView("queue");
  api.applyCiReport(data({ ok: false, code: "azdo_auth_required", message: "Sign in", finishedAt: now }));
  await api.refreshCiReports();
  assert.equal(posts, 1);
  await api.refreshCiReports();
  assert.equal(posts, 2);
  api.applyCiReport(data({ ok: true, finishedAt: now }, { reason: "sign_in_required" }));
  await api.refreshCiReports();
  assert.equal(posts, 3);
});

test("manual toolbar discovers a newly watched report and checks snapshots during collection", async () => {
  const repository = "microsoft/aspire";
  const calls = [];
  const data = { repositories: { [repository]: { generation: { running: true, checking: false, collecting: true } } } };
  const { api } = createRendererHarness({
    setTimeout: () => 1,
    async fetch(path, options) {
      if (path === "api/state") return new Promise(() => {});
      calls.push([path, options?.body && JSON.parse(options.body)]);
      return jsonResponse(data);
    },
  });
  api.setState(healthDashboard([], emptyHealthCounts(), true));
  api.setView("queue");
  api.setPrefs({ ...rendererPrefs(), healthRefresh: "manual" });
  api.applyCiReport({ repositories: {} });
  await api.refreshCiReports();
  assert.deepEqual(calls, [
    ["api/ci-report", undefined],
    ["api/ci-report/generate", { repository, toolbarRefresh: true }],
  ]);
});

test("Reopening Health rereads a cached report without starting generation", async () => {
  const calls = [];
  const timers = [];
  const { api } = createRendererHarness({
    setTimeout: (handler) => { timers.push(handler); return timers.length; },
    fetch: async (url, options) => {
      if (String(url) === "api/state") return new Promise(() => {});
      calls.push([url, options?.method ?? "GET"]);
      return jsonResponse({ repositories: {} });
    },
  });
  api.setState(healthDashboard([], emptyHealthCounts(), true));
  api.setView("queue");
  api.applyCiReport({ repositories: {} });
  for (const handler of timers.splice(0).filter((handler) => handler.name === "openCiReport")) {
    await handler();
  }
  calls.length = 0;
  api.goView("accounts");
  api.goView("queue");
  for (const handler of timers.filter((handler) => handler.name === "openCiReport")) {
    await handler();
  }
  assert.deepEqual(calls.filter(([url]) => url.startsWith("api/ci-report")), [["api/ci-report", "GET"]]);
});

test("Manual Health applies its acknowledged generation after a delayed pre-refresh read", async () => {
  const repository = "microsoft/aspire";
  const cutoff = "2026-12-14T12:00:00Z";
  const data = (audit, generation) => ({ repositories: {
    [repository]: { report: { audit, cutoff, repository, lanes: [] }, generation },
  } });
  const idle = data("old", { running: false, last: { ok: true, audit: "old" } });
  const done = data("new", { running: false, last: { ok: true, audit: "new" } });
  const timers = new Map();
  let nextTimer = 0;
  let releaseRead;
  let gets = 0;
  const delayed = new Promise((resolve) => { releaseRead = resolve; });
  const { app, api } = createRendererHarness({
    setTimeout(handler, delay) { timers.set(++nextTimer, { handler, delay }); return nextTimer; },
    clearTimeout(id) { timers.delete(id); },
    async fetch(path, options) {
      assert.match(path, /^api\/ci-report/);
      if (options?.method === "POST") return jsonResponse(data("old", { running: true, audit: "new" }));
      return ++gets === 1 ? delayed : jsonResponse(done);
    },
  });
  api.setState(healthDashboard([], emptyHealthCounts(), true));
  api.setPrefs({ ...rendererPrefs(), healthRefresh: "manual", autoApplyUpdates: false });
  api.applyCiReport(idle);
  const read = api.loadCiReport();
  await api.generateCiReport(repository, true);
  releaseRead(jsonResponse(idle));
  await read;
  assert.match(app.innerHTML, /Updating…/);
  const poll = [...timers.values()].find(({ delay }) => delay === 5000);
  assert.ok(poll, "the delayed read must not cancel polling");
  await poll.handler();
  assert.doesNotMatch(app.innerHTML, /Updating…/);
  assert.match(app.innerHTML, /id="apply-update-btn"[^>]*hidden/);
  assert.equal(gets, 2);
});

test("manual snapshot and collection results both apply while Auto is paused", async () => {
  const repository = "microsoft/aspire";
  const data = (revision, generation) => ({ repositories: {
    [repository]: { report: { audit: revision, cutoff: "2026-12-14T12:00:00Z", repository, lanes: [] }, generation },
  } });
  const responses = [
    data("old", { running: true, audit: "local", collectionAudit: "local" }),
    data("old", { running: true, audit: "check", collectionAudit: "local" }),
    data("published", { running: true, audit: "local", collectionAudit: "local", last: { ok: true, audit: "check" } }),
    data("collected", { running: false, last: { ok: true, audit: "check" }, lastCollection: { audit: "local" } }),
  ];
  const { app, api } = createRendererHarness({
    setTimeout: () => 1,
    async fetch(path) {
      if (path === "api/state") return new Promise(() => {});
      return jsonResponse(responses.shift());
    },
  });
  api.setState(healthDashboard([], emptyHealthCounts(), true));
  api.setPrefs({ ...rendererPrefs(), healthRefresh: "manual", autoApplyUpdates: false });
  api.applyCiReport(data("old", { running: false }));
  await api.generateCiReport(repository, true);
  await api.generateCiReport(repository, true);
  await api.loadCiReport();
  assert.match(app.innerHTML, /id="apply-update-btn"[^>]*hidden/);
  await api.loadCiReport();
  assert.match(app.innerHTML, /id="apply-update-btn"[^>]*hidden/);
  assert.deepEqual(responses, []);
});

test("Idle Manual Health ages a report without fetching or rerendering", () => {
  const cutoff = "2026-12-14T12:00:00Z";
  let now = Date.parse(cutoff) + 3600000;
  const repository = "microsoft/aspire";
  const intervals = new Map();
  let nextInterval = 0;
  const age = { innerHTML: "" };
  let reads = 0;
  const { app, api } = createRendererHarness({
    app: countingApp(), elements: { "ci-age": age },
    Date: class extends Date { static now() { return now; } },
    setTimeout() { return 1; },
    setInterval(handler) { intervals.set(++nextInterval, handler); return nextInterval; },
    clearInterval(id) { intervals.delete(id); },
    async fetch() { reads++; return jsonResponse({}); },
  });
  api.setState(healthDashboard([], emptyHealthCounts(), true));
  api.setPrefs({ ...rendererPrefs(), healthRefresh: "manual", autoApplyUpdates: false });
  api.applyCiReport({ repositories: { [repository]: { report: { repository, cutoff, lanes: [] } } } });
  assert.match(age.innerHTML, /<span class=""[^>]*>Updated 1h ago/);
  const renders = app.renders;
  const readsBefore = reads;
  now++;
  for (const tick of intervals.values()) tick();
  assert.match(age.innerHTML, /class="ci-age-old"/);
  assert.equal(reads, readsBefore);
  assert.equal(app.renders, renders);
  api.goView("accounts");
  assert.equal(intervals.size, 0);
});

for (const automatic of [true, false]) {
  test(`toolbar top-up waits for a pending ${automatic ? "automatic" : "repository-page"} check and is sent once`, async () => {
    const repository = "microsoft/aspire";
    const posts = [];
    let finishCheck;
    const data = { repositories: { [repository]: { generation: {} } } };
    const { api } = createRendererHarness({
      setTimeout: () => 1,
      async fetch(path, options) {
        assert.equal(path, "api/ci-report/generate");
        const body = JSON.parse(options.body);
        posts.push(body);
        if (!body.toolbarRefresh) await new Promise((resolve) => { finishCheck = resolve; });
        return jsonResponse(data);
      },
    });
    api.setState(healthDashboard([], emptyHealthCounts(), true));
    api.setView("queue");
    api.setPrefs({ ...rendererPrefs(), healthRefresh: "automatic" });
    api.applyCiReport(data);
    const check = api.generateCiReport(repository, false, automatic);
    const manual = api.refreshCiReports();
    const duplicate = api.refreshCiReports();
    assert.equal(posts.length, 1);
    finishCheck();
    await Promise.all([check, manual, duplicate]);
    assert.deepEqual(posts, [
      { repository, toolbarRefresh: false, ...(automatic ? { automatic } : {}) },
      { repository, toolbarRefresh: true },
    ]);
  });
}

test("Opening automatic Health refreshes a stale report and waits ten minutes after failure", async () => {
  const timers = new Map();
  let nextTimer = 0;
  let posts = 0;
  const repository = "microsoft/aspire";
  const stale = new Date(Date.now() - 12 * 86400000).toISOString();
  const report = { repository, cutoff: stale, renderedAt: stale, lanes: [] };
  const { api } = createRendererHarness({
    setTimeout(handler, delay) { timers.set(++nextTimer, { handler, delay }); return nextTimer; },
    clearTimeout(id) { timers.delete(id); },
    async fetch(path, options) {
      if (path === "api/ci-report/generate") {
        assert.deepEqual(JSON.parse(options.body), { repository, toolbarRefresh: false, automatic: true });
        posts++;
      } else {
        assert.equal(path, "api/ci-report");
      }
      return jsonResponse({ repositories: { [repository]: { report, generation: posts
        ? { running: false, last: { ok: false, finishedAt: new Date().toISOString() } } : {} } } });
    },
  });

  test("a lane on a snapshot-only repository page expands and shows its latest timeout", () => {
    const repository = "microsoft/aspire";
    const lane = { id: "github-ci-main", label: "GitHub CI — main", group: "Main", tone: "warning",
      daily: [], runs: [], buildNotes: { latest: { at: "2026-12-14T12:00:00Z", final: "timed_out" } } };
    let click, detail, expanded;
    const row = {
      addEventListener(type, handler) { if (type === "click") click = handler; },
      querySelector() { return button; },
      insertAdjacentHTML(position, html) { assert.equal(position, "afterend"); detail = html; },
    };
    const button = {
      dataset: { ciLane: lane.id }, closest: () => row,
      setAttribute(name, value) { assert.equal(name, "aria-expanded"); expanded = value; },
    };
    const { app, api } = createRendererHarness({
      setTimeout: () => 1,
      querySelectorAll: (selector) => selector === ".ci-lane-row" ? [row] : [],
    });
    api.setState(healthDashboard([], emptyHealthCounts(), true));
    api.setView("queue");
    api.applyCiReport({
      config: { repositories: { [repository]: { collection: "full", critical: [] } } },
      repositories: { [repository]: { report: { audit: "snapshot", lanes: [lane] } } },
    });
    api.openHealthPage("repository:github.com/" + repository);
    assert.match(app.innerHTML, /data-ci-lane="github-ci-main" aria-expanded="false"/);
    click({ target: row });
    assert.equal(expanded, "true");
    assert.match(detail, /Latest completed outcome: .*Timed out/);
  });

  api.setState(healthDashboard([], emptyHealthCounts(), true));
  api.setPrefs({ ...rendererPrefs(), healthRefresh: "automatic" });
  api.render();
  await [...timers.values()].find(({ handler }) => handler.name === "openCiReport").handler();
  assert.equal(posts, 1);
  const tick = [...timers.values()].find(({ delay }) => delay === 600000);
  assert.ok(tick);
  await tick.handler();
  assert.equal(posts, 1);
  api.goView("accounts");
  await tick.handler();
  assert.equal(posts, 1);
});

test("Paused Health queues a new report and a preference change restarts refresh", async () => {
  const timers = new Map();
  let nextTimer = 0;
  let posts = 0;
  const repository = "microsoft/aspire";
  const stale = new Date(Date.now() - 12 * 86400000).toISOString();
  const reports = (audit) => ({ repositories: {
    [repository]: { report: { audit, repository, cutoff: stale, renderedAt: stale, lanes: [] } },
  } });
  const { app, api } = createRendererHarness({
    setTimeout(handler) { timers.set(++nextTimer, handler); return nextTimer; },
    clearTimeout(id) { timers.delete(id); },
    async fetch(path, options) {
      if (path === "api/state") return new Promise(() => {});
      if (options?.method === "POST") posts++;
      assert.match(path, /^api\/ci-report/);
      return jsonResponse(reports("new-audit"));
    },
  });
  api.setState({ mode: "health", authenticated: false, message: "No cached Health results." });
  const paused = { ...rendererPrefs(), healthRefresh: "manual", autoApplyUpdates: false };
  api.setPrefs(paused);
  api.applyCiReport(reports("old-audit"));
  const before = app.innerHTML;
  await api.loadCiReport();
  assert.equal(app.innerHTML, before);
  api.render();
  assert.match(app.innerHTML, /id="apply-update-btn"[^>]*title="Apply the latest completed background update">/);
  await api.applyAvailableUpdate();
  assert.match(app.innerHTML, /id="apply-update-btn"[^>]*hidden/);
  assert.equal(posts, 0);
  api.onPreferences({ ...paused, healthRefresh: "automatic" });
  await [...timers.values()].find((handler) => handler.name === "openCiReport")();
  assert.equal(posts, 1);
});

test("Aspire orders filtered failures and repository lanes by branch group and provider", () => {
  const { app, api } = createRendererHarness({ setTimeout: () => 1 });
  const repository = "microsoft/aspire";
  const groupId = "repository:github.com/" + repository;
  const extraPipelines = [
    ["azdo:dnceng/internal/42", "microsoft-aspire-codeql", "failing"],
    ["azdo:dnceng/internal/43", "microsoft-aspire-Release-To-NuGet", "degraded"],
  ].map(([id, name, state]) => ({
    id, name, state, provider: "azure-devops", branch: "main", groupId, groupName: repository,
  }));
  api.setState(healthDashboard(extraPipelines, { ...emptyHealthCounts(), total: 2 }, true));
  const lanes = [
    ["a", "GitHub outerloop", "Other scheduled workflows", "github-actions", "danger"],
    ["b", "GitHub release", "Release", "github-actions", "danger"],
    ["c", "Azure release", "Release", "azure-devops", "warning"],
    ["d", "Azure source index", "Other scheduled workflows", "azure-devops", "warning"],
    ["e", "GitHub main", "Main", "github-actions", "danger"],
    ["f", "Azure main", "Main", "azure-devops", "warning"],
    ["g", "Azure healthy", "Main", "azure-devops", "success"],
    ["h", "GitHub deployment tests", "Other scheduled workflows", "github-actions", "warning"],
  ].map(([id, label, group, provider, tone]) => ({
    id, label, group, provider, tone, critical: true,
    overview: { broken: tone !== "success" && id !== "h", window: "Last 7 runs", evaluated: 7, passed: 4, rate: 400 / 7 },
  }));
  api.applyCiReport({
    config: { repositories: { [repository]: { collection: "full" } } },
    repositories: { [repository]: { report: { repository, lanes } } },
  });
  api.render();
  const displayed = () => [...app.innerHTML.matchAll(/class="ci-lane-toggle"[^>]*>([^<]+)<\/button>/g)].map(([, label]) => label);
  const failures = ["Azure main", "GitHub main", "Azure release", "GitHub release",
    "Azure source index", "GitHub outerloop", "GitHub deployment tests"];
  assert.deepEqual(displayed(), [...failures.slice(0, -1), "microsoft-aspire-codeql"]);
  assert.ok([...app.innerHTML.matchAll(/class="ci-lane-row ([^"]+)"/g)].every(([, tone]) => tone === "danger"));
  assert.match(app.innerHTML, /Last 7 runs: 57.1% passed/);
  api.openHealthPage(groupId);
  assert.deepEqual(displayed(), ["Azure main", "Azure healthy", ...failures.slice(1)]);
  assert.match(app.innerHTML, /class="ci-dot warning" role="img" aria-label="Degraded"/);
  assert.match(app.innerHTML, /GitHub deployment tests<\/button>[\s\S]*Latest source runs[\s\S]*microsoft-aspire-codeql[\s\S]*microsoft-aspire-Release-To-NuGet/);
});

test("Health overview lists only broken lanes in one table in repo and detail-lane order", async () => {
  const window = (passed, failed) => ({ passed, failed, evaluated: passed + failed, rate: passed + failed ? passed / (passed + failed) * 100 : null });
  const daily = [
    { date: "2026-12-10", passed: 3, failed: 1, trend: 75, trendCoveredDays: 7 },
    { date: "2026-12-11", passed: 0, failed: 0, trend: 75, trendCoveredDays: 6 },
    { date: "2026-12-12", passed: null, failed: null, trend: null },
    { date: "2026-12-13", passed: 0, failed: 10, trend: 0 },
    { date: "2026-12-14", passed: 0, failed: 2, trend: 0, partial: true },
  ];
  const items = [
    // Saved order puts this repository first; its failing row must not split aspire's rows.
    { id: "github:github.com/microsoft/aspire.dev", provider: "github", name: "microsoft/aspire.dev", repository: "microsoft/aspire.dev",
      url: "https://github.com/microsoft/aspire.dev", branch: "main", state: "failing", groupId: "repo:dev", groupName: "microsoft/aspire.dev" },
    // Report repositories ignore the latest default-branch status for the overview.
    { id: "github:github.com/microsoft/aspire", provider: "github", name: "microsoft/aspire", repository: "microsoft/aspire",
      url: "https://github.com/microsoft/aspire", branch: "main", state: "failing", groupId: "repo:aspire", groupName: "microsoft/aspire" },
    { id: "azdo:dnceng/internal/1693", provider: "azure-devops", name: "microsoft-aspire-source-index", definitionId: 1693,
      url: "https://dev.azure.com/dnceng/internal/_build?definitionId=1693", branch: "main", state: "healthy",
      groupId: "repo:aspire", groupName: "microsoft/aspire" },
    { id: "github:github.com/microsoft/dcp", provider: "github", name: "microsoft/dcp", repository: "microsoft/dcp",
      url: "https://github.com/microsoft/dcp", branch: "main", state: "healthy", groupId: "repo:dcp", groupName: "microsoft/dcp" },
  ];
  const config = {
    repositories: { "microsoft/aspire": { collection: "full",
      critical: ["github-ci-main", "github-ci-release-*", "azdo-internal-*", "azdo-source-index-*"] } },
  };
  const report = {
    repository: "microsoft/aspire",
    audit: "20261214T170915Z-team-canvas",
    auditDir: "/runs/microsoft/aspire/20261214T170915Z-team-canvas",
    gates: { collection_complete: "passed", html_report: "passed" },
    cutoff: "2026-12-14T17:09:20Z",
    renderedAt: "2026-12-14T17:10:39Z",
    lanes: [
      { id: "github-ci-main", label: "GitHub CI \u2014 main", group: "Main", anchor: "lane-github-ci-main", tone: "danger",
        url: "https://github.com/microsoft/aspire/actions/workflows/ci.yml",
        status: "Turned red", idle: null, current: window(24, 26), prior: window(49, 36), last48h: window(8, 8), daily,
        runs: [
          { initial: "failure", at: "2026-12-14T07:00:00Z", url: "https://github.com/microsoft/aspire/actions/runs/1" },
          { initial: "success", at: "2026-12-14T09:00:00Z", url: null },
        ] },
      { id: "github-ci-release-c6ed", label: "GitHub CI \u2014 release/17.0", group: "Release", anchor: "lane-github-ci-release-c6ed",
        tone: "danger", status: "Idle", idle: "2026-12-01T17:00:00Z", current: window(0, 0), prior: window(0, 1), last48h: window(0, 0), daily },
      { id: "azdo-internal-release-17", label: "AzDO internal \u2014 release/17.0", group: "Release", provider: "azure-devops",
        tone: "warning", current: window(3, 2), last48h: window(1, 2), daily },
      { id: "azdo-internal-main", label: "AzDO internal \u2014 main", group: "Main", provider: "azure-devops",
        tone: "warning", current: window(6, 3), last48h: window(2, 2), daily },
      { id: "azdo-source-index-main", label: "AzDO source index \u2014 main", group: "Scheduled and outerloop", provider: "azure-devops", anchor: "lane-azdo-source-index-main",
        url: "https://dev.azure.com/dnceng/internal/_build?definitionId=1693",
        tone: "success", status: "Healthy", idle: null, current: window(6, 1), prior: window(6, 1), last48h: { ...window(0, 0), observed: 0 }, daily },
      { id: "github-daily-smoke-main", label: "GitHub daily smoke \u2014 main", group: "Scheduled and outerloop", anchor: "lane-github-daily-smoke-main",
        tone: "danger", status: "Turned red", idle: null, current: window(1, 6), prior: window(7, 0), daily, runs: [] },
      { id: "github-pr-ci", label: "PR CI \u2014 first try", group: "PR CI", anchor: "lane-pr", tone: "warning", status: "Unhealthy",
        idle: null, current: window(164, 115), prior: window(209, 213), target: 70, greenFrom: 52.5, orangeFrom: 35, afterReruns: 230,
        daily: [], runs: [] },
    ],
    last48hStart: "2026-12-12T17:09:20Z",
    freshness: { stale: false },
  };
  // Each full-collection repository carries its own runs folder, report and generation.
  const ciData = (aspireReport, generation = { running: false, last: null }) => ({
    config, auditRoot: "/runs", script: "/ext/ci-health/run.py",
    repositories: { "microsoft/aspire": { runsDir: "/runs/microsoft/aspire", generation, report: aspireReport && {
      ...aspireReport, lanes: aspireReport.lanes.map((lane) => ({
        ...lane, overview: { broken: ["danger", "warning"].includes(lane.tone), window: "Last 7 days", evaluated: 1, passed: 0 },
      })),
    } } },
  });
  const { app, api } = createRendererHarness({
    fetch: async (url, options) => {
      if (String(url) === "api/ci-report/generate") {
        assert.equal(options.method, "POST");
        return jsonResponse(ciData(null, { running: false, last: {
          ok: false, code: "github_auth_required", message: "GitHub token is required.",
        } }));
      }
      assert.equal(String(url), "api/ci-report");
      return jsonResponse(ciData(report));
    },
  });
  api.setState(healthDashboard(items, { ...emptyHealthCounts(), total: 4 }, true));
  api.render();
  await new Promise((resolve) => setTimeout(resolve, 0));
  await new Promise((resolve) => setTimeout(resolve, 0));

  const overviewRows = () => {
    const html = app.innerHTML;
    const section = html.slice(html.indexOf("What\u2019s broken"));
    return [...section.matchAll(/class="ci-lane-toggle" data-health-page="([^"]+)"[^>]*>([^<]+)<\/button>/g)]
      .map(([, repo, lane]) => repo + " | " + lane);
  };
  const broken = [
    "repo:dev | Default branch (main)",
    "repo:aspire | AzDO internal \u2014 main",
    "repo:aspire | GitHub CI \u2014 main",
    "repo:aspire | AzDO internal \u2014 release/17.0",
    "repo:aspire | GitHub CI \u2014 release/17.0",
  ];
  assert.deepEqual(overviewRows(), broken);
  assert.equal([...app.innerHTML.matchAll(/<table\b/g)].length, 1);
  assert.deepEqual([...app.innerHTML.matchAll(/<th scope="rowgroup" colspan="4">([^<]+)<\/th>/g)].map(([, repo]) => repo),
    ["microsoft/aspire.dev", "microsoft/aspire"]);
  assert.match(app.innerHTML, /data-health-drag="repo:dcp" aria-label="Reorder microsoft\/dcp/);
  assert.match(app.innerHTML, /<th>Lane<\/th><th[^>]*>Last 48 hours<\/th><th>Last 7 days<\/th><th>Last runs<\/th>/);
  assert.match(app.innerHTML, /GitHub CI \u2014 main<\/button>.*?<b class="ci-pct">8\/16<\/b>.*?<b class="ci-pct">48%<\/b>.*?class="ci-run fail"/s);
  assert.match(app.innerHTML, /<td>Latest: Failing<\/td>/);
  assert.doesNotMatch(app.innerHTML, /<caption>|All watched repos|daily smoke|AzDO source index/);
  assert.doesNotMatch(app.innerHTML, /ci-frame/);

  api.openHealthPage("repo:aspire");
  const page = app.innerHTML;
  assert.equal([...page.matchAll(/data-health-page=""/g)].length, 1);
  assert.match(page, /data-health-page="repo:aspire" aria-current="page"/);
  assert.doesNotMatch(page, /<h2>[^<]*(?:<[^>]+>)*microsoft\/aspire<\/h2>/);
  assert.deepEqual([...page.matchAll(/<caption>([^<]+)<\/caption>/g)].map((match) => match[1]),
    ["Main", "Release", "Other scheduled workflows", "PR CI"]);
  // Only the lane that stays off the overview is tagged; PR CI explains why it can be green below target.
  assert.match(page, /data-ci-lane="github-ci-main"[^>]*aria-expanded="false">GitHub CI \u2014 main<\/button><\/div><\/td>/);
  assert.match(page, /PR CI \u2014 first try<\/button><span class="ci-critical">not critical<\/span><\/div><small>Target 70%; rated green from 52\.5%, orange from 35% \u00b7 7 days: 230\/279 green after reruns<\/small>/);
  assert.doesNotMatch(page, /<iframe/);
  // Lane tables lead the page; routine report details and the Generate button come last.
  const order = ["<caption>Main</caption>", "<h3>Latest source runs</h3>", "<h3>Rolling CI report</h3>",
    'id="ci-generate-btn"'].map((text) => page.indexOf(text));
  assert.deepEqual(order, [...order].sort((a, b) => a - b));
  assert.ok(order.every((index) => index >= 0));
  assert.match(page, /<div class="ci-alerts" id="ci-alerts"><\/div>/);
  // Daily smoke stays with scheduled lanes but never reaches the broken overview.
  assert.match(page, /<caption>Other scheduled workflows<\/caption>(?:(?!<\/table>).)*GitHub daily smoke \u2014 main<\/button><span class="ci-critical">not critical<\/span>/s);
  // Generate starts a run for the repository whose page it is on.
  assert.match(page, /id="ci-generate-btn" type="button" data-ci-repo="microsoft\/aspire">/);
  assert.doesNotMatch(page, /checks passed|Open full page/);
  api.applyCiReport(ciData(
    report,
    { running: false, last: { ok: false, message: "Report generation failed: timed out", finishedAt: "2026-12-14T18:00:00Z" } },
  ));
  const alerted = app.innerHTML;
  const alertBox = alerted.slice(alerted.indexOf('id="ci-alerts"'), alerted.indexOf("<h3>Lanes</h3>"));
  assert.match(alertBox, /Report generation failed: timed out \(Dec 14, 1:00 PM ET\)/);
  for (const [code, message] of [
    ["github_auth_required", "GitHub token is required. Enable an account that watches this repository in Accounts."],
    ["github_access_denied", "GitHub token cannot read this repository's Actions runs. Check repository and Actions permissions in Accounts."],
    ["azdo_auth_required", "Azure DevOps authentication is required. Run az login or set AZURE_DEVOPS_EXT_PAT."],
  ]) {
    const escapedMessage = message.replaceAll("'", "&#39;");
    api.applyCiReport(ciData(report, { running: false, last: {
      ok: false, code, message, finishedAt: "2026-12-14T18:00:00Z",
    } }));
    api.openHealthPage("");
    assert.ok(app.innerHTML.includes(escapedMessage), "overview shows the missing provider credential");
    assert.match(app.innerHTML, code === "azdo_auth_required"
      ? /Azure DevOps lanes could not refresh/ : /GitHub Actions lanes could not refresh/);
    assert.match(app.innerHTML, /Previous report remains visible and may be out of date/);
    api.openHealthPage("repo:aspire");
    assert.ok(app.innerHTML.includes(escapedMessage), "repository page shows the missing provider credential");
    assert.match(app.innerHTML, /role="alert"/);
    const laneId = code === "azdo_auth_required" ? "azdo-source-index-main" : "github-ci-main";
    const laneRow = app.innerHTML.match(new RegExp('<tr class="ci-lane-row [^"]+" id="ci-lane-' + laneId + '">.*?</tr>', "s"))?.[0];
    assert.ok(laneRow?.includes("Last refresh failed: " + escapedMessage), "affected lane shows the provider error");
  }
  api.applyCiReport(ciData(null, { running: false, last: {
    ok: false, code: "azdo_auth_required",
    message: "Azure DevOps authentication is required. Run az login or set AZURE_DEVOPS_EXT_PAT.",
    finishedAt: "2026-12-14T18:00:00Z",
  } }));
  assert.match(app.innerHTML, /Azure DevOps authentication is required/);
  assert.doesNotMatch(app.innerHTML, /Previous report remains visible/);
  api.applyCiReport(ciData(report));
  api.applyCiReport(ciData({
    ...report,
    lanes: report.lanes.map((lane) => lane.id === "github-ci-main"
      ? { ...lane, last48h: { evaluated: 0, passed: 0 }, runs: [...lane.runs, {
        status: "running", at: "2026-12-14T10:00:00Z", url: "https://github.com/microsoft/aspire/actions/runs/2",
      }] } : lane),
  }));
  api.openHealthPage("repo:aspire");
  assert.match(app.innerHTML, /id="ci-lane-github-ci-main".*?<td><span class="ci-none">\u2014<\/span><\/td><td>.*?<\/td><td><span class="ci-runs">.*?class="ci-run running"[^>]*title="Dec 14, 5:00 AM ET \u00b7 still running"[^>]*>\u25CF<\/a><\/span><\/td>/s);
  api.applyCiReport(ciData(report));
  // Every window shows its percentage in bold; a window without runs says so, and the 48-hour header names its span in ET.
  assert.match(page, /<th>Lane<\/th><th>Last 48 hours<\/th><th>Last 7 days<\/th><th>Last runs<\/th>/);
  assert.match(page, /GitHub CI \u2014 main<\/button>.*?<td><b class="ci-pct">8\/16<\/b> <span class="ci-none">passed<\/span><\/td><td><b class="ci-pct">48%<\/b> <span class="ci-change">\u2193 from 57\.6%<\/span><\/td><td><span class="ci-runs"><a class="ci-run fail" href="https:\/\/github\.com\/microsoft\/aspire\/actions\/runs\/1" target="_blank" rel="noreferrer" title="Dec 14, 2:00 AM ET \u00b7 first try failed">\u2717<\/a><span class="ci-run pass" title="Dec 14, 4:00 AM ET \u00b7 first try passed">\u2713<\/span><\/span><\/td>/s);
  assert.match(page, /release\/17\.0<\/button>.*?<td colspan="2" class="ci-idle">Idle since Dec 1, 12:00 PM ET \u00b7 last run failed<\/td>/s);
  // Fewer than 5 runs show as a count; a change under one point reads as steady.
  assert.match(page, /AzDO source index \u2014 main<\/button>.*?<td><span class="ci-none">\u2014<\/span><\/td><td><b class="ci-pct">85\.7%<\/b> <span class="ci-change">\u2248 from 85\.7%<\/span><\/td>/s);
  assert.match(page, /GitHub daily smoke \u2014 main<\/button>(?:(?!<\/tr>).)*?<td><span class="ci-none">Coverage unavailable<\/span><\/td>/s);
  assert.match(page, /<p class="ci-section-note ci-legend" title="Last runs are first tries, oldest to newest\.[^"]+">.*passed · .*failed · .*running · dot = 7-day health<\/p>/);

  // An overview row that names a lane opens the page with only that lane's card under its row,
  // so a card left open from an earlier visit can't grow above it and push it out of view.
  api.openHealthPage("repo:aspire", "github-ci-main");
  const detail = app.innerHTML.match(/<tr class="ci-lane-detail".*?<\/tr>/s)?.[0] ?? "";
  assert.match(detail, /Prior 7 days<\/span><strong>57\.6%.*Last 7 days<\/span><strong>48\.0%/s);
  assert.match(detail, /<rect class="daily-pass"[^>]*height="135"/);
  assert.match(detail, /<rect class="daily-fail low-volume"[^>]*height="45"[^>]*fill="url\(#ci-hatch-github-ci-main\)"/);
  assert.match(detail, /<rect class="daily-fail"[^>]*height="180"/);
  const trendPaths = [...detail.matchAll(/<path class="trend-line([^"]*)" d="([^"]+)"/g)];
  assert.equal(trendPaths.length, 2);
  assert.equal(trendPaths[0][1], " incomplete-line");
  assert.equal(trendPaths[1][1], "");
  assert.match(detail, /7-day trend 75%, 6 of 7 days covered/);
  assert.match(detail, /<circle class="empty"[^>]*cy="202"[^>]*data-tooltip="2026-12-11: no runs"/);
  assert.match(detail, /<rect class="partial-day"[^>]*data-tooltip="2026-12-14: partial day"/);
  const chart = detail.match(/<svg class="ci-lane-chart".*?<\/svg>/s)?.[0] ?? "";
  assert.deepEqual([...chart.matchAll(/\b(?:fill|stroke|color)="([^"]+)"/g)].map(([, paint]) => paint), [
    "url(#ci-hatch-github-ci-main)", "url(#ci-hatch-github-ci-main)", "url(#ci-hatch-github-ci-main)",
  ], "chart markup selects paint servers only; colors must come from the app's theme");
  assert.equal([...detail.matchAll(/<rect class="volume-bar"/g)].length, 3);
  assert.match(detail, /2026-12-12: missing coverage/);
  assert.match(detail, /latest plotted: <b>0%<\/b>/);
  assert.match(detail, /<summary>Build notes<\/summary>/);
  assert.match(detail, /<summary>Chart values<\/summary>/);
  api.openHealthPage("repo:aspire", "github-ci-release-c6ed");
  const expanded = [...app.innerHTML.matchAll(/data-lane-detail="([^"]+)"/g)].map((match) => match[1]);
  assert.deepEqual(expanded, ["github-ci-release-c6ed"]);
  assert.match(app.innerHTML, /<svg class="ci-lane-chart"[^>]+aria-label="Daily first-try pass rate and seven-day trend"/);
  assert.doesNotMatch(app.innerHTML, /<iframe/);

  const flags = { "github-ci-main": false, "github-daily-smoke-main": true };
  api.applyCiReport(ciData({
    ...report,
    lanes: report.lanes.map((lane) => Object.hasOwn(flags, lane.id) ? { ...lane, critical: flags[lane.id] } : lane),
  }));
  api.openHealthPage("");
  assert.deepEqual(overviewRows(), [
    ...broken.filter((lane) => lane !== "repo:aspire | GitHub CI \u2014 main"),
    "repo:aspire | GitHub daily smoke \u2014 main",
  ]);
  api.openHealthPage("repo:aspire");
  assert.match(app.innerHTML, /<caption>Main<\/caption>(?:(?!<\/table>).)*GitHub CI \u2014 main<\/button><span class="ci-critical">not critical<\/span>/s);

  api.openHealthPage("repo:dev");
  assert.doesNotMatch(app.innerHTML, /ci-lane-frame|Rolling CI report|<caption>/);
  assert.match(app.innerHTML, /<h3>Latest source runs<\/h3>/);
  const latestRuns = app.innerHTML.slice(app.innerHTML.indexOf("<h3>Latest source runs</h3>"));
  assert.deepEqual([...latestRuns.matchAll(/<article\b/g)].map((match) => match[0]), ["<article"]);
  assert.match(latestRuns, /https:\/\/github\.com\/microsoft\/aspire\.dev/);
  assert.doesNotMatch(latestRuns, /https:\/\/github\.com\/microsoft\/(?:aspire["/]|dcp)/);

  api.applyCiReport(ciData(report));
  api.openHealthPage("repo:aspire");
  assert.deepEqual([...app.innerHTML.matchAll(/data-ci-lane="([^"]+)"/g)].slice(0, 4).map((match) => match[1]),
    ["azdo-internal-main", "github-ci-main", "azdo-internal-release-17", "github-ci-release-c6ed"]);

  // Before the first report, a full repository falls back to the latest status of its sources.
  api.applyCiReport(ciData(null));
  api.openHealthPage("");
  assert.deepEqual(overviewRows(), [
    "repo:dev | Default branch (main)",
    "repo:aspire | Default branch (main)",
  ]);
  assert.equal([...app.innerHTML.matchAll(/<td>Latest: Failing<\/td>/g)].length, 2);

  api.openHealthPage("repo:aspire");
  await api.generateCiReport("microsoft/aspire");
  assert.match(app.innerHTML, /GitHub token is required\./);
  assert.match(app.innerHTML, /id="ci-generate-btn" type="button" data-ci-repo="microsoft\/aspire">/);

  api.setState({ ...healthDashboard(items.slice(3), { ...emptyHealthCounts(), total: 1 }, true), loading: true });
  api.openHealthPage("");
  assert.match(app.innerHTML, /Checking sources\u2026 broken lanes appear/);
  assert.doesNotMatch(app.innerHTML, /Nothing critical is red/);
});
