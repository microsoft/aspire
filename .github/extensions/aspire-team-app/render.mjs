// Renderer assets for the Aspire Team App canvas iframe.
//
// Served from the per-instance loopback server. Styling leans on the documented
// Copilot canvas theme tokens (with light fallbacks for standalone rendering)
// so the dashboard reads as a first-party Copilot surface.
//
// UX model: this is a small surface, so there are no modals, overlays, or
// drawers. The shell is an in-canvas view router that transitions between full
// pages (queue / health / settings / accounts / notifications) with restrained motion.

export const HTML = `<!doctype html>
<html lang="en">
  <head>
    <meta charset="utf-8" />
    <meta name="viewport" content="width=device-width, initial-scale=1" />
    <title>Aspire Team App</title>
    <link rel="stylesheet" href="styles.css" />
  </head>
  <body>
    <div id="loadbar" class="loadbar" aria-hidden="true"></div>
    <div id="app" class="app" aria-busy="true">
      <div class="topbar">
        <span class="brand"><span class="mark"><svg viewBox="0 0 32 32" fill="none" aria-hidden="true"><path d="M3.5 30C1.57 30 0 28.43 0 26.5C0 25.871 0.166 25.259 0.48 24.729L8.818 10.287L8.852 10.236L12.968 3.099C13.593 2.019 14.754 1.349 16 1.349C17.246 1.349 18.407 2.019 19.031 3.098L31.531 24.749C31.833 25.258 31.999 25.87 31.999 26.499C31.999 28.429 30.429 29.999 28.499 29.999L3.5 30Z" fill="#512BD4"/><path d="M25.33 18H16.99L16 16.28L13.13 11.31C13 11.09 12.82 10.9 12.58 10.77C11.87 10.35 10.95 10.6 10.53 11.32L14.7 4.10001C14.96 3.65001 15.44 3.35001 16 3.35001C16.56 3.35001 17.04 3.65001 17.3 4.10001L21.45 11.29L21.46 11.31L21.48 11.34L25.33 18Z" fill="#7455DD"/><path d="M30 26.5C30 27.33 29.33 28 28.5 28H20.17C21 28 21.67 27.33 21.67 26.5C21.67 26.23 21.59 25.97 21.47 25.75L17.3 18.53L16.99 18H25.33L29.8 25.75C29.93 25.97 30 26.23 30 26.5Z" fill="#9780E5"/><path d="M21.67 26.5C21.67 27.33 21 28 20.17 28H11.83C12.66 28 13.33 27.33 13.33 26.5C13.33 26.23 13.26 25.97 13.13 25.75C13.13 25.74 13.12 25.73 13.11 25.72L11.79 23.57L8.82004 18.72C8.55004 18.28 8.07004 18 7.54004 18H16.99L17.3 18.53L17.427 18.75L21.47 25.75C21.59 25.97 21.67 26.23 21.67 26.5Z" fill="#B9AAEE"/><path d="M13.33 26.5C13.33 27.33 12.66 28 11.83 28H3.5C2.67 28 2 27.33 2 26.5C2 26.23 2.07 25.97 2.2 25.75L6.24 18.75C6.51 18.29 7.01 18 7.54 18C8.07 18 8.55 18.28 8.82 18.72L11.79 23.57L13.11 25.72C13.12 25.73 13.13 25.74 13.13 25.75C13.26 25.97 13.33 26.23 13.33 26.5Z" fill="#DCD5F6"/><path d="M16.99 18H7.53999C7.00999 18 6.50999 18.29 6.23999 18.75L6.66999 18L10.49 11.39L10.53 11.33V11.32C10.95 10.6 11.87 10.35 12.58 10.77C12.82 10.9 13 11.09 13.13 11.31L16 16.28L16.99 18Z" fill="#9780E5"/></svg></span>Aspire Team App</span>
        <span class="sk sk-tabs"></span>
        <span class="spacer"></span>
        <span class="sk sk-chip"></span>
        <span class="sk sk-btn"></span>
        <span class="sk sk-btn"></span>
        <span class="sk sk-btn"></span>
      </div>
      <div class="subbar">
        <span class="sk sk-who"></span>
        <span class="sk sk-meta"></span>
        <span class="stats"><span class="sk sk-stat"></span><span class="sk sk-stat"></span><span class="sk sk-stat"></span></span>
      </div>
      <div class="lanes">
        <section class="lane">
          <div class="lane-head"><span class="sk sk-dot"></span><span class="sk sk-lane-title"></span></div>
          <div class="grid"><span class="sk sk-card"></span><span class="sk sk-card"></span><span class="sk sk-card"></span></div>
        </section>
        <section class="lane">
          <div class="lane-head"><span class="sk sk-dot"></span><span class="sk sk-lane-title"></span></div>
          <div class="grid"><span class="sk sk-card"></span><span class="sk sk-card"></span></div>
        </section>
      </div>
    </div>
    <div id="agent-action-tooltip" class="agent-action-tooltip" role="tooltip" hidden></div>
    <script src="app.js"></script>
  </body>
</html>`;

export const STYLES = `
:root {
  color-scheme: light dark;
  --fallback-bg: #ffffff;
  --fallback-fg: #1f2328;
  --fallback-muted: #656d76;
  --fallback-border: #d0d7de;
  --fallback-focus: #0969da;

  /* Prefer Primer primitives, then the canvas host's semantic tokens. The explicit
     fallbacks cover standalone rendering and hosts that omit the theme payload.
     https://primer.style/foundations/primitives/color */
  --bg: var(--bgColor-default, var(--background-color-default, var(--fallback-bg)));
  --surface: color-mix(in srgb, var(--bg), var(--fg) 5%);
  --surface-2: color-mix(in srgb, var(--bg), var(--fg) 7%);
  --surface-3: color-mix(in srgb, var(--bg), var(--fg) 10%);
  --card: color-mix(in srgb, var(--bg), var(--fg) 4%);
  --card-hover: color-mix(in srgb, var(--bg), var(--fg) 8%);
  --head-hover: color-mix(in srgb, var(--fg) 8%, transparent);
  --fg: var(--fgColor-default, var(--text-color-default, var(--fallback-fg)));
  --muted: var(--fgColor-muted, var(--text-color-muted, var(--fallback-muted)));
  --border: var(--borderColor-default, var(--border-color-default, var(--fallback-border)));
  --border-soft: color-mix(in srgb, var(--border), transparent 35%);
  --border-strong: color-mix(in srgb, var(--border), var(--fg) 22%);
  --focus: var(--focus-outlineColor, var(--color-focus-outline, var(--fallback-focus)));
  --white: var(--fgColor-onEmphasis, var(--color-white, #ffffff));

  /* Brand purple - reserved for the brand mark, PR identity, and the loading accent.
     Maps to Primer's "done" (purple) role. */
  --accent: var(--fgColor-done, var(--true-color-purple, light-dark(#8250df, #a371f7)));
  --accent-strong: color-mix(in srgb, var(--accent), var(--fg) 18%);
  --accent-2: color-mix(in srgb, var(--accent), var(--blue) 22%);
  --purple: var(--accent);

  /* Primary action green - matches the app's confirm button (sampled #347d39) */
  --green: light-dark(#347d39, #238636);
  --green-emphasis: light-dark(#3f9147, #2ea043);
  --green-border: transparent;
  --green-fg: #ffffff;

  /* Informational blue - links, identifiers, toggles, focus */
  --blue: var(--fgColor-accent, var(--true-color-blue, light-dark(#0969da, #58a6ff)));

  --success: var(--fgColor-success, var(--true-color-green, light-dark(#1a7f37, #3fb950)));
  --warning: var(--fgColor-attention, var(--true-color-yellow, light-dark(#9a6700, #d29922)));
  --danger: var(--fgColor-danger, var(--true-color-red, light-dark(#cf222e, #f85149)));

  /* Primer floating-overlay shadow for popovers/menus; neutral (not a colored glow).
     https://primer.style/foundations/primitives/box-shadow */
  --shadow-floating: var(--shadow-floating-small,
    0 0 0 1px color-mix(in srgb, var(--border) 55%, transparent),
    0 8px 24px color-mix(in srgb, var(--fg) 16%, transparent));

  --font: var(--font-sans, "Segoe UI", -apple-system, BlinkMacSystemFont, sans-serif);
  --mono: var(--font-mono, "Cascadia Code", "SFMono-Regular", Consolas, monospace);
  --radius: 6px;
}

@media (prefers-color-scheme: dark) {
  :root {
    --fallback-bg: #0d1117;
    --fallback-fg: #f0f6fc;
    --fallback-muted: #8c959f;
    --fallback-border: #30363d;
    --fallback-focus: #58a6ff;
  }
}

:root[data-color-mode="light"] {
  color-scheme: light;
  --fallback-bg: #ffffff;
  --fallback-fg: #1f2328;
  --fallback-muted: #656d76;
  --fallback-border: #d0d7de;
  --fallback-focus: #0969da;
}
body[data-color-mode="light"] { color-scheme: light; }
:root[data-color-mode="dark"] {
  color-scheme: dark;
  --fallback-bg: #0d1117;
  --fallback-fg: #f0f6fc;
  --fallback-muted: #8c959f;
  --fallback-border: #30363d;
  --fallback-focus: #58a6ff;
}
body[data-color-mode="dark"] { color-scheme: dark; }

* { box-sizing: border-box; }
html, body { margin: 0; height: 100%; }
body {
  background: var(--bg);
  color: var(--fg);
  font-family: var(--font);
  font-size: 13px;
  line-height: 1.5;
  -webkit-font-smoothing: antialiased;
}
a { color: inherit; text-decoration: none; }
button { font-family: inherit; cursor: pointer; }
:focus-visible { outline: 2px solid var(--focus); outline-offset: 2px; border-radius: 6px; }

.app { display: flex; flex-direction: column; min-height: 100%; position: relative; }

/* Deterministic top load bar: its width tracks fetch progress (done/total) driven by the
   SSE 'progress' events, so it advances and completes instead of looping forever. It lives
   OUTSIDE #app so it survives full re-renders; the skeleton still covers the very first
   load. https://primer.style/foundations/primitives/color for the accent tokens. */
.loadbar {
  position: fixed; left: 0; top: 0; height: 2px; width: 0; z-index: 60;
  background: linear-gradient(90deg, var(--accent-2), var(--accent));
  opacity: 0; pointer-events: none;
  transition: width .18s ease, opacity .25s ease;
}
.loadbar.active { opacity: 1; }

/* Header */
.topbar {
  position: sticky; top: 0; z-index: 20;
  display: flex; flex-wrap: wrap; align-items: center; gap: 12px;
  padding: 10px 16px;
  background: color-mix(in srgb, var(--bg) 88%, transparent);
  backdrop-filter: blur(10px);
  border-bottom: 1px solid var(--border);
}
.brand { display: flex; align-items: center; gap: 9px; font-weight: 600; font-size: 14px; white-space: nowrap; }
button.brand { border: 0; background: transparent; padding: 2px 4px; margin: -2px -4px; border-radius: 7px; color: inherit; font-family: inherit; cursor: pointer; transition: background .15s; }
button.brand:hover { background: var(--surface); }
button.brand:focus-visible { outline: 2px solid var(--focus); outline-offset: 1px; }
.brand .mark {
  width: 22px; height: 22px; display: grid; place-items: center; flex: none;
}
.brand .mark svg { width: 22px; height: 22px; display: block; }
.tabs { display: flex; gap: 2px; margin-left: 6px; background: var(--surface); border: 1px solid var(--border); border-radius: 8px; padding: 3px; }
.tab {
  border: 0; background: transparent; color: var(--muted);
  padding: 5px 12px; border-radius: 6px; font-size: 12.5px; font-weight: 500;
  transition: color .15s, background .15s;
}
.tab:hover { color: var(--fg); }
.tab.active { color: var(--fg); background: var(--surface-3); box-shadow: inset 0 0 0 1px var(--border); }
.spacer { flex: 1; }
.tb-actions { display: inline-flex; align-items: center; gap: 6px; }
.layout-select {
  height: 30px; padding: 0 6px; border: 1px solid var(--border); border-radius: 6px;
  background: var(--surface); color: var(--fg); font: inherit; font-size: 12px;
}
.layout-select:disabled { opacity: .65; }
.refresh-pref {
  height: 30px; display: inline-flex; align-items: center; gap: 6px;
  border: 1px solid var(--border); border-radius: 999px; background: var(--surface);
  color: var(--muted); padding: 0 10px; font-size: 11.5px; font-weight: 600;
  transition: color .15s, border-color .15s, background .15s, opacity .15s;
}
.refresh-pref:hover { color: var(--fg); border-color: var(--border-strong); background: var(--surface-2); }
.refresh-pref[disabled] { cursor: default; opacity: .65; }
.refresh-pref .status-dot { width: 7px; height: 7px; border-radius: 50%; background: var(--muted); transition: background .15s, box-shadow .15s; }
.refresh-pref.active { color: var(--fg); background: var(--surface-3); border-color: var(--border-strong); }
.refresh-pref.active .status-dot { background: var(--success); box-shadow: 0 0 0 3px color-mix(in srgb, var(--success) 16%, transparent); }
.update-ready {
  height: 30px; display: inline-flex; align-items: center; gap: 7px;
  border: 1px solid color-mix(in srgb, var(--accent) 42%, var(--border));
  border-radius: 999px; padding: 0 11px; background: color-mix(in srgb, var(--accent) 10%, var(--surface));
  color: var(--accent-strong); font-size: 11.5px; font-weight: 650;
  transition: border-color .15s, background .15s, opacity .15s;
}
.update-ready:hover { border-color: var(--accent); background: color-mix(in srgb, var(--accent) 16%, var(--surface)); }
.update-ready[hidden] { display: none; }
.update-ready[disabled] { cursor: wait; opacity: .7; }
.update-ready .update-dot { width: 7px; height: 7px; border-radius: 50%; background: var(--accent); }
.update-ready.busy .update-dot { background: transparent; border: 1.5px solid var(--accent); border-right-color: transparent; animation: spin .8s linear infinite; }

.backbtn {
  display: inline-flex; align-items: center; gap: 6px; margin-left: 4px;
  border: 1px solid var(--border); background: var(--surface); color: var(--fg);
  height: 30px; padding: 0 11px 0 8px; border-radius: 6px; font-size: 12.5px; font-weight: 600;
  transition: border-color .15s, background .15s;
}
.backbtn:hover { border-color: var(--border-strong); background: var(--surface-2); }
.backbtn:active { transform: translateY(1px); }

.iconbtn {
  position: relative; border: 1px solid var(--border); background: var(--surface);
  color: var(--muted); width: 30px; height: 30px; border-radius: 6px;
  display: grid; place-items: center; transition: color .15s, border-color .15s, background .15s;
}
.iconbtn:hover { color: var(--fg); border-color: var(--border-strong); background: var(--surface-2); }
.iconbtn.active { color: var(--fg); border-color: var(--border-strong); background: var(--surface-3); box-shadow: inset 0 0 0 1px var(--border-soft); }
.iconbtn.spin svg { animation: spin 1s linear infinite; }
.live-tooltip::after {
  content: attr(data-tooltip);
  position: absolute; top: calc(100% + 8px); right: 0; z-index: 80;
  width: max-content; max-width: min(360px, calc(100vw - 24px)); padding: 6px 9px;
  border: 1px solid var(--border); border-radius: 6px; background: var(--surface-3);
  color: var(--fg); box-shadow: var(--shadow-floating); font-size: 11.5px; font-weight: 500;
  line-height: 1.35; white-space: nowrap; pointer-events: none;
  opacity: 0; transform: translateY(-2px); transition: opacity .12s ease, transform .12s ease;
}
.live-tooltip:hover::after, .live-tooltip:focus-visible::after { opacity: 1; transform: none; }
.agent-action-tooltip {
  position: fixed; z-index: 1001; width: max-content;
  max-width: min(360px, calc(100vw - 16px)); padding: 6px 9px;
  border: 1px solid var(--border); border-radius: 6px; background: var(--surface-3);
  color: var(--fg); box-shadow: var(--shadow-floating); font-size: 11.5px; font-weight: 500;
  line-height: 1.35; white-space: normal; pointer-events: auto;
}
.agent-action-tooltip[hidden] { display: none; }
.cb-split[aria-disabled="true"] .card-btn { pointer-events: none; }
.cb-split[aria-disabled="true"]:focus-visible { outline: 2px solid var(--focus); outline-offset: 2px; }
.badge {
  position: absolute; top: -6px; right: -6px; min-width: 16px; height: 16px; padding: 0 4px;
  border-radius: 999px; background: var(--danger); color: var(--white); font-size: 10px; font-weight: 700;
  display: grid; place-items: center; border: 2px solid var(--bg);
}
@keyframes spin { to { transform: rotate(360deg); } }

/* View router */
.viewport { flex: 1; }
.view.forward { animation: viewEnter .22s ease both; }
.view.back { animation: viewEnterBack .22s ease both; }
.view.no-motion { animation: none; }
@keyframes viewEnter { from { opacity: 0; transform: translateX(10px); } to { opacity: 1; transform: none; } }
@keyframes viewEnterBack { from { opacity: 0; transform: translateX(-10px); } to { opacity: 1; transform: none; } }

/* Sub-header (queue stats) */
.subbar {
  display: flex; align-items: center; flex-wrap: wrap; gap: 10px;
  padding: 12px 16px; border-bottom: 1px solid var(--border-soft);
}
.who { display: flex; align-items: center; gap: 8px; font-weight: 600; }
.who img { width: 22px; height: 22px; border-radius: 50%; border: 1px solid var(--border); }
.meta { color: var(--muted); font-size: 12px; }
.stats { display: flex; gap: 6px; margin-left: auto; flex-wrap: wrap; }
.stat {
  display: inline-flex; align-items: center; gap: 6px; padding: 4px 10px;
  border: 1px solid var(--border); border-radius: 999px; background: var(--surface); font-size: 12px;
}
.stat b { font-weight: 700; }
.dot { width: 7px; height: 7px; border-radius: 50%; display: inline-block; }
.t-success { color: var(--success); } .bg-success { background: var(--success); }
.t-warning { color: var(--warning); } .bg-warning { background: var(--warning); }
.t-danger  { color: var(--danger); }  .bg-danger  { background: var(--danger); }
.t-accent  { color: var(--purple); }  .bg-accent  { background: var(--purple); }
.t-muted   { color: var(--muted); }   .bg-muted   { background: var(--muted); }
.t-info    { color: var(--blue); }     .bg-info    { background: var(--blue); }

/* Lanes */
.lanes { padding: 16px; display: flex; flex-direction: column; gap: 12px; }
.lane-head {
  display: flex; align-items: center; gap: 8px; width: calc(100% + 16px);
  border: 0; background: transparent; color: var(--fg);
  padding: 5px 8px; margin: 0 -8px 1px; border-radius: 6px;
  transition: background .15s;
}
.lane-head:hover { background: var(--head-hover); }
.lane-ico { display: grid; place-items: center; width: 18px; height: 18px; flex: none; }
.lane-title { font-size: 13px; font-weight: 700; letter-spacing: .01em; }
.lane-count {
  display: inline-flex; align-items: center; line-height: 1; min-height: 20px;
  font-size: 11px; color: var(--muted); background: var(--surface);
  border: 1px solid var(--border); border-radius: 999px; padding: 0 8px; font-weight: 600;
}
.lane-detail { margin-left: auto; font-size: 11.5px; color: var(--muted); }
.lane-detail.capped {
  color: var(--accent); border: 1px solid color-mix(in srgb, var(--accent) 35%, transparent);
  border-radius: 999px; padding: 1px 7px; font-weight: 600; letter-spacing: .1px;
}
.meta-draft { color: var(--muted); opacity: .85; }
.lane-caret {
  order: -1; display: grid; place-items: center; color: var(--muted);
  width: 18px; height: 18px; flex: none; transition: transform .24s ease, color .15s;
}
.lane-head:hover .lane-caret { color: var(--fg); }
.lane.collapsed .lane-caret { transform: rotate(-90deg); }
.lane-body { display: grid; grid-template-rows: 1fr; transition: grid-template-rows .26s ease, opacity .2s ease; opacity: 1; }
.lane-body > .inner { overflow: hidden; min-height: 0; padding-top: 4px; }
.lane.collapsed .lane-body { grid-template-rows: 0fr; opacity: 0; }
/* Masonry card flow: cards pack into columns and use available vertical space
   instead of stretching to equal-height rows. Responsive via column-width. */
.grid { column-width: 280px; column-gap: 12px; }
/* Large queues contain many off-screen cards. Skip their layout until they approach the viewport. */
.grid .card { content-visibility: auto; contain-intrinsic-size: auto 160px; }
/* When JS lays the queue out as real columns, .grid becomes a flex row of
   .mcol-col stacks so cards fill the left column first (predictable reading
   order) instead of multi-column height balancing. */
.grid.mcol { column-width: auto; display: flex; align-items: flex-start; gap: 12px; }
.mcol-col { flex: 1 1 0; min-width: 0; display: flex; flex-direction: column; }
/* The prioritized queue reads across each row, never down masonry columns. */
.focus-queue {
  display: grid; grid-template-columns: repeat(auto-fill, minmax(min(100%, 280px), 1fr));
  align-items: start; gap: 12px; margin: 0; padding: 2px 0 0; list-style: none;
}
.focus-queue > li { min-width: 0; }
.focus-queue .card { margin-bottom: 0; }
.rows-view .grid { column-width: auto; }
.rows-view .focus-queue { grid-template-columns: minmax(0, 1fr); gap: 8px; }
.rows-view .focus-queue > li { display: flex; align-items: baseline; gap: 10px; }
.rows-view .focus-queue > li > .queue-position { min-width: 3ch; flex: none; }
.rows-view .focus-queue .card { flex: 1; min-width: 0; }
.rows-view .card { margin-bottom: 8px; padding: 10px 12px; }
.rows-view .card-main { min-width: 0; gap: 4px; }
.rows-view .card-sub { flex-wrap: wrap; }
@media (min-width: 821px) {
  .rows-view .card { flex-direction: row; align-items: center; gap: 16px; }
  .rows-view .card > .card-main:first-child { flex: 2 1 320px; }
  .rows-view .card > .pills { flex: 1 1 180px; }
  .rows-view .card > .card-actions { flex: 1 1 220px; margin-top: 0; }
  .rows-view .card > .linked-pr { flex: 1 1 180px; }
}
.queue-position { display: block; margin-bottom: 4px; color: var(--muted); font-size: 12px; font-weight: 600; }
.queue-remainder { margin: 10px 0 0; padding: 0; list-style: none; }
.queue-remainder > li { display: flex; align-items: baseline; gap: 10px; padding: 8px 0; border-top: 1px solid var(--border); }
.queue-remainder .queue-position { min-width: 3ch; flex: none; margin: 0; }
.queue-reference { min-width: 0; overflow-wrap: anywhere; }
.queue-reference a { color: var(--fg); text-decoration: none; }
.queue-reference a:hover { text-decoration: underline; }
.queue-reference .repo { display: block; margin-top: 3px; color: var(--muted); font-size: 11px; }

/* Review board section dividers (PR queue / For you / breakdown / Community). */
.board-sep {
  margin: 13px 2px 2px; padding-top: 12px; border-top: 1px solid var(--border);
  font-size: 11px; font-weight: 700; letter-spacing: .06em; text-transform: uppercase; color: var(--muted);
  display: flex; align-items: center; gap: 8px;
}
.board-sep .sep-note { font-weight: 500; letter-spacing: 0; text-transform: none; color: var(--muted); opacity: .85; }
.lane-empty { color: var(--muted); font-size: 12.5px; padding: 10px 2px 2px; }

/* Generic collapsible body (shared by primary queues + secondary sections).
   Animates height via grid-template-rows so masonry grids keep their width. */
.collapse-body { display: grid; grid-template-rows: 1fr; transition: grid-template-rows .26s ease, opacity .2s ease; opacity: 1; }
.collapse-body > .collapse-inner { overflow: hidden; min-height: 0; }
.collapsible.collapsed > .collapse-body { grid-template-rows: 0fr; opacity: 0; }

/* Primary queue panels: PR queue / For you / Your PRs outside.
   Collapsible sections that lead the review board. */
.qpanel { display: flex; flex-direction: column; }
.qhead {
  display: flex; align-items: center; gap: 8px; width: calc(100% + 16px);
  border: 0; background: transparent; color: var(--fg); cursor: pointer; font: inherit; text-align: left;
  padding: 5px 8px; margin: 0 -8px; border-radius: 6px; transition: background .15s;
}
.qhead:hover { background: var(--head-hover); }
.qdot { display: grid; place-items: center; width: 18px; height: 18px; flex: none; }
.qtitle { font-size: 13px; font-weight: 700; letter-spacing: .01em; }
.qmetric {
  margin-left: auto; display: inline-flex; align-items: center; line-height: 1; min-height: 20px;
  font-size: 11px; font-weight: 600; color: var(--muted);
  background: var(--surface); border: 1px solid var(--border); border-radius: 999px; padding: 0 9px;
}
.qmetric.capped { color: var(--accent); border-color: color-mix(in srgb, var(--accent) 35%, transparent); }
.qcaret { order: -1; display: grid; place-items: center; width: 18px; height: 18px; flex: none; color: var(--muted); opacity: .9; transition: transform .24s ease, color .15s, opacity .15s; }
.qhead:hover .qcaret { color: var(--fg); opacity: 1; }
.collapsible.collapsed .qcaret { transform: rotate(-90deg); }
.qsub { margin: 4px 0 10px; padding-left: 26px; color: var(--muted); font-size: 12px; line-height: 1.45; }
.qbody .grid { padding-top: 2px; }
.qbody .lane-empty { padding-left: 26px; }

/* Secondary reference groups (Community / Core team / Attention breakdown):
   collapsible, with a quieter header than the primary queues. */
.sect-group { padding-top: 11px; border-top: 1px solid var(--border); }
.sect-head {
  display: flex; align-items: center; gap: 8px; width: calc(100% + 16px);
  border: 0; background: transparent; color: inherit; cursor: pointer; font: inherit; text-align: left;
  padding: 4px 8px; margin: 0 -8px; border-radius: 6px; transition: background .15s;
}
.sect-head:hover { background: var(--head-hover); }
.sect-title { font-size: 11px; font-weight: 700; letter-spacing: .06em; text-transform: uppercase; color: var(--muted); }
.sect-icon { display: grid; place-items: center; width: 16px; height: 16px; flex: none; }
.sect-note { font-size: 11px; font-weight: 500; letter-spacing: 0; text-transform: none; color: var(--muted); opacity: .85; }
.sect-count {
  margin-left: auto; display: inline-flex; align-items: center; line-height: 1; min-height: 20px;
  font-size: 11px; color: var(--muted); background: var(--surface);
  border: 1px solid var(--border); border-radius: 999px; padding: 0 8px; font-weight: 600;
}
.sect-caret { order: -1; display: grid; place-items: center; width: 18px; height: 18px; flex: none; color: var(--muted); opacity: .9; transition: transform .24s ease, color .15s, opacity .15s; }
.sect-head:hover .sect-caret { color: var(--fg); opacity: 1; }
.collapsible.collapsed .sect-caret { transform: rotate(-90deg); }
.sect-count + .sect-caret { margin-left: 0; }
.sect-sub { margin: 5px 0 2px; padding-left: 0; color: var(--muted); font-size: 12px; line-height: 1.45; }
.dev-counts { display: grid; grid-template-columns: repeat(auto-fill, minmax(184px, 1fr)); gap: 6px; padding: 6px 0 2px; }
.dev-row {
  display: flex; align-items: center; gap: 10px; padding: 7px 10px;
  background: var(--card); border: 1px solid var(--border); border-radius: 8px;
}
.dev-main { display: flex; flex-direction: column; gap: 1px; min-width: 0; }
.dev-av { width: 26px; height: 26px; border-radius: 50%; border: 1px solid var(--border); flex: none; background: var(--surface-3); }
.dev-name { font-size: 12.5px; font-weight: 600; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
.dev-when { font-size: 10.5px; color: var(--muted); }
.dev-count {
  margin-left: auto; min-width: 22px; height: 20px; padding: 0 7px; flex: none;
  display: inline-flex; align-items: center; justify-content: center;
  background: var(--surface-3); border: 1px solid var(--border); border-radius: 999px;
  font-size: 11.5px; font-weight: 700; color: var(--fg);
}

.card {
  display: flex; flex-direction: column; gap: 8px; padding: 12px 14px;
  background: var(--card); border: 1px solid var(--border); border-radius: var(--radius);
  transition: border-color .15s, background .15s;
  break-inside: avoid; -webkit-column-break-inside: avoid; margin-bottom: 12px;
}
.card:hover { border-color: var(--border-strong); background: var(--card-hover); }
.card.card-urgent { border-color: var(--danger); border-inline-start-width: 3px; }
.urgent-badge {
  display: inline-flex; align-self: flex-start; padding: 2px 7px; border-radius: 999px;
  font-size: 11px; font-weight: 700; line-height: 1.4;
  color: color-mix(in srgb, var(--danger), var(--fg) 25%);
  background: color-mix(in srgb, var(--danger) 10%, var(--bg));
  border: 1px solid color-mix(in srgb, var(--danger) 45%, var(--border));
}
.card-main { display: flex; flex-direction: column; gap: 8px; }
.card-actions { display: flex; flex-wrap: wrap; gap: 6px; margin-top: 2px; }
.card-btn {
  display: inline-flex; align-items: center; gap: 5px;
  font: inherit; font-size: 11.5px; font-weight: 600; line-height: 1;
  padding: 5px 10px; border-radius: 7px; cursor: pointer;
  color: var(--fg); background: var(--surface-3); border: 1px solid var(--border);
  transition: border-color .15s, background .15s, opacity .15s;
}
.card-btn:hover { border-color: var(--border-strong); background: var(--card-hover); }
.card-btn:disabled, .card-btn.busy { opacity: .6; cursor: default; }
.card-btn.spin .cb-ico svg { animation: spin 1s linear infinite; }
.card-btn.done { color: var(--success); border-color: color-mix(in srgb, var(--success) 48%, transparent); background: color-mix(in srgb, var(--success) 12%, transparent); }
.card-btn.failed { color: var(--danger); border-color: color-mix(in srgb, var(--danger) 48%, transparent); background: color-mix(in srgb, var(--danger) 12%, transparent); }
.card-btn .cb-ico { display: inline-flex; }
.card-btn .cb-ico svg { width: 13px; height: 13px; }
/* Split button: main action + caret that opens a "where to run" menu. */
.cb-split { position: relative; display: inline-flex; align-items: stretch; }
.cb-split .cb-main { border-top-right-radius: 0; border-bottom-right-radius: 0; }
/* A GHES/EMU card has a single target (no caret), so its lone main button keeps full radius. */
.cb-split .cb-main:only-child { border-top-right-radius: 7px; border-bottom-right-radius: 7px; }
.cb-split .cb-caret { border-top-left-radius: 0; border-bottom-left-radius: 0; border-left: none; padding: 5px 5px; }
.cb-split .cb-caret svg { width: 12px; height: 12px; transition: transform .18s ease; }
.cb-split .cb-caret[aria-expanded="true"] { background: var(--card-hover); border-color: var(--border-strong); }
.cb-split .cb-caret[aria-expanded="true"] svg { transform: rotate(180deg); }
.cb-menu {
  position: fixed; top: 0; left: 0; z-index: 1000; min-width: 214px;
  display: flex; flex-direction: column; gap: 2px; padding: 5px;
  background: var(--bg); border: 1px solid var(--border-strong); border-radius: 9px;
  box-shadow: var(--shadow-floating);
}
.cb-menu[hidden] { display: none; }
.cb-menu-item {
  display: flex; align-items: center; gap: 9px; width: 100%; text-align: left;
  font: inherit; padding: 7px 9px; border-radius: 6px; border: none; cursor: pointer;
  color: var(--fg); background: transparent;
}
.cb-menu-item:hover { background: var(--card-hover); }
.cb-menu-item .cb-mi-ico { display: inline-flex; color: var(--muted); flex: none; }
.cb-menu-item .cb-mi-ico svg { width: 14px; height: 14px; }
.cb-mi-text { display: flex; flex-direction: column; gap: 1px; min-width: 0; }
.cb-mi-label { font-size: 12px; font-weight: 600; line-height: 1.2; }
.cb-mi-sub { font-size: 10.5px; font-weight: 400; color: var(--muted); line-height: 1.25; }
.card-top { display: flex; align-items: flex-start; gap: 8px; min-width: 0; }
.card-title { font-weight: 600; font-size: 13px; line-height: 1.35; color: var(--fg); min-width: 0; overflow-wrap: anywhere; word-break: break-word; }
.card-title:hover { color: var(--blue); }
.card-sub { display: flex; align-items: center; gap: 8px; color: var(--muted); font-size: 11.5px; }
.card-sub .repo { font-family: var(--mono); }
.avatar { width: 18px; height: 18px; border-radius: 50%; border: 1px solid var(--border); }
.reason { color: var(--muted); font-size: 12px; }
.pills { display: flex; flex-wrap: wrap; gap: 5px; }
.pills:empty { display: none; }
.linked-pr {
  display: flex; flex-direction: row; align-items: flex-start; gap: 7px; min-width: 0; padding: 2px 0;
  border-radius: 5px; color: var(--fg); font-size: 11.5px; font-weight: 600; line-height: 1.35;
}
.linked-pr:hover .linked-pr-title { color: var(--blue); text-decoration: underline; text-underline-offset: 2px; }
.linked-pr-icon { display: inline-flex; flex: none; margin-top: 1px; color: var(--muted); }
.linked-pr-icon.open { color: var(--success); }
.linked-pr-icon.merged { color: var(--purple); }
.linked-pr-icon svg { width: 14px; height: 14px; }
.linked-pr-title { min-width: 0; overflow-wrap: anywhere; }
.pill {
  --pill-tone: var(--muted);
  display: inline-flex; align-items: center; gap: 5px; font-size: 11px; font-weight: 500; line-height: 1;
  padding: 0 8px; min-height: 20px; border-radius: 999px; border: 1px solid transparent;
  /* The 25% foreground mix keeps small pill text above 4.5:1 with the standalone
     light fallback without losing the signal hue used across host themes. */
  color: color-mix(in srgb, var(--pill-tone), var(--fg) 25%);
}
/* Label-badge tones mirror pr-dashboard's signal pills (translucent wash + crisp ~50% colored border
   + saturated text), sourced from our semantic theme tokens. accent = sky blue (pr-dashboard maps
   Docs/Bots/Draft/Review-started to blue; purple stays reserved for brand). muted stays theme-neutral. */
.pill.success { --pill-tone: var(--success); background: color-mix(in srgb, var(--success) 14%, transparent); border-color: color-mix(in srgb, var(--success) 48%, transparent); }
.pill.warning { --pill-tone: var(--warning); background: color-mix(in srgb, var(--warning) 18%, transparent); border-color: color-mix(in srgb, var(--warning) 52%, transparent); }
.pill.danger  { --pill-tone: var(--danger); background: color-mix(in srgb, var(--danger) 15%, transparent);  border-color: color-mix(in srgb, var(--danger) 48%, transparent); }
.pill.accent  { --pill-tone: var(--blue); background: color-mix(in srgb, var(--blue) 14%, transparent);   border-color: color-mix(in srgb, var(--blue) 42%, transparent); }
.pill.info    { --pill-tone: var(--blue); background: color-mix(in srgb, var(--blue) 14%, transparent);   border-color: color-mix(in srgb, var(--blue) 42%, transparent); }
.pill.muted   { background: color-mix(in srgb, var(--muted) 10%, transparent); border-color: color-mix(in srgb, var(--muted) 20%, transparent); }

/* Rolling CI Health report */
/* CI health: switcher, "What's broken", repository pages */
.ci-switcher { max-width: 1320px; margin: 0 auto 14px; display: flex; flex-wrap: wrap; gap: 6px; }
.ci-repo-tab { align-items: center; }
.ci-repo-tab .health-drag { width: 18px; height: 25px; margin: 0 2px 0 0; }
.ci-switcher.ordering .health-drag { opacity: .55; pointer-events: none; }
.ci-navigation { max-width: 1320px; margin: 0 auto 14px; display: flex; flex-wrap: wrap; align-items: center; gap: 6px 12px; }
.ci-navigation .ci-switcher { margin: 0; }
.ci-navigation:has(> .ci-age:only-child:empty) { display: none; }
.ci-age { margin-left: auto; color: var(--muted); font-size: 11px; }
.ci-age:empty { display: none; }
.ci-chip {
  display: inline-flex; align-items: center; gap: 6px; padding: 4px 11px; font: inherit; font-size: 12px; font-weight: 600;
  color: var(--fg); background: var(--bg); border: 1px solid var(--border); border-radius: 999px; cursor: pointer;
}
.ci-chip:hover { border-color: var(--border-strong); }
.ci-chip.active { background: var(--fg); color: var(--bg); border-color: var(--fg); }
.ci-dot { flex: none; display: inline-block; width: 8px; height: 8px; border-radius: 50%; background: var(--muted); opacity: .55; }
.ci-dot.success { background: var(--success); opacity: 1; }
.ci-dot.warning { background: var(--warning); opacity: 1; }
.ci-dot.danger { background: var(--danger); opacity: 1; }
.ci-section { max-width: 1320px; margin: 0 auto 18px; }
.ci-section h2 { margin: 0 0 4px; font-size: 15px; font-weight: 700; }
.ci-section h3 { margin: 0 0 8px; font-size: 13px; font-weight: 700; }
.ci-section-note { margin: 0 0 8px; color: var(--muted); font-size: 12px; }
.ci-fresh { max-width: 1320px; margin: 8px auto 0; color: var(--muted); font-size: 11px; text-align: right; }
.ci-fresh:empty { display: none; }
.ci-fresh-old { color: var(--warning, var(--fg)); font-weight: 600; }
.ci-age-old { color: var(--danger); font-weight: 600; }
.ci-empty { display: flex; align-items: center; gap: 6px; margin: 0; padding: 10px 12px; color: var(--muted); background: var(--bg); border: 1px solid var(--border); border-radius: 8px; font-size: 12.5px; }
.ci-empty svg { width: 14px; height: 14px; color: var(--success); }
.health-unit-single { flex-direction: column; }
.ci-section.ci-lanes { max-width: none; }
.ci-table-wrap { overflow-x: auto; background: var(--bg); border: 1px solid var(--border); border-radius: 8px; margin-bottom: 10px; }
.ci-table caption { caption-side: top; text-align: left; padding: 8px 10px 2px; font-weight: 600; font-size: 12px; }
.ci-table { width: 100%; min-width: 640px; table-layout: fixed; border-collapse: collapse; font-size: 12.5px; }
.ci-table th:nth-child(1) { width: 34%; }
.ci-table th:nth-child(2) { width: 14%; }
.ci-table th:nth-child(3) { width: 18%; }
/* Bold only: the row's color is its 7-day status and must not tint the 48-hour number. */
.ci-table .ci-pct { font-weight: 700; color: var(--fg); }
.ci-table .ci-none { color: var(--muted); }
.ci-table th { padding: 7px 10px; text-align: left; color: var(--muted); font-size: 11px; font-weight: 600; border-bottom: 1px solid var(--border); white-space: nowrap; }
.ci-table th[scope="rowgroup"] { width: auto; background: var(--card); color: var(--fg); font-size: 12px; }
.ci-table td { padding: 7px 10px; border-bottom: 1px solid var(--border); vertical-align: top; font-variant-numeric: tabular-nums; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
.ci-table tr:last-child td { border-bottom: 0; }
.ci-table td:first-child { white-space: normal; }
.ci-lane-name { display: flex; align-items: center; gap: 7px; font-weight: 600; }
.ci-lane-name a { color: inherit; }
.ci-critical { font-size: 10.5px; font-weight: 600; color: var(--muted); border: 1px solid var(--border); border-radius: 999px; padding: 0 6px; }
.ci-table small { display: block; margin-left: 15px; color: var(--muted); font-size: 11px; }
.ci-runs { display: inline-flex; gap: 2px; vertical-align: middle; }
.ci-run { display: inline-grid; place-items: center; width: 15px; height: 17px; border-radius: 3px; font-size: 10.5px; font-weight: 700; line-height: 1; text-decoration: none; }
.ci-run.pass { color: var(--success); background: color-mix(in srgb, var(--success) 14%, transparent); }
.ci-run.fail { color: var(--danger); background: color-mix(in srgb, var(--danger) 14%, transparent); }
.ci-run.running { color: var(--warning); background: color-mix(in srgb, var(--warning) 18%, transparent); }
.ci-run.other { color: var(--muted); background: color-mix(in srgb, var(--muted) 14%, transparent); }
a.ci-run:hover { outline: 1px solid currentColor; }
.ci-table .ci-change { color: var(--muted); }
.ci-table td.ci-idle { color: var(--muted); }
.ci-table tr.danger td.ci-idle { color: var(--danger); font-weight: 600; }
/* Leave room for the sticky toolbar when an overview row scrolls its lane into view. */
.ci-lane-row { scroll-margin-top: 96px; }
.ci-head { margin-bottom: 10px; }
.ci-head-row { display: flex; align-items: flex-start; gap: 12px; flex-wrap: wrap; }
.ci-title { min-width: 0; flex: 1; }
.ci-title h3 { margin: 0; }
.ci-title p { margin: 3px 0 0; color: var(--muted); font-size: 12px; }
.ci-head .page-actions { flex-wrap: wrap; }
.ci-head a.btn { text-decoration: none; }
.ci-note { margin-top: 10px; padding: 8px 11px; color: var(--muted); background: var(--bg); border: 1px solid var(--border); border-radius: 8px; font-size: 12px; }
.ci-head .errbar { margin: 10px 0 0; border-radius: 8px; }
.ci-alerts > * { margin: 0 0 10px; border-radius: 8px; }
.ci-source { margin: 8px 0 0; color: var(--muted); font-size: 11px; overflow-wrap: anywhere; }
.ci-source code { font-size: 10.5px; }
.ci-lane-toggle {
  display: inline-flex; align-items: center; gap: 5px; padding: 0; border: 0; background: none;
  color: inherit; font: inherit; font-weight: 600; text-align: left; cursor: pointer;
}
.ci-lane-toggle::before { content: "▸"; color: var(--muted); font-size: 10px; transition: transform .15s; }
.ci-lane-toggle[aria-expanded="true"]::before { transform: rotate(90deg); }
.ci-lane-row { cursor: pointer; }
.ci-lane-row:hover > td { background: var(--hover, rgba(127, 127, 127, .08)); }
.ci-lane-row:hover .ci-lane-toggle { text-decoration: underline; }
.ci-table tr.ci-lane-detail > td { padding: 0 0 10px; white-space: normal; background: var(--bg); }
.ci-lane-panel { padding: 12px 16px; border: 1px solid var(--border); border-radius: 8px; }
.ci-lane-pipeline { display: block; text-align: right; margin-bottom: 5px; font-weight: 600; }
.ci-lane-metrics { display: grid; grid-template-columns: minmax(0, 1fr) auto minmax(0, 1fr); gap: 6px; }
.ci-lane-metric { display: grid; gap: 2px; padding: 6px 11px; border: 1px solid var(--border); border-radius: 8px; }
.ci-lane-metric.current { background: var(--surface); }
.ci-lane-metric strong { font: 600 14px var(--mono); }
.ci-lane-metric.current strong { font-size: 16px; }
.ci-lane-metric > span { font-size: 10px; font-weight: 600; }
.ci-lane-delta { display: grid; align-content: center; text-align: center; font-size: 11px; }
.ci-lane-metrics span, .ci-lane-panel small { color: var(--muted); }
.ci-lane-panel figure { margin: 8px 0; }
.ci-table .ci-lane-panel small { margin-left: 0; }
.ci-lane-chart { display: block; width: 100%; max-width: 760px; color: var(--muted); }
.ci-lane-chart text { fill: currentColor; font-size: 11px; }
.ci-lane-chart .grid { stroke: var(--border); }
.ci-lane-chart .trend { fill: var(--blue); stroke: var(--bg); }
.ci-lane-chart .trend.partial, .ci-lane-chart .empty { fill: var(--bg); stroke-width: 1.5; }
.ci-lane-chart .trend.partial { stroke: var(--blue); }
.ci-lane-chart .empty { stroke: currentColor; }
.ci-lane-chart .trend-line, .ci-lane-chart .trend-halo { fill: none; stroke: var(--blue); stroke-width: 2.5; stroke-linejoin: round; }
.ci-lane-chart .trend-halo { stroke: var(--bg); stroke-width: 5; }
.ci-lane-chart .incomplete-line { stroke-dasharray: 4 3; }
.ci-lane-chart .trend.incomplete { opacity: .7; }
.ci-lane-chart .partial-day { fill: currentColor; opacity: .09; }
.ci-lane-chart .daily-pass { fill: var(--success); stroke: var(--success); }
.ci-lane-chart .daily-fail { stroke: var(--danger); }
.ci-lane-chart .hatch-background { fill: var(--danger); }
.ci-lane-chart .hatch-line { stroke: var(--bg); stroke-width: 2; }
.ci-lane-chart .bar-outline { fill: none; stroke: var(--fg); stroke-width: .8; }
.ci-lane-chart .volume-bar { fill: currentColor; }
.ci-lane-notes, .ci-lane-values { margin-block: 8px; }

/* Repository and delivery health */
.health-shell {
  min-height: calc(100dvh - 106px); padding: 18px 20px 32px;
  background: var(--surface);
}
.health-grid {
  max-width: 1320px; margin: 0 auto;
  display: grid; grid-template-columns: repeat(auto-fit, minmax(min(100%, 380px), 1fr));
  gap: 12px; align-items: stretch;
}
.health-unit {
  position: relative; display: flex; min-width: 0; isolation: isolate;
  transform-origin: center;
  transition: transform .22s cubic-bezier(.2, .8, .2, 1), opacity .16s ease;
}
.health-unit-single > .health-card { width: 100%; }
.health-source-group {
  grid-column: span 2; display: block; padding: 10px;
  background: color-mix(in srgb, var(--bg), var(--fg) 3%);
  border: 1px solid var(--border); border-radius: 12px;
  box-shadow: 0 1px 2px color-mix(in srgb, var(--fg) 8%, transparent);
  transition:
    transform .22s cubic-bezier(.2, .8, .2, 1),
    box-shadow .22s cubic-bezier(.2, .8, .2, 1),
    border-color .16s ease,
    opacity .16s ease;
}
.health-source-group:hover { border-color: var(--border-strong); }
.health-group-head {
  display: flex; align-items: center; gap: 9px; min-width: 0; padding: 1px 2px 10px;
}
.health-group-title { min-width: 0; flex: 1; }
.health-group-title a, .health-group-title > span:first-child {
  display: block; overflow: hidden; color: var(--fg); font-size: 13.5px;
  font-weight: 650; line-height: 1.3; text-overflow: ellipsis; white-space: nowrap;
}
.health-group-title a:hover { color: var(--blue); }
.health-group-title small { display: block; margin-top: 1px; color: var(--muted); font-size: 10.5px; line-height: 1.3; }
.health-source-group .health-card { min-height: 252px; box-shadow: none; }
.rows-view .health-grid { grid-template-columns: minmax(0, 1fr); }
.rows-view .health-source-group { grid-column: auto; }
.rows-view .health-card { min-height: 0; }
.health-source-group .health-card:hover {
  border-color: var(--border-strong);
  box-shadow: 0 2px 8px color-mix(in srgb, var(--fg) 7%, transparent);
  transform: none;
}
.health-card {
  --health-tone: var(--muted);
  position: relative; display: flex; flex-direction: column; min-width: 0; min-height: 258px;
  color: var(--fg); background: var(--bg);
  border: 1px solid var(--border); border-radius: 12px;
  box-shadow: 0 1px 2px color-mix(in srgb, var(--fg) 8%, transparent);
  transition:
    transform .22s cubic-bezier(.2, .8, .2, 1),
    box-shadow .22s cubic-bezier(.2, .8, .2, 1),
    border-color .16s ease,
    opacity .16s ease;
}
.health-card:hover {
  border-color: var(--border-strong);
  box-shadow: 0 4px 12px color-mix(in srgb, var(--fg) 10%, transparent);
  transform: translateY(-1px);
}
.health-card:focus-within { border-color: color-mix(in srgb, var(--focus), var(--border) 25%); }
.health-card.healthy { --health-tone: var(--success); }
.health-card.failing { --health-tone: var(--danger); }
.health-card.degraded, .health-card.running { --health-tone: var(--warning); }
.health-grid.drag-active { cursor: grabbing; }
.health-grid.drag-active .health-unit { user-select: none; }
.health-unit.dragging {
  z-index: 3; opacity: .58; box-shadow: var(--shadow-floating);
  transform: scale(1.018) rotate(.35deg);
}
.health-unit.dragging > .health-card,
.health-unit.dragging.health-source-group { border-color: var(--focus); }
.health-unit.drag-before::after,
.health-unit.drag-after::after {
  content: ""; position: absolute; z-index: 4; top: 10px; bottom: 10px;
  width: 3px; border-radius: 999px; background: var(--focus);
  box-shadow: 0 0 0 3px color-mix(in srgb, var(--focus) 12%, transparent);
}
.health-unit.drag-before::after { left: -8px; }
.health-unit.drag-after::after { right: -8px; }
.health-source-group.drag-before::after,
.health-source-group.drag-after::after {
  left: 10px; right: 10px; width: auto; height: 3px; top: auto; bottom: auto;
}
.health-source-group.drag-before::after { top: -8px; }
.health-source-group.drag-after::after { bottom: -8px; }
.health-drag-ghost {
  position: fixed; top: -10000px; left: -10000px; z-index: 10000;
  opacity: .98; pointer-events: none; border-color: var(--focus);
  box-shadow: var(--shadow-floating); transform: rotate(.65deg) scale(1.015);
}
.health-grid.ordering .health-drag { opacity: .55; pointer-events: none; }
.health-card-top {
  display: flex; align-items: center; gap: 9px; min-width: 0; padding: 14px 14px 10px;
}
.health-drag {
  width: 26px; height: 32px; margin-left: -5px; flex: none; display: grid; place-items: center; padding: 0;
  color: var(--muted); opacity: .68; background: transparent;
  border: 1px solid transparent; border-radius: 6px; cursor: grab;
  transition: color .15s ease, opacity .15s ease, background .15s ease, transform .15s ease;
}
.health-unit:hover .health-drag, .health-drag:hover { opacity: 1; color: var(--fg); }
.health-drag:hover { background: var(--surface-3); }
.health-drag:disabled { opacity: .4; cursor: default; }
.health-drag:active { cursor: grabbing; transform: scale(.94); }
.health-drag:focus-visible { outline: 2px solid var(--focus); outline-offset: 1px; }
.health-drag::before {
  content: ""; width: 12px; height: 18px;
  background: radial-gradient(circle, currentColor 1.25px, transparent 1.5px) 0 0 / 6px 6px;
}
.health-provider {
  width: 28px; height: 28px; flex: none; display: grid; place-items: center; border-radius: 7px;
  color: var(--muted); background: var(--surface-3);
}
.health-provider svg { width: 15px; height: 15px; }
.health-title { min-width: 0; flex: 1; }
.health-title a, .health-title > span:first-child {
  display: block; font-size: 13.5px; font-weight: 650; line-height: 1.3; color: var(--fg);
  overflow: hidden; text-overflow: ellipsis; white-space: nowrap;
}
.health-title a:hover { color: var(--blue); }
.health-title .provider-name { display: block; color: var(--muted); font-size: 10.5px; line-height: 1.3; margin-top: 1px; }
.health-state {
  flex: none; display: inline-flex; align-items: center; gap: 6px; min-height: 24px; padding: 0 9px;
  color: color-mix(in srgb, var(--health-tone), var(--fg) 24%);
  background: color-mix(in srgb, var(--health-tone) 10%, var(--bg));
  border: 1px solid color-mix(in srgb, var(--health-tone) 34%, var(--border));
  border-radius: 999px; font-size: 10.5px; font-weight: 650;
}
.health-state-dot { width: 7px; height: 7px; border-radius: 50%; background: var(--health-tone); }
.health-card-body { display: flex; flex: 1; flex-direction: column; gap: 12px; padding: 0 14px 13px; }
.health-latest { min-width: 0; color: var(--muted); font-size: 11px; line-height: 1.4; }
.health-latest-line { display: flex; align-items: baseline; gap: 7px; min-width: 0; }
.health-latest b { min-width: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; color: var(--fg); font-weight: 650; }
.health-latest time { margin-left: auto; flex: none; color: var(--muted); }
.health-latest .commit-message { display: block; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; margin-top: 3px; }
.health-metrics {
  display: grid; grid-template-columns: 1fr 1fr 1.35fr; gap: 12px;
  padding-top: 10px; border-top: 1px solid var(--border-soft);
}
.health-metric { min-width: 0; }
.health-metric .k { display: block; color: var(--muted); font-size: 10px; line-height: 1.2; }
.health-metric .v {
  display: block; margin-top: 3px; color: var(--fg); font-family: var(--mono); font-size: 11.5px;
  font-weight: 650; overflow: hidden; text-overflow: ellipsis; white-space: nowrap;
}
.health-reasons { display: flex; flex-direction: column; gap: 5px; }
.health-reason-banner {
  display: flex; align-items: flex-start; gap: 8px; padding: 9px 10px;
  color: var(--fg); background: color-mix(in srgb, var(--health-tone) 7%, var(--bg));
  border: 1px solid color-mix(in srgb, var(--health-tone) 24%, var(--border));
  border-radius: 8px;
}
.health-reason-icon { display: inline-flex; flex: none; margin-top: 1px; color: var(--health-tone); }
.health-reason-icon svg { width: 14px; height: 14px; }
.health-reason-content { min-width: 0; }
.health-primary-reason {
  margin: 0; color: var(--fg); font-size: 11.5px; font-weight: 550; line-height: 1.45;
}
.health-primary-reason a { color: inherit; }
.health-primary-reason a:hover { color: var(--blue); }
.health-secondary-reasons { margin: 6px 0 0; padding: 0 0 0 15px; color: var(--muted); font-size: 10.5px; line-height: 1.45; }
.health-secondary-reasons li + li { margin-top: 3px; }
.health-details { margin-top: auto; color: var(--muted); font-size: 10.5px; }
.health-details summary {
  width: fit-content; min-height: 24px; display: inline-flex; align-items: center; gap: 3px;
  color: var(--muted); font-weight: 600; cursor: pointer; user-select: none;
  list-style: none;
}
.health-details summary::-webkit-details-marker { display: none; }
.health-details summary:hover { color: var(--fg); }
.health-details[open] summary { margin-bottom: 7px; color: var(--fg); }
.health-details-chevron { display: inline-flex; transition: transform .18s ease; }
.health-details-chevron svg { width: 12px; height: 12px; }
.health-details[open] .health-details-chevron { transform: rotate(180deg); }
.health-evidence { display: flex; flex-direction: column; gap: 6px; padding: 9px 10px; background: var(--surface); border-radius: 8px; }
.health-evidence a { display: flex; gap: 7px; align-items: baseline; min-width: 0; color: var(--muted); font-size: 10px; }
.health-evidence a:hover { color: var(--blue); }
.health-evidence .ev-label { color: var(--fg); font-weight: 600; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.health-evidence .ev-detail { margin-left: auto; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.health-actions {
  display: flex; flex-wrap: wrap; gap: 6px; padding: 10px 14px 12px;
  border-top: 1px solid var(--border-soft);
}
.health-actions .card-btn { min-height: 28px; background: var(--bg); box-shadow: 0 1px 0 color-mix(in srgb, var(--fg) 7%, transparent); }
.health-actions .card-btn:hover { background: var(--surface-3); }
.health-order-status {
  position: fixed; width: 1px; height: 1px; padding: 0; margin: -1px; overflow: hidden;
  clip: rect(0, 0, 0, 0); white-space: nowrap; border: 0;
}
.pipeline-add { display: grid; grid-template-columns: minmax(0, 1fr) minmax(120px, .34fr) 32px; gap: 8px; }
.pipeline-add input {
  min-width: 0; height: 32px; background: var(--bg); color: var(--fg); border: 1px solid var(--border);
  border-radius: 6px; padding: 0 10px; font-size: 12px;
}
.pipeline-add input:first-child { font-family: var(--mono); }
.pipeline-add input:focus { outline: 2px solid var(--focus); outline-offset: 1px; border-color: var(--focus); }
.pipeline-add button:disabled { opacity: .6; cursor: default; }
.pipeline-err { min-height: 18px; margin-top: 5px; color: var(--danger); font-size: 11.5px; }
.pipeline-list { list-style: none; margin: 8px 0 0; padding: 0; }
.pipeline-row { display: flex; align-items: center; gap: 9px; padding: 8px 6px; border-top: 1px solid var(--border); }
.pipeline-row:first-child { border-top: 0; }
.pipeline-main { min-width: 0; flex: 1; }
.pipeline-name { display: block; font-size: 12px; font-weight: 650; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.pipeline-meta { display: block; color: var(--muted); font-family: var(--mono); font-size: 10px; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }

/* Sub-page scaffold */
.page { padding: 16px; max-width: 760px; margin: 0 auto; }
.page-head { margin: 4px 2px 14px; }
.page-head h2 { margin: 0; font-size: 17px; font-weight: 700; }
.page-head p { margin: 4px 0 0; color: var(--muted); font-size: 12.5px; }
.page-actions { display: flex; align-items: center; gap: 8px; margin-left: auto; }

/* Settings form */
.section { background: var(--card); border: 1px solid var(--border); border-radius: 8px; padding: 14px 14px 12px; margin-bottom: 12px; }
.section.current { border-color: color-mix(in srgb, var(--accent) 45%, var(--border)); box-shadow: inset 3px 0 0 var(--accent); }
.section h3 { margin: 0 0 3px; font-size: 13px; display: flex; align-items: center; gap: 7px; }
.section h3 svg { color: var(--accent); }
.section .hint { margin: 0 0 10px; color: var(--muted); font-size: 11.5px; }
.section .hint b { color: var(--fg); }
.policy { display: flex; flex-direction: column; gap: 8px; margin: 0 0 12px; }
.policy-row {
  display: flex; gap: 9px; align-items: flex-start;
  background: var(--surface-3, color-mix(in srgb, var(--accent) 9%, transparent));
  border: 1px solid var(--border); border-radius: 8px; padding: 9px 11px;
  font-size: 11.5px; line-height: 1.5; color: var(--muted);
}
.policy-row svg { flex: none; width: 15px; height: 15px; margin-top: 1px; color: var(--accent); }
.policy-row b { color: var(--fg); font-weight: 600; }
.field label { display: block; font-size: 12px; font-weight: 600; margin-bottom: 5px; }
.field + .field { margin-top: 12px; }
.field textarea {
  width: 100%; min-height: 84px; resize: vertical; background: var(--bg); color: var(--fg);
  border: 1px solid var(--border); border-radius: 8px; padding: 9px; font-family: var(--mono); font-size: 11.5px; line-height: 1.6;
}
.field input[type=text] {
  width: 100%; background: var(--bg); color: var(--fg);
  border: 1px solid var(--border); border-radius: 6px; padding: 8px 9px; font-size: 12.5px;
}
.field textarea:focus, .field input[type=text]:focus { outline: 2px solid var(--focus); outline-offset: 1px; border-color: var(--focus); }

/* Watched-repository editor: add-input + plus, then a read-only list with inline edit/delete */
.repo-add { display: flex; gap: 8px; align-items: stretch; }
.repo-add input {
  flex: 1; height: 32px; background: var(--bg); color: var(--fg); border: 1px solid var(--border);
  border-radius: 6px; padding: 0 11px; font-size: 12.5px; font-family: var(--mono);
  transition: border-color .15s ease, box-shadow .15s ease;
}
.repo-add input::placeholder { color: var(--muted); font-family: var(--font); }
.repo-add input:focus { outline: 2px solid var(--focus); outline-offset: 1px; border-color: var(--focus); }
.repo-add-btn {
  flex: none; width: 32px; height: 32px; border-radius: 6px; border: 1px solid var(--green-border); cursor: pointer;
  background: var(--green); color: var(--white); display: grid; place-items: center;
  transition: background .15s ease, transform .1s ease;
}
.repo-add-btn:hover { background: var(--green-emphasis); }
.repo-add-btn:active { transform: translateY(1px); }
.repo-err {
  font-size: 11.5px; color: var(--danger); max-height: 0; opacity: 0; overflow: hidden;
  transition: max-height .2s ease, opacity .2s ease, margin-top .2s ease;
}
.repo-err.show { max-height: 22px; opacity: 1; margin-top: 8px; }
.repo-list { list-style: none; margin: 12px 0 0; padding: 0; }
.repo-empty { color: var(--muted); font-size: 12px; padding: 10px 2px 2px; }
.repo-row {
  display: flex; align-items: center; gap: 10px; min-height: 40px; padding: 6px 6px 6px 10px;
  border-top: 1px solid var(--border); border-radius: 8px; overflow: hidden;
  transition: background .15s ease;
}
.repo-row:first-child { border-top-color: transparent; }
.repo-row:hover { background: var(--card-hover); }
.repo-row:hover, .repo-row:hover + .repo-row { border-top-color: transparent; }
.repo-name { flex: 1; font-family: var(--mono); font-size: 12px; color: var(--fg); word-break: break-all; }
.repo-acts { display: inline-flex; gap: 2px; opacity: 0; transition: opacity .15s ease; }
.repo-row:hover .repo-acts, .repo-row.editing .repo-acts { opacity: 1; }
.repo-ico {
  width: 28px; height: 28px; border-radius: 6px; border: 1px solid transparent; background: transparent;
  color: var(--muted); display: grid; place-items: center; cursor: pointer;
  transition: background .15s ease, color .15s ease, border-color .15s ease;
}
.repo-ico:hover { background: var(--surface-2); color: var(--fg); border-color: var(--border); }
.repo-ico.danger:hover { color: var(--danger); border-color: color-mix(in srgb, var(--danger) 45%, transparent); }
.repo-ico.ok:hover { color: var(--success); border-color: color-mix(in srgb, var(--success) 45%, transparent); }
.repo-edit-input {
  flex: 1; background: var(--bg); color: var(--fg); border: 1px solid var(--focus); border-radius: 6px;
  padding: 7px 9px; font-family: var(--mono); font-size: 12px; outline: 2px solid var(--focus); outline-offset: 0;
}
.repo-row.added { animation: repoIn .26s cubic-bezier(.2,.7,.2,1); }
.repo-row.removing { animation: repoOut .18s ease forwards; pointer-events: none; }
@keyframes repoIn { from { opacity: 0; transform: translateY(-5px); } to { opacity: 1; transform: none; } }
@keyframes repoOut { from { opacity: 1; max-height: 60px; } to { opacity: 0; max-height: 0; min-height: 0; padding-top: 0; padding-bottom: 0; transform: translateX(10px); } }
.repo-add input.shake, .repo-edit-input.shake { animation: shake .3s ease; border-color: var(--danger); }
@keyframes shake { 0%,100% { transform: translateX(0); } 20% { transform: translateX(-5px); } 40% { transform: translateX(5px); } 60% { transform: translateX(-3px); } 80% { transform: translateX(3px); } }
.toggle-row { display: flex; align-items: center; justify-content: space-between; gap: 12px; padding: 9px 0; border-top: 1px solid var(--border); }
.toggle-row:first-of-type { border-top: 0; }
.toggle-row .tl { display: block; font-size: 12.5px; font-weight: 600; }
.toggle-row .td { display: block; font-size: 11.5px; color: var(--muted); margin-top: 1px; }
.switch { position: relative; width: 36px; height: 20px; flex: none; }
.switch input { opacity: 0; width: 0; height: 0; }
.slider { position: absolute; inset: 0; background: var(--border); border-radius: 999px; transition: .15s; }
.slider::before { content: ""; position: absolute; height: 14px; width: 14px; left: 3px; top: 3px; background: var(--white); border-radius: 50%; transition: .15s; }
.switch input:checked + .slider { background: var(--blue); }
.switch input:checked + .slider::before { transform: translateX(16px); }
.row-actions { display: flex; gap: 8px; justify-content: flex-end; align-items: center; }
.btn {
  display: inline-flex; align-items: center; justify-content: center; gap: 8px;
  height: 30px; padding: 0 12px; border: 1px solid var(--green-border); border-radius: 8px;
  color: var(--white); font-weight: 600; font-size: 12.5px; line-height: 1; background: var(--green); white-space: nowrap;
  transition: background .15s, transform .1s, border-color .15s, box-shadow .15s;
}
.btn:hover { background: var(--green-emphasis); }
.btn:active { transform: translateY(1px); }
.btn:focus-visible { outline: 2px solid var(--color-focus-outline, var(--blue)); outline-offset: 2px; }
.btn.ghost { background: var(--surface-3); border-color: var(--border-strong); color: var(--fg); }
.btn.ghost:hover { border-color: var(--border-strong); background: var(--card-hover); }
.btn.block { width: 100%; justify-content: center; }
/* Keyboard-hint chips, mirroring the app's Cancel/Continue affordances. */
.btn kbd {
  display: inline-flex; align-items: center; justify-content: center; min-width: 17px; height: 17px;
  padding: 0 4px; border-radius: 5px; font-family: var(--font-sans, inherit);
  font-size: 10.5px; font-weight: 600; line-height: 1; letter-spacing: .2px;
  border: 1px solid rgba(0,0,0,.16); background: rgba(0,0,0,.22); color: rgba(255,255,255,.95);
}
.btn.ghost kbd { border-color: var(--border-strong); background: var(--surface-3); color: var(--muted); }

/* Accounts */
.acct-intro { color: var(--muted); font-size: 12px; margin: 0 2px 12px; }
.acct-list { display: flex; flex-direction: column; gap: 10px; }
.acct-card { background: var(--card); border: 1px solid var(--border); border-radius: 8px; overflow: hidden; transition: border-color .15s, box-shadow .15s; }
.acct-card:hover { border-color: var(--border-strong); }
.acct-card.active { border-color: color-mix(in srgb, var(--green) 60%, var(--border)); box-shadow: inset 0 0 0 1px color-mix(in srgb, var(--green) 30%, transparent); }
.acct-head { display: flex; align-items: center; }
.acct-main {
  display: flex; align-items: center; gap: 12px; flex: 1; min-width: 0; text-align: left;
  padding: 12px 13px; background: transparent; color: var(--fg); border: 0;
}
.acct-main:disabled { opacity: .6; cursor: not-allowed; }
.acct-main > img { width: 36px; height: 36px; border-radius: 50%; border: 1px solid var(--border); flex: none; }
.acct-id { min-width: 0; flex: 1; }
.acct-name { font-size: 13.5px; font-weight: 700; display: flex; align-items: center; gap: 8px; flex-wrap: wrap; }
.acct-status { font-size: 11.5px; display: inline-flex; align-items: center; gap: 6px; }
.src-badges { display: inline-flex; gap: 5px; flex-wrap: wrap; }
.src-badge {
  font-size: 10px; font-weight: 700; letter-spacing: .02em; color: var(--muted);
  border: 1px solid var(--border); border-radius: 6px; padding: 1px 7px; background: var(--surface-3);
}
.acct-name .count { font-size: 10px; color: var(--muted); font-weight: 600; }
.acct-meta { font-size: 11.5px; color: var(--muted); margin-top: 3px; display: flex; align-items: center; gap: 8px; flex-wrap: wrap; }
.acct-meta .scopes { font-family: var(--mono); font-size: 10.5px; }
.acct-right { display: flex; align-items: center; gap: 12px; flex: none; padding-right: 13px; }
.use-tag { font-size: 11px; font-weight: 600; color: var(--success); display: inline-flex; align-items: center; gap: 5px; }
.caret {
  border: 0; background: transparent; color: var(--muted);
  width: 22px; height: 28px; border-radius: 6px; display: grid; place-items: center; flex: none;
  margin: 0; align-self: center; cursor: pointer;
  transition: transform .26s ease, color .15s;
}
.caret svg { width: 16px; height: 16px; }
.caret:hover { color: var(--fg); }
.acct-card.open .caret { transform: rotate(180deg); }

/* Expanding control */
.acct-detail { display: grid; grid-template-rows: 0fr; transition: grid-template-rows .26s ease, opacity .2s ease; opacity: 0; }
.acct-detail > .inner { overflow: hidden; }
.acct-card.open .acct-detail { grid-template-rows: 1fr; opacity: 1; }
.src-row { display: flex; align-items: center; gap: 10px; padding: 8px 13px; border-top: 1px solid var(--border); flex-wrap: wrap; }
.src-row .sname { font-size: 12px; font-weight: 600; display: inline-flex; align-items: center; gap: 7px; }
.src-row .schip { font-size: 9.5px; font-weight: 600; color: var(--muted); border: 1px solid var(--border); border-radius: 5px; padding: 0 5px; }
.src-row .smeta { margin-left: auto; font-size: 11px; color: var(--muted); display: inline-flex; align-items: center; gap: 10px; flex-wrap: wrap; justify-content: flex-end; }
.src-row .smeta .scopes { font-family: var(--mono); font-size: 10.5px; }

.rescan-btn { display: inline-flex; align-items: center; gap: 6px; border: 1px solid var(--border); background: var(--surface); color: var(--fg); border-radius: 6px; height: 30px; padding: 0 11px; font-size: 12.5px; font-weight: 600; }
.rescan-btn:hover { color: var(--fg); border-color: var(--border-strong); background: var(--surface-2); }
.rescan-btn:active { transform: translateY(1px); }
.rescan-btn.spin svg { animation: spin 1s linear infinite; }

/* Notifications */
.notif-list { display: flex; flex-direction: column; gap: 8px; }
.notif-card {
  display: flex; align-items: flex-start; gap: 10px; padding: 11px 12px;
  background: var(--card); border: 1px solid var(--border); border-radius: 8px;
  transition: border-color .15s, opacity .22s ease, transform .22s ease, margin .22s ease, max-height .22s ease, padding .22s ease;
  max-height: 120px; overflow: hidden;
}
.notif-card:hover { border-color: var(--border-strong); background: var(--card-hover); }
.notif-card.removing { opacity: 0; transform: translateX(14px); max-height: 0; padding-top: 0; padding-bottom: 0; margin-top: -8px; }
.notif-card .ndot { margin-top: 5px; width: 8px; height: 8px; border-radius: 50%; flex: none; }
.notif-card .nbody { min-width: 0; flex: 1; }
.notif-card .ntitle { display: block; font-size: 13px; font-weight: 600; overflow-wrap: anywhere; word-break: break-word; }
.notif-card .ndetail { display: block; font-size: 11.5px; color: var(--muted); margin-top: 2px; }
.notif-card .ndetail .repo { font-family: var(--mono); }
.notif-foot { margin-top: 14px; padding-top: 12px; border-top: 1px solid var(--border); display: flex; }
.linklike {
  display: inline-flex; align-items: center; gap: 7px; border: 0; background: transparent; cursor: pointer;
  color: var(--blue); font-family: inherit; font-size: 12.5px; font-weight: 500; padding: 4px 6px; margin: -4px -6px; border-radius: 6px;
  transition: background .15s, color .15s;
}
.linklike:hover { background: var(--surface); color: var(--fg); }
.linklike svg { width: 14px; height: 14px; }
.linklike:focus-visible { outline: 2px solid var(--focus); outline-offset: 1px; }
.dismiss {
  border: 1px solid transparent; background: transparent; color: var(--muted);
  width: 26px; height: 26px; border-radius: 6px; display: grid; place-items: center; flex: none;
  transition: color .15s, background .15s, border-color .15s;
}
.dismiss:hover { color: var(--fg); background: var(--surface-2); border-color: var(--border); }

/* Account chip */
.acct-chip {
  display: inline-flex; align-items: center; gap: 7px; height: 30px; padding: 0 9px;
  border: 1px solid var(--border); background: var(--surface); border-radius: 6px;
  color: var(--fg); font-size: 12px; font-weight: 600; max-width: 190px;
  transition: border-color .15s, background .15s;
}
.acct-chip:hover { border-color: var(--border-strong); background: var(--surface-2); }
.acct-chip.active { border-color: var(--border-strong); background: var(--surface-3); color: var(--fg); }
.acct-chip img { width: 19px; height: 19px; border-radius: 50%; border: 1px solid var(--border); flex: none; }
.acct-chip .name { overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.acct-chip .sdot { width: 7px; height: 7px; border-radius: 50%; flex: none; }

/* Stacked / overlapping avatars for multiple active accounts */
.stack { display: inline-flex; align-items: center; }
.stk-av { position: relative; display: inline-grid; place-items: center; margin-left: -7px; }
.stk-av:first-child { margin-left: 0; }
.stk-av .acct-av { width: 22px; height: 22px; border-radius: 50%; border: 2px solid var(--bg); display: block; background: var(--surface); object-fit: cover; }
.stk-more { margin-left: 6px; font-size: 11px; color: var(--muted); font-weight: 600; }
.ent-dot { position: absolute; right: -3px; bottom: -3px; width: 13px; height: 13px; border-radius: 50%; background: var(--blue); color: var(--white); display: grid; place-items: center; border: 2px solid var(--bg); }
.ent-dot svg { width: 8px; height: 8px; }
.acct-chip .stk-av .acct-av { width: 19px; height: 19px; }
.who .stk-av .acct-av { width: 24px; height: 24px; }
.who-name { font-weight: 600; }
.who-more { color: var(--muted); font-weight: 500; font-size: 12px; }

/* Enterprise badge - makes a non-github.com account obvious */
.ent-badge {
  display: inline-flex; align-items: center; gap: 4px; font-size: 10.5px; font-weight: 700; letter-spacing: .02em;
  color: color-mix(in srgb, var(--blue), var(--fg) 25%); background: color-mix(in srgb, var(--blue) 14%, transparent);
  border: 1px solid color-mix(in srgb, var(--blue) 34%, transparent); border-radius: 999px; padding: 1px 8px 1px 6px; white-space: nowrap;
}
.ent-badge svg { width: 11px; height: 11px; }
.ent-badge.sm { padding: 2px 5px; }
.acct-chip .ent-badge { height: 18px; }
.schip.ent { color: var(--blue); border-color: color-mix(in srgb, var(--blue) 40%, transparent); }

/* Per-account watched-repository editor (inside the account detail) */
.acct-repos { padding: 12px 13px 8px; border-top: 1px solid var(--border); }
.acct-repos-head { display: flex; align-items: center; gap: 8px; font-size: 12px; font-weight: 700; }
.acct-repos-head .rcount { font-size: 10px; font-weight: 600; color: var(--muted); background: var(--surface-3); border: 1px solid var(--border); border-radius: 999px; padding: 0 7px; }
.acct-repos-hint { margin: 3px 0 10px; color: var(--muted); font-size: 11px; }
.acct-repos-hint code { font-family: var(--mono); }
.src-list { border-top: 1px solid var(--border); }

/* Composed states */
.state { padding: 48px 20px; text-align: center; color: var(--muted); max-width: 460px; margin: 0 auto; }
.state .ico {
  width: 54px; height: 54px; border-radius: 14px; margin: 0 auto 14px; display: grid; place-items: center;
  background: var(--surface); border: 1px solid var(--border); color: var(--muted);
}
.state h2 { color: var(--fg); font-size: 17px; margin: 0 0 6px; }
.state p { margin: 0 auto; font-size: 13px; line-height: 1.55; }
.state .cmd { display: inline-block; margin-top: 14px; font-family: var(--mono); font-size: 12px; background: var(--surface); border: 1px solid var(--border); border-radius: 8px; padding: 7px 11px; color: var(--fg); }
.state .state-cta { margin-top: 16px; display: flex; gap: 8px; justify-content: center; }
.errbar { margin: 12px 16px 0; padding: 9px 12px; border-radius: 8px; background: color-mix(in srgb, var(--danger) 12%, transparent); border: 1px solid color-mix(in srgb, var(--danger) 35%, transparent); color: var(--danger); font-size: 11.5px; }
.errbar.loaderr { display: flex; align-items: center; gap: 8px; }
.errbar.loaderr[hidden] { display: none; }
.errbar-x { margin-left: auto; display: inline-flex; align-items: center; justify-content: center; padding: 2px; border: 0; border-radius: 6px; background: transparent; color: inherit; cursor: pointer; opacity: .75; }
.errbar-x:hover { opacity: 1; background: color-mix(in srgb, var(--danger) 18%, transparent); }
.errbar-x svg { width: 13px; height: 13px; }
.empty-lane { color: var(--muted); font-size: 12px; padding: 6px 0; }

/* Skeleton shimmer */
.sk { position: relative; display: inline-block; border-radius: 8px; background: var(--surface); overflow: hidden; }
.sk::after { content: ""; position: absolute; inset: 0; transform: translateX(-100%);
  background: linear-gradient(90deg, transparent, color-mix(in srgb, var(--fg) 8%, transparent), transparent);
  animation: shimmer 1.3s infinite; }
@keyframes shimmer { 100% { transform: translateX(100%); } }
.sk-tabs { width: 168px; height: 30px; margin-left: 6px; }
.sk-chip { width: 120px; height: 30px; }
.sk-btn { width: 30px; height: 30px; }
.sk-who { width: 130px; height: 22px; }
.sk-meta { width: 220px; height: 14px; }
.sk-stat { width: 96px; height: 26px; border-radius: 999px; }
.sk-dot { width: 10px; height: 10px; border-radius: 50%; }
.sk-lane-title { width: 150px; height: 16px; }
.sk-card { height: 96px; border-radius: var(--radius); display: block; width: 100%; }

@media (prefers-reduced-motion: reduce) {
  .view.forward, .view.back { animation: none; }
  .loadbar { transition: opacity .25s ease; }
  .sk::after { animation: none; }
  .iconbtn.spin svg, .rescan-btn.spin svg, .card-btn.spin .cb-ico svg { animation: none; }
  .caret, .acct-detail, .notif-card, .card, .lane-body, .lane-caret, .repo-row, .repo-acts, .repo-err, .repo-ico, .health-details-chevron { transition: none; }
  .repo-row.added, .repo-row.removing, .repo-add input.shake, .repo-edit-input.shake { animation: none; }
  .health-card, .health-card:hover, .health-unit, .health-unit:hover, .health-unit.dragging,
  .health-unit.drag-before, .health-unit.drag-after {
    transition: none; transform: none;
  }
}

@media (max-width: 820px) {
  .health-source-group { grid-column: span 1; }
}

@media (max-width: 600px) {
  .topbar { gap: 8px; padding: 10px 13px; }
  .brand-text { display: none; }
  .tabs { margin-left: 0; }
  .tab { padding: 5px 11px; }
  .refresh-pref { width: 30px; padding: 0; justify-content: center; }
  .refresh-pref .refresh-label { display: none; }
  .update-ready .update-detail { display: none; }
  .acct-chip { max-width: 150px; }
  .acct-chip .name { max-width: 70px; }
  .page { padding: 14px; }
  .health-shell { padding: 14px 12px 28px; }
  .health-grid { grid-template-columns: 1fr; }
  .health-unit.drag-before::after, .health-unit.drag-after::after {
    left: 10px; right: 10px; width: auto; height: 3px; top: auto; bottom: auto;
  }
  .health-unit.drag-before::after { top: -8px; }
  .health-unit.drag-after::after { bottom: -8px; }
  .pipeline-add { grid-template-columns: 1fr 32px; }
  .pipeline-add .pipeline-branch { grid-column: 1 / -1; grid-row: 2; }
}
@media (max-width: 470px) {
  .topbar { gap: 4px; padding: 10px 7px; }
  button.brand { display: none; }
  .tabs { gap: 1px; padding: 2px; }
  .tab { padding: 5px; font-size: 11.5px; }
  .acct-chip { padding: 0 5px; gap: 4px; }
  .acct-chip .name { display: none; }
  .tb-actions { gap: 4px; }
  #filters-btn { display: none; }
  .iconbtn { width: 28px; height: 28px; }
  .backbtn { height: 28px; }
}
`;

export const APP_JS = String.raw`
const app = document.getElementById("app");
// Deterministic top progress bar element (lives outside #app so re-renders don't drop it).
const loadbar = document.getElementById("loadbar");
let state = null;
let prefs = null;
let settingsPrefsRequest = null;
let settingsPrefsError = null;
let view = "queue";       // queue | settings | accounts | notifications | filters
let keysBound = false;
let cbMenuBound = false;
let prevRank = 0;
let refreshing = false;
// Count of overlapping withRefresh() calls in flight. The refresh button stays clickable and
// mode/account mutations also route through withRefresh, so several can run at once over one
// shared refreshing flag and one progress bar. We wind the shared UI down only when the LAST
// one settles (count returns to 0), never when whichever finishes first does.
let refreshInFlight = 0;
// Monotonic id assigned to each withRefresh() call in start order. Overlapping refreshes can
// reject out of order, and unlike the success path (gated by the server-assigned seq) a rejection
// carries no seq to order it. The catch gates on this so only the latest-started refresh may
// publish its failure: an older refresh that rejects after a newer one started must not paint a
// failure banner over the newer valid state (or over the newer refresh still settling).
let refreshGen = 0;
let rescanning = false;
let loadError = null;
let requestedMode = null;
let modeRequestGeneration = 0;
// A dashboard pushed over SSE while the user is on a form-bearing view (accounts editor,
// settings, etc.) is stashed here and applied when they return to the queue, so a
// background refresh never clobbers an in-progress edit.
let pendingState = null;
// Completed background snapshots wait here when automatic application is disabled. The SSE event
// carries metadata only; clicking Apply reads the already-computed complete snapshot from the server.
let updateAvailable = null;
let applyingUpdate = false;
let savingAutoApply = false;
let savingLayout = false;
let nextPollAt = null;
let pollCountdownTimer = null;
// Monotonic revision of the snapshot currently applied. fetchedAt is a wall-clock display
// timestamp and is unsafe as a stream key because overlapping requests can settle out of order.
// The server stamps a strictly increasing seq whenever semantic content changes; we apply only
// strictly-newer snapshots. -1 lets the first real snapshot (0+) always apply.
let lastAppliedSeq = -1;
// Record the revision of whatever snapshot was just assigned to state. Call at every point
// that adopts a server snapshot so later SSE pushes are ordered against it.
function adoptAppliedRev() {
  if (state && typeof state.seq === "number") lastAppliedSeq = state.seq;
}
function layoutRevision(value) {
  return Number.isSafeInteger(value?.layoutRevision) && value.layoutRevision >= 0 ? value.layoutRevision : 0;
}
function mergeLayoutPreference(nextPrefs) {
  if (!prefs || !nextPrefs || typeof nextPrefs !== "object") return nextPrefs;
  const currentRevision = layoutRevision(prefs);
  const nextRevision = layoutRevision(nextPrefs);
  // Dashboard revisions and HTTP response order do not order layout writes. Keep a pending
  // choice, or a newer committed layout, when an older preferences payload arrives.
  if (nextRevision < currentRevision || (savingLayout && nextRevision === currentRevision)) {
    return { ...nextPrefs, layout: prefs.layout, layoutRevision: currentRevision };
  }
  return nextPrefs;
}
function adoptState(payload) {
  state = payload.dashboard;
  prefs = mergeLayoutPreference(payload.prefs);
  loadError = null;
  adoptAppliedRev();
  const appliedSeq = state && state.seq;
  if (!updateAvailable || typeof appliedSeq !== "number" || appliedSeq >= updateAvailable.seq) {
    updateAvailable = null;
  }
}
function autoApplyEnabled() {
  return !prefs || prefs.autoApplyUpdates !== false;
}
function refreshTooltip() {
  if (ciReportVisible()) return "Check for newly published CI snapshots";
  if (typeof nextPollAt !== "number") return "Refresh now";
  const seconds = Math.max(0, Math.ceil((nextPollAt - Date.now()) / 1000));
  return "Refresh now (data will auto-update in " + seconds + "s)";
}
const expanded = new Set(); // account ids whose detail (sources + repos) is expanded
const collapsedLanes = new Set(); // lane ids the user collapsed (survives re-render + SSE)
const draftReposByAcct = {}; // account id -> working copy of that account's watched repos
const editingByAcct = {};    // account id -> index of the repo row being inline-edited, or -1
const repoSaveSeqByAcct = {}; // account id -> latest repository save request number
let pipelineUrlDraft = "";
let pipelineBranchDraft = "";
let pipelineError = "";
let pipelineSaving = false;
let draggedHealthId = null;
let healthOrderSaving = false;
let healthOrderAnnouncement = "";

// Agent actions still in flight, keyed by action kind and canonical PR/source identity,
// so a split can be tracked independently of its owning card's DOM node. The in-DOM busy state
// on the button is not enough on its own: a streamed 'state' event re-renders the card and hands
// back a fresh, enabled button mid-request, which a second click would use to re-queue the same
// agent action. cardActionBtn consults this set so the replacement split re-renders already
// disabled, and onCardAction clears the key once the request settles (matching the existing
// design where a later SSE refresh restores the default label).
const inflightActions = new Set();
function actionKey(kind, prUrl, prRepo, prNumber) {
  return String(kind) + "@" + (prUrl || (String(prRepo) + "#" + String(prNumber)));
}

const RANK = { queue: 0, notifications: 1, accounts: 1, settings: 1, filters: 1 };

const ICONS = {
  refresh: '<svg width="15" height="15" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M21 12a9 9 0 1 1-2.64-6.36"/><path d="M21 3v6h-6"/></svg>',
  gear: '<svg width="15" height="15" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><circle cx="12" cy="12" r="3"/><path d="M19.4 15a1.65 1.65 0 0 0 .33 1.82l.06.06a2 2 0 1 1-2.83 2.83l-.06-.06a1.65 1.65 0 0 0-1.82-.33 1.65 1.65 0 0 0-1 1.51V21a2 2 0 0 1-4 0v-.09A1.65 1.65 0 0 0 9 19.4a1.65 1.65 0 0 0-1.82.33l-.06.06a2 2 0 1 1-2.83-2.83l.06-.06a1.65 1.65 0 0 0 .33-1.82 1.65 1.65 0 0 0-1.51-1H3a2 2 0 0 1 0-4h.09A1.65 1.65 0 0 0 4.6 9a1.65 1.65 0 0 0-.33-1.82l-.06-.06a2 2 0 1 1 2.83-2.83l.06.06a1.65 1.65 0 0 0 1.82.33H9a1.65 1.65 0 0 0 1-1.51V3a2 2 0 0 1 4 0v.09a1.65 1.65 0 0 0 1 1.51 1.65 1.65 0 0 0 1.82-.33l.06-.06a2 2 0 1 1 2.83 2.83l-.06.06a1.65 1.65 0 0 0-.33 1.82V9a1.65 1.65 0 0 0 1.51 1H21a2 2 0 0 1 0 4h-.09a1.65 1.65 0 0 0-1.51 1z"/></svg>',
  bell: '<svg width="15" height="15" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M18 8A6 6 0 0 0 6 8c0 7-3 9-3 9h18s-3-2-3-9"/><path d="M13.73 21a2 2 0 0 1-3.46 0"/></svg>',
  bellBig: '<svg width="26" height="26" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round"><path d="M18 8A6 6 0 0 0 6 8c0 7-3 9-3 9h18s-3-2-3-9"/><path d="M13.73 21a2 2 0 0 1-3.46 0"/></svg>',
  chev: '<svg width="13" height="13" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.5" stroke-linecap="round" stroke-linejoin="round"><path d="M6 9l6 6 6-6"/></svg>',
  back: '<svg width="15" height="15" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.2" stroke-linecap="round" stroke-linejoin="round"><path d="M19 12H5"/><path d="M12 19l-7-7 7-7"/></svg>',
  check: '<svg width="15" height="15" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.5" stroke-linecap="round" stroke-linejoin="round"><path d="M20 6L9 17l-5-5"/></svg>',
  x: '<svg width="14" height="14" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.2" stroke-linecap="round" stroke-linejoin="round"><path d="M18 6L6 18"/><path d="M6 6l12 12"/></svg>',
  plus: '<svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.3" stroke-linecap="round" stroke-linejoin="round"><path d="M12 5v14"/><path d="M5 12h14"/></svg>',
  pencil: '<svg width="14" height="14" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M12 20h9"/><path d="M16.5 3.5a2.12 2.12 0 0 1 3 3L7 19l-4 1 1-4z"/></svg>',
  trash: '<svg width="14" height="14" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M3 6h18"/><path d="M19 6v14a2 2 0 0 1-2 2H7a2 2 0 0 1-2-2V6m3 0V4a2 2 0 0 1 2-2h4a2 2 0 0 1 2 2v2"/></svg>',
  users: '<svg width="24" height="24" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round"><path d="M17 21v-2a4 4 0 0 0-4-4H5a4 4 0 0 0-4 4v2"/><circle cx="9" cy="7" r="4"/><path d="M23 21v-2a4 4 0 0 0-3-3.87"/><path d="M16 3.13a4 4 0 0 1 0 7.75"/></svg>',
  alert: '<svg width="24" height="24" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round"><path d="M10.29 3.86L1.82 18a2 2 0 0 0 1.71 3h16.94a2 2 0 0 0 1.71-3L13.71 3.86a2 2 0 0 0-3.42 0z"/><line x1="12" y1="9" x2="12" y2="13"/><line x1="12" y1="17" x2="12.01" y2="17"/></svg>',
  eye: '<svg width="14" height="14" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M1 12s4-8 11-8 11 8 11 8-4 8-11 8-11-8-11-8z"/><circle cx="12" cy="12" r="3"/></svg>',
  merge: '<svg width="14" height="14" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><circle cx="18" cy="18" r="3"/><circle cx="6" cy="6" r="3"/><path d="M6 21V9a9 9 0 0 0 9 9"/></svg>',
  pulse: '<svg width="14" height="14" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><polyline points="22 12 18 12 15 21 9 3 6 12 2 12"/></svg>',
  xcircle: '<svg width="14" height="14" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><circle cx="12" cy="12" r="10"/><path d="M15 9l-6 6"/><path d="M9 9l6 6"/></svg>',
  chat: '<svg width="14" height="14" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M21 15a2 2 0 0 1-2 2H7l-4 4V5a2 2 0 0 1 2-2h14a2 2 0 0 1 2 2z"/></svg>',
  pr: '<svg width="14" height="14" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><circle cx="18" cy="18" r="3"/><circle cx="6" cy="6" r="3"/><path d="M13 6h3a2 2 0 0 1 2 2v7"/><line x1="6" y1="9" x2="6" y2="21"/></svg>',
  tag: '<svg width="14" height="14" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M20.59 13.41l-7.17 7.17a2 2 0 0 1-2.83 0L2 12V2h10l8.59 8.59a2 2 0 0 1 0 2.82z"/><line x1="7" y1="7" x2="7.01" y2="7"/></svg>',
  clock: '<svg width="14" height="14" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><circle cx="12" cy="12" r="10"/><path d="M12 6v6l4 2"/></svg>',
  dot2: '<svg width="14" height="14" viewBox="0 0 24 24" fill="currentColor"><circle cx="12" cy="12" r="4"/></svg>',
  building: '<svg width="11" height="11" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.2" stroke-linecap="round" stroke-linejoin="round"><rect x="4" y="2" width="16" height="20" rx="2"/><path d="M9 22v-4h6v4"/><path d="M8 6h.01M16 6h.01M12 6h.01M12 10h.01M12 14h.01M16 10h.01M16 14h.01M8 10h.01M8 14h.01"/></svg>',
  sparkle: '<svg width="14" height="14" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M11 3l1.9 5.1L18 10l-5.1 1.9L11 17l-1.9-5.1L4 10l5.1-1.9z"/><path d="M19 14l.7 1.9 1.9.7-1.9.7-.7 1.9-.7-1.9-1.9-.7 1.9-.7z"/></svg>',
  alertSm: '<svg width="14" height="14" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M10.29 3.86L1.82 18a2 2 0 0 0 1.71 3h16.94a2 2 0 0 0 1.71-3L13.71 3.86a2 2 0 0 0-3.42 0z"/><line x1="12" y1="9" x2="12" y2="13"/><line x1="12" y1="17" x2="12.01" y2="17"/></svg>',
  globe: '<svg width="14" height="14" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><circle cx="12" cy="12" r="10"/><line x1="2" y1="12" x2="22" y2="12"/><path d="M12 2a15.3 15.3 0 0 1 4 10 15.3 15.3 0 0 1-4 10 15.3 15.3 0 0 1-4-10 15.3 15.3 0 0 1 4-10z"/></svg>',
  usersSm: '<svg width="14" height="14" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M17 21v-2a4 4 0 0 0-4-4H5a4 4 0 0 0-4 4v2"/><circle cx="9" cy="7" r="4"/><path d="M23 21v-2a4 4 0 0 0-3-3.87"/><path d="M16 3.13a4 4 0 0 1 0 7.75"/></svg>',
  layers: '<svg width="14" height="14" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><polygon points="12 2 2 7 12 12 22 7 12 2"/><polyline points="2 17 12 22 22 17"/><polyline points="2 12 12 17 22 12"/></svg>',
  funnel: '<svg width="14" height="14" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><polygon points="22 3 2 3 10 12.46 10 19 14 21 14 12.46 22 3"/></svg>',
};

const LOGO = '<svg viewBox="0 0 32 32" fill="none" aria-hidden="true"><path d="M3.5 30C1.57 30 0 28.43 0 26.5C0 25.871 0.166 25.259 0.48 24.729L8.818 10.287L8.852 10.236L12.968 3.099C13.593 2.019 14.754 1.349 16 1.349C17.246 1.349 18.407 2.019 19.031 3.098L31.531 24.749C31.833 25.258 31.999 25.87 31.999 26.499C31.999 28.429 30.429 29.999 28.499 29.999L3.5 30Z" fill="#512BD4"/><path d="M25.33 18H16.99L16 16.28L13.13 11.31C13 11.09 12.82 10.9 12.58 10.77C11.87 10.35 10.95 10.6 10.53 11.32L14.7 4.10001C14.96 3.65001 15.44 3.35001 16 3.35001C16.56 3.35001 17.04 3.65001 17.3 4.10001L21.45 11.29L21.46 11.31L21.48 11.34L25.33 18Z" fill="#7455DD"/><path d="M30 26.5C30 27.33 29.33 28 28.5 28H20.17C21 28 21.67 27.33 21.67 26.5C21.67 26.23 21.59 25.97 21.47 25.75L17.3 18.53L16.99 18H25.33L29.8 25.75C29.93 25.97 30 26.23 30 26.5Z" fill="#9780E5"/><path d="M21.67 26.5C21.67 27.33 21 28 20.17 28H11.83C12.66 28 13.33 27.33 13.33 26.5C13.33 26.23 13.26 25.97 13.13 25.75C13.13 25.74 13.12 25.73 13.11 25.72L11.79 23.57L8.82004 18.72C8.55004 18.28 8.07004 18 7.54004 18H16.99L17.3 18.53L17.427 18.75L21.47 25.75C21.59 25.97 21.67 26.23 21.67 26.5Z" fill="#B9AAEE"/><path d="M13.33 26.5C13.33 27.33 12.66 28 11.83 28H3.5C2.67 28 2 27.33 2 26.5C2 26.23 2.07 25.97 2.2 25.75L6.24 18.75C6.51 18.29 7.01 18 7.54 18C8.07 18 8.55 18.28 8.82 18.72L11.79 23.57L13.11 25.72C13.12 25.73 13.13 25.74 13.13 25.75C13.26 25.97 13.33 26.23 13.33 26.5Z" fill="#DCD5F6"/><path d="M16.99 18H7.53999C7.00999 18 6.50999 18.29 6.23999 18.75L6.66999 18L10.49 11.39L10.53 11.33V11.32C10.95 10.6 11.87 10.35 12.58 10.77C12.82 10.9 13 11.09 13.13 11.31L16 16.28L16.99 18Z" fill="#9780E5"/></svg>';

const ACCT_STATUS = {
  ok: { tone: "success", label: "Full access" },
  partial: { tone: "warning", label: "Partial access" },
  limited: { tone: "warning", label: "No repo access" },
  failed: { tone: "danger", label: "Sign-in failed" },
};
const SRC_LABEL = { gh: "GitHub CLI", env: "Environment", copilot: "Copilot" };
function acctTone(a) { return (ACCT_STATUS[a && a.status] || ACCT_STATUS.failed).tone; }
function srcLabel(s) { return SRC_LABEL[s] || s; }

function esc(s) {
  return String(s).replace(/[&<>"']/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c]));
}
function safeHref(value) {
  try {
    const url = new URL(String(value || ""));
    return url.protocol === "https:" || url.protocol === "http:" ? esc(url.href) : "#";
  } catch {
    return "#";
  }
}
function timeAgo(iso) {
  const s = Math.floor((Date.now() - new Date(iso)) / 1000);
  if (s < 60) return s + "s ago";
  const m = Math.floor(s / 60); if (m < 60) return m + "m ago";
  const h = Math.floor(m / 60); if (h < 24) return h + "h ago";
  return Math.floor(h / 24) + "d ago";
}
function shortRepo(r) { const p = String(r).split("/"); return p[p.length - 1]; }
function cssEsc(s) { return (window.CSS && CSS.escape) ? CSS.escape(s) : String(s).replace(/[^\w-]/g, "\\$&"); }

// Neutral gray silhouette used when an avatar URL 404s (renamed users, bots,
// enterprise hosts the browser can't reach). Base64 keeps it safe inside both the
// double-quoted attribute and the single-quoted onerror JS string.
const FALLBACK_AVATAR = "data:image/svg+xml;base64,PHN2ZyB4bWxucz0iaHR0cDovL3d3dy53My5vcmcvMjAwMC9zdmciIHdpZHRoPSI0MCIgaGVpZ2h0PSI0MCIgdmlld0JveD0iMCAwIDQwIDQwIj48cmVjdCB3aWR0aD0iNDAiIGhlaWdodD0iNDAiIHJ4PSIyMCIgZmlsbD0iIzMwMzYzZCIvPjxjaXJjbGUgY3g9IjIwIiBjeT0iMTUuNSIgcj0iNi41IiBmaWxsPSIjOGI5NDllIi8+PHBhdGggZD0iTTguNSAzMy41YzAtNi40IDUuMi0xMC41IDExLjUtMTAuNXMxMS41IDQuMSAxMS41IDEwLjV6IiBmaWxsPSIjOGI5NDllIi8+PC9zdmc+";

// Build an <img> for an avatar, preferring the real avatarUrl from the API and
// degrading to github.com/<login>.png, then to the inline fallback on error.
function avatarTag(url, login, cls, size) {
  const px = size || 40;
  const src = url || ("https://github.com/" + encodeURIComponent(login || "github") + ".png?size=" + px);
  return '<img class="' + (cls || "avatar") + '" src="' + esc(src) + '" alt="" referrerpolicy="no-referrer" loading="lazy" ' +
    'onerror="this.onerror=null;this.src=\'' + FALLBACK_AVATAR + '\'" />';
}
function acctAvatar(a, size) {
  const url = a && a.avatarUrl ? a.avatarUrl : null;
  const login = a && a.login ? a.login : (typeof a === "string" ? a : "github");
  return avatarTag(url, login, "acct-av", size);
}

/* ---- data ---- */

// Parse a JSON response, surfacing the server's { error } message on any non-2xx
// (origin-guard 403, 500, etc.) instead of treating the error body as a successful
// payload. The loopback server always replies with JSON, but tolerate a missing or
// unparseable body so a raw failure still yields a useful message.
async function readJson(res) {
  const data = await res.json().catch(() => null);
  if (!res.ok) throw new Error((data && data.error) || ("Request failed (" + res.status + ")"));
  return data;
}

function loadSettingsPrefs() {
  if (settingsPrefsRequest) return settingsPrefsRequest;
  if (prefs) return Promise.resolve();
  settingsPrefsError = null;
  const request = (async () => {
    try {
      const data = await readJson(await fetch("api/prefs"));
      if (!data.prefs || typeof data.prefs !== "object") throw new Error("Invalid settings response");
      if (!prefs) {
        prefs = data.prefs;
        if (view === "settings") render();
      }
    } catch (e) {
      if (!prefs) {
        settingsPrefsError = String((e && e.message) || e);
        if (view === "settings") render();
      }
    }
  })();
  settingsPrefsRequest = request.finally(() => { settingsPrefsRequest = null; });
  return settingsPrefsRequest;
}

async function load() {
  // Capture the applied revision at request start. GET /api/state may be served stale-while-
  // revalidate and can still be in flight when an SSE 'state' event (applyPushedState) applies a
  // newer snapshot. If the GET then fails, publishing its error would paint a failure banner over
  // that newer valid state. Suppress the failure when a newer revision was applied after this
  // request started (the withRefresh catch gates the same class of race with its refreshGen id).
  const startSeq = lastAppliedSeq;
  let changed = false;
  try {
    const res = await fetch("api/state");
    const data = await readJson(res);
    // GET /api/state may be served stale-while-revalidate, so a cached seq N can settle after the
    // background stream already delivered seq N+1. Apply this response only when it is legacy (no seq)
    // or strictly newer than what we've already applied, so a late stale load can't roll
    // state/lastAppliedSeq backward. Mirrors the withRefresh/applyPushedState gate.
    const seq = data.dashboard && data.dashboard.seq;
    if (typeof seq !== "number" || seq > lastAppliedSeq) {
      if (view !== "queue" && (state || (view === "settings" && prefs))) stashPendingState(data);
      else {
        adoptState(data);
        changed = true;
      }
    }
  } catch (e) {
    // Only publish this failure if no newer revision was applied while the GET was pending. A late
    // failure from a superseded request must not clobber the newer valid state (or its banner).
    if (lastAppliedSeq === startSeq) {
      loadError = String((e && e.message) || e);
      changed = !(view === "settings" && prefs);
    }
  }
  if (changed) render(); else updateRefreshControls();
}

async function withRefresh(fn, deferWhileEditing = false) {
  const myGen = ++refreshGen;
  let changed = false;
  refreshInFlight++;
  refreshing = true; setLoading(true); beginProgress();
  try {
    const data = await fn();
    if (data && data.dashboard) {
      // Overlapping refreshes can resolve out of order: an older forced load may finish client-side
      // after a newer one. Apply this response only when it is legacy (no seq) or strictly newer than
      // what we've already applied, so a late older response can't roll state/lastAppliedSeq backward
      // (which would show stale data and corrupt later seq gates). Mirrors applyPushedState's gate.
      const seq = data.dashboard.seq;
      if (typeof seq !== "number" || seq > lastAppliedSeq) {
        if (deferWhileEditing && view !== "queue" && (state || (view === "settings" && prefs))) stashPendingState(data);
        else {
          adoptState(data);
          changed = true;
        }
      }
    }
  } catch (e) {
    // Publish this failure only if no newer refresh has started since. A late rejection from an
    // older overlapping refresh must not clobber the newer operation's state/banner — the success
    // path is seq-gated for the same reason, but rejections carry no seq, so gate on refreshGen.
    if (myGen === refreshGen) {
      loadError = String((e && e.message) || e);
      changed = !(deferWhileEditing && view !== "queue");
    }
  } finally {
    refreshInFlight--;
    // Only the last overlapping refresh winds down the shared UI. If an earlier one finished
    // this while a later forced load is still running, we must NOT clear refreshing or fade
    // the bar out from under it — just re-render to show whatever data this call applied.
    // The SSE 'progress' stream is the normal bar driver (setProgress -> endProgress at
    // done>=total); ending here is the backstop for when it never delivers a terminal event
    // (SSE disconnected, or this refresh joined a background compute started with
    // progress:false, which emits no progress events).
    if (refreshInFlight === 0) { refreshing = false; endProgress(); }
    if (changed) render(); else updateRefreshControls();
  }
}

function setLoading(on) {
  const rb = document.getElementById("refresh-btn");
  if (rb) rb.classList.toggle("spin", on);
}

function updateRefreshControls() {
  const rb = document.getElementById("refresh-btn");
  if (rb) {
    rb.classList.toggle("spin", refreshing);
    const tooltip = refreshTooltip();
    rb.dataset.tooltip = tooltip;
    rb.setAttribute("aria-label", tooltip);
  }

  const auto = document.getElementById("auto-apply-btn");
  const enabled = autoApplyEnabled();
  if (auto) {
    auto.classList.toggle("active", enabled);
    auto.setAttribute("aria-checked", enabled ? "true" : "false");
    auto.title = enabled
      ? "Background updates apply automatically"
      : "Background updates wait until you apply them";
    auto.disabled = savingAutoApply;
  }

  const apply = document.getElementById("apply-update-btn");
  if (apply) {
    apply.hidden = !hasPendingUpdate() || enabled;
    apply.disabled = applyingUpdate;
    apply.classList.toggle("busy", applyingUpdate);
  }
}

/* ---- deterministic progress bar ----
   Driven by SSE 'progress' events ({ done, total }). beginProgress shows a small sliver
   for instant feedback; setProgress advances the fill; endProgress completes to 100% then
   fades. All are no-ops when #loadbar is absent (e.g. the render test harness). */
let progFadeTimer = null;
let progResetTimer = null;
function beginProgress() {
  if (!loadbar) return;
  if (progFadeTimer) { clearTimeout(progFadeTimer); progFadeTimer = null; }
  if (progResetTimer) { clearTimeout(progResetTimer); progResetTimer = null; }
  loadbar.classList.add("active");
  const w = parseFloat(loadbar.style.width) || 0;
  // Start (or restart from a faded-out state) with a visible sliver.
  if (w <= 0 || w >= 100) loadbar.style.width = "8%";
}
function setProgress(done, total) {
  if (!loadbar) return;
  beginProgress();
  const pct = total > 0 ? Math.max(8, Math.min(100, Math.round((done / total) * 100))) : 8;
  loadbar.style.width = pct + "%";
  // Overlapping loads can finish in any order. Keep the bar visible until the last refresh
  // settles; withRefresh's finally remains the backstop if a terminal tick is missed.
  if (total > 0 && done >= total && refreshInFlight <= 1) { endProgress(); }
}
function endProgress() {
  if (!loadbar) return;
  // Clear any in-flight fade/reset timers so a second call (SSE completion followed by the
  // withRefresh finally backstop, or vice versa) can't leave a dangling timer that fires a
  // duplicate fade after the bar has already reset.
  if (progFadeTimer) { clearTimeout(progFadeTimer); progFadeTimer = null; }
  if (progResetTimer) { clearTimeout(progResetTimer); progResetTimer = null; }
  loadbar.style.width = "100%";
  // Fill to 100%, hold briefly, fade out, then reset width so the next cycle grows from
  // the left again rather than snapping back visibly.
  progFadeTimer = setTimeout(() => {
    loadbar.classList.remove("active");
    progResetTimer = setTimeout(() => { loadbar.style.width = "0"; }, 260);
  }, 220);
}

// Apply a dashboard pushed over SSE. Guarded so background updates never disrupt an active
// edit: while off the queue we stash it (applied on return); duplicate final snapshots are
// dropped; and scroll position is preserved across the re-render.
function applyPushedState(payload) {
  if (!payload || !payload.dashboard) return;
  if (view !== "queue") {
    if (!state && !(view === "settings" && prefs)) { adoptState(payload); render(); }
    else stashPendingState(payload);
    return;
  }
  if (requestedMode && payload.dashboard.mode !== requestedMode) return;
  const seq = payload.dashboard.seq;
  if (typeof seq === "number" && seq <= lastAppliedSeq) {
    // Stale or duplicate: the request response may have already applied this snapshot, or an older
    // overlapping request settled late. Never overwrite the newer state already on screen.
    return;
  }
  // The order endpoint broadcasts the same card snapshot that the optimistic render already
  // shows. Adopt its revision and preferences without rebuilding the grid, which would cancel
  // the in-progress FLIP animation and appear as a flash.
  if (healthOrderSaving && sameRenderedHealthDashboard(state, payload.dashboard)) {
    state = payload.dashboard; prefs = mergeLayoutPreference(payload.prefs); loadError = null;
    adoptAppliedRev();
    return;
  }
  // Keep the first useful partial board interactive rather than rebuilding it for every
  // repository completion. The progress bar continues to update until the final board arrives.
  if (state?.loading && payload.dashboard.loading && state.mode === payload.dashboard.mode &&
      (partialHasResults(state) ||
       (!partialHasResults(payload.dashboard) && (state.errors?.length || !payload.dashboard.errors?.length)))) return;
  applyState(payload);
}

function stashPendingState(payload) {
  const seq = payload.dashboard?.seq;
  const pendingSeq = pendingState?.dashboard?.seq;
  if (typeof seq !== "number" || typeof pendingSeq !== "number" || seq > pendingSeq) pendingState = payload;
}

function partialHasResults(dashboard) {
  const attention = dashboard.attention;
  return !!(dashboard.health?.items?.length ||
    dashboard.lanes?.some((lane) => lane.items?.length) ||
    attention?.focus?.length || attention?.forMe?.length || attention?.community?.length ||
    attention?.focusExclusions?.length || attention?.buckets?.some((bucket) => bucket.items?.length));
}

function sameRenderedHealthDashboard(left, right) {
  if (left?.mode !== "health" || right?.mode !== "health") return false;
  return left.loading === right.loading
    && JSON.stringify(left.health ?? null) === JSON.stringify(right.health ?? null)
    && JSON.stringify(left.errors ?? []) === JSON.stringify(right.errors ?? []);
}
function applyState(payload) {
  const scroller = document.scrollingElement;
  const top = scroller ? scroller.scrollTop : 0;
  adoptState(payload);
  render();
  if (top && scroller) scroller.scrollTop = top;
}

async function postJSON(path, body) {
  const res = await fetch(path, { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify(body || {}) });
  return readJson(res);
}

function onUpdateAvailable(payload) {
  if (!payload || typeof payload.seq !== "number" || payload.seq <= lastAppliedSeq) return;
  if (!updateAvailable || payload.seq > updateAvailable.seq) updateAvailable = payload;
  updateRefreshControls();
}

function onPreferences(nextPrefs) {
  if (!nextPrefs || typeof nextPrefs !== "object") return;
  const showSettings = view === "settings" && !prefs;
  const wasEnabled = autoApplyEnabled();
  prefs = mergeLayoutPreference(nextPrefs);
  reconcilePendingLayout();
  updateCiReportVisibility();
  if (showSettings) render();
  updateRefreshControls();
  applyLayout();
  if (!wasEnabled && autoApplyEnabled() && hasPendingUpdate()) {
    applyAvailableUpdate();
  }
}

function onSnapshot(payload) {
  onPollSchedule(payload);
  const showSettings = view === "settings" && !prefs;
  // Display preferences can change without advancing the dashboard revision.
  if (payload?.prefs && typeof payload.prefs === "object") {
    prefs = mergeLayoutPreference(payload.prefs);
    reconcilePendingLayout();
    updateCiReportVisibility();
    applyLayout();
    // The settings form waits for preferences, and loadSettingsPrefs skips rendering once prefs
    // exist, so show it as soon as any snapshot supplies them (even one with a stale revision).
    if (showSettings) render();
  }
  if (!payload || typeof payload.seq !== "number" || payload.seq <= lastAppliedSeq) return;
  // Initial load already reads the complete cache. On reconnect, replay either applies the missed
  // state automatically or restores the pending-update affordance without touching the board.
  if (!state) return;
  if (autoApplyEnabled()) load(); else onUpdateAvailable(payload);
}

function onPollSchedule(payload) {
  const value = Number(payload && payload.nextPollAt);
  if (!Number.isFinite(value) || value <= 0) return;
  nextPollAt = value;
  if (!pollCountdownTimer) {
    pollCountdownTimer = setInterval(updateRefreshControls, 1000);
  }
  updateRefreshControls();
}

async function applyAvailableUpdate() {
  if (!hasPendingUpdate() || applyingUpdate) return;
  if (pendingCiReport && ciReportVisible()) {
    applyCiReport(pendingCiReport);
    updateRefreshControls();
  }
  if (!updateAvailable) return;
  applyingUpdate = true;
  updateRefreshControls();
  try {
    const res = await fetch("api/state");
    const data = await readJson(res);
    const seq = data.dashboard && data.dashboard.seq;
    if (view !== "queue") {
      pendingState = data;
      prefs = mergeLayoutPreference(data.prefs);
      reconcilePendingLayout();
      applyLayout();
      updateAvailable = null;
    } else if (typeof seq !== "number" || seq > lastAppliedSeq) {
      applyState(data);
    } else {
      prefs = mergeLayoutPreference(data.prefs);
      reconcilePendingLayout();
      applyLayout();
      updateAvailable = null;
    }
  } catch (e) {
    loadError = String((e && e.message) || e);
    if (view === "queue") render();
  } finally {
    applyingUpdate = false;
    updateRefreshControls();
  }
}

async function toggleAutoApply() {
  if (savingAutoApply) return;
  const previous = autoApplyEnabled();
  const enabled = !previous;
  prefs = { ...(prefs || {}), autoApplyUpdates: enabled };
  savingAutoApply = true;
  updateRefreshControls();
  try {
    const data = await postJSON("api/auto-apply", { enabled });
    if (data && data.prefs) {
      prefs = mergeLayoutPreference(data.prefs);
      reconcilePendingLayout();
      applyLayout();
    }
    if (enabled && hasPendingUpdate()) await applyAvailableUpdate();
  } catch (e) {
    prefs = { ...(prefs || {}), autoApplyUpdates: previous };
    loadError = String((e && e.message) || e);
    render();
  } finally {
    savingAutoApply = false;
    updateRefreshControls();
  }
}

function reconcilePendingLayout() {
  // Deferred dashboard data must not restore a layout superseded by a preference update.
  if (pendingState) {
    pendingState = {
      ...pendingState,
      prefs: { ...pendingState.prefs, layout: prefs?.layout, layoutRevision: layoutRevision(prefs) },
    };
  }
}

function applyLayout() {
  app.classList.toggle("rows-view", prefs?.layout === "rows");
  const select = document.getElementById("layout-select");
  if (select) {
    select.value = prefs?.layout === "rows" ? "rows" : "grid";
    select.disabled = savingLayout || !prefs;
  }
  layoutGrids();
}

async function setLayout(layout) {
  if (!prefs || savingLayout || (layout !== "grid" && layout !== "rows")) return;
  const previous = prefs?.layout === "rows" ? "rows" : "grid";
  const previousRevision = layoutRevision(prefs);
  if (layout === previous) return;
  prefs = { ...(prefs || {}), layout };
  reconcilePendingLayout();
  savingLayout = true;
  applyLayout();
  try {
    const data = await postJSON("api/layout", { layout });
    if (!data?.prefs || !["grid", "rows"].includes(data.prefs.layout) ||
        !Number.isSafeInteger(data.prefs.layoutRevision) || data.prefs.layoutRevision < 0) {
      throw new Error("Invalid layout response");
    }
    // The response can predate other preference updates; only its layout belongs to this save.
    onPreferences({ ...prefs, layout: data.prefs.layout, layoutRevision: data.prefs.layoutRevision });
  } catch (e) {
    if (layoutRevision(prefs) === previousRevision) {
      prefs = { ...(prefs || {}), layout: previous };
    }
    reconcilePendingLayout();
    loadError = String((e && e.message) || e);
    updateLoadErrorBanner();
  } finally {
    savingLayout = false;
    applyLayout();
  }
}

async function openLinkedPr(link) {
  if (!link || link.classList.contains("busy")) return;
  link.classList.add("busy");
  try {
    await postJSON("api/open-pr", { url: link.href });
  } catch (e) {
    loadError = String((e && e.message) || e);
    render();
  } finally {
    link.classList.remove("busy");
  }
}

const refresh = () => withRefresh(() => postJSON("api/refresh"));
function setMode(mode) {
  const alreadySelected = !requestedMode && state && state.mode === mode;
  if (alreadySelected && view === "queue") return;
  requestedMode = mode;
  goView("queue", false);
  if (alreadySelected) {
    requestedMode = null;
    return;
  }
  // Send every selection immediately: the server can return a cached board even while a
  // different mode is still loading. Older responses cannot clear the latest selection.
  const generation = ++modeRequestGeneration;
  return withRefresh(async () => {
    const data = await postJSON("api/mode", { mode });
    return generation === modeRequestGeneration ? data : null;
  }, true).finally(() => {
    if (generation === modeRequestGeneration) {
      const needsRender = !state || state.mode !== requestedMode;
      requestedMode = null;
      if (needsRender && view === "queue") render();
      else updateCiReportVisibility();
    }
  });
}
const toggleAccountActive = (id, active) => withRefresh(() => postJSON("api/account/toggle", { id, active }));

function captureSettingsDraft() {
  const release = document.getElementById("release-input");
  const showDrafts = document.getElementById("s-drafts");
  const detachedSessions = document.getElementById("s-detached");
  const healthRefresh = document.getElementById("s-health-refresh");
  const reviewRequested = document.getElementById("n-review");
  const readyToMerge = document.getElementById("n-ready");
  const changesRequested = document.getElementById("n-changes");
  const ciFailing = document.getElementById("n-ci");
  if (!release || !showDrafts || !reviewRequested || !readyToMerge || !changesRequested || !ciFailing) return null;
  return {
    release: release.value,
    showDrafts: showDrafts.checked,
    detachedSessions: detachedSessions?.checked ?? false,
    healthRefresh: healthRefresh?.value,
    notifications: {
      reviewRequested: reviewRequested.checked,
      readyToMerge: readyToMerge.checked,
      changesRequested: changesRequested.checked,
      ciFailing: ciFailing.checked,
    },
  };
}

function restoreSettingsDraft(draft) {
  if (!draft) return;
  const release = document.getElementById("release-input");
  const showDrafts = document.getElementById("s-drafts");
  const detachedSessions = document.getElementById("s-detached");
  const healthRefresh = document.getElementById("s-health-refresh");
  const reviewRequested = document.getElementById("n-review");
  const readyToMerge = document.getElementById("n-ready");
  const changesRequested = document.getElementById("n-changes");
  const ciFailing = document.getElementById("n-ci");
  if (release) release.value = draft.release;
  if (showDrafts) showDrafts.checked = draft.showDrafts;
  if (detachedSessions) detachedSessions.checked = draft.detachedSessions;
  if (healthRefresh && draft.healthRefresh) healthRefresh.value = draft.healthRefresh;
  if (reviewRequested) reviewRequested.checked = draft.notifications.reviewRequested;
  if (readyToMerge) readyToMerge.checked = draft.notifications.readyToMerge;
  if (changesRequested) changesRequested.checked = draft.notifications.changesRequested;
  if (ciFailing) ciFailing.checked = draft.notifications.ciFailing;
}

async function mutateAzurePipeline(path, body, clearDraft) {
  if (pipelineSaving) return;
  // Pipeline state requires a full render, which otherwise rebuilds the rest of Settings
  // from persisted preferences and discards edits that have not been saved yet.
  let settingsDraft = captureSettingsDraft();
  pipelineSaving = true;
  pipelineError = "";
  render();
  restoreSettingsDraft(settingsDraft);
  try {
    const data = await postJSON(path, body);
    if (data && data.prefs) prefs = mergeLayoutPreference(data.prefs);
    if (data && data.dashboard) {
      const seq = data.dashboard.seq;
      if (typeof seq !== "number" || seq > lastAppliedSeq) {
        state = data.dashboard;
        adoptAppliedRev();
      }
    }
    if (clearDraft) {
      pipelineUrlDraft = "";
      pipelineBranchDraft = "";
    }
    loadError = null;
  } catch (error) {
    pipelineError = String((error && error.message) || error || "Pipeline update failed");
  } finally {
    settingsDraft = captureSettingsDraft() || settingsDraft;
    pipelineSaving = false;
    render();
    restoreSettingsDraft(settingsDraft);
  }
}

function addAzurePipeline() {
  const url = pipelineUrlDraft.trim();
  const branch = pipelineBranchDraft.trim();
  if (!url) {
    const settingsDraft = captureSettingsDraft();
    pipelineError = "Enter an Azure DevOps pipeline or build URL.";
    render();
    restoreSettingsDraft(settingsDraft);
    return;
  }
  return mutateAzurePipeline("api/health/pipeline/add", { url, branch: branch || undefined }, true);
}

function removeAzurePipeline(id) {
  if (!id) return;
  return mutateAzurePipeline("api/health/pipeline/remove", { id }, false);
}

function currentHealthItems() {
  return Array.isArray(state?.health?.items) ? state.health.items : [];
}

function healthRepositoryGroups(items = currentHealthItems()) {
  const groups = new Map();
  for (const item of items) {
    const id = item?.groupId || item?.id;
    if (!id) continue;
    let group = groups.get(id);
    if (!group) {
      group = {
        id,
        name: item.groupName || item.repository?.name || item.repository || item.name || "Health source",
        items: [],
      };
      groups.set(id, group);
    }
    group.items.push(item);
  }
  return [...groups.values()];
}

function flattenHealthGroups(groups) {
  return groups.flatMap((group) => group.items);
}

function healthSourceName(item) {
  return item?.name || item?.repository || "Health source";
}

function focusHealthHandle(id) {
  requestAnimationFrame(() => {
    const handle = Array.from(document.querySelectorAll("[data-health-drag]"))
      .find((candidate) => candidate.dataset.healthDrag === id);
    if (handle) handle.focus();
  });
}

function clearHealthDragMarkers() {
  document.querySelectorAll(".health-unit").forEach((unit) => {
    unit.classList.remove("dragging", "drag-before", "drag-after");
  });
}

function clearHealthDropMarkers() {
  document.querySelectorAll(".health-unit").forEach((unit) => {
    unit.classList.remove("drag-before", "drag-after");
    delete unit.dataset.dropAfter;
  });
}

function setHealthDropMarker(card, after) {
  const marker = after ? "drag-after" : "drag-before";
  if (card.classList.contains(marker) && card.dataset.dropAfter === String(after)) return false;
  clearHealthDropMarkers();
  card.classList.add(marker);
  card.dataset.dropAfter = String(after);
  return true;
}

function captureHealthLayout() {
  const positions = new Map();
  document.querySelectorAll(".health-unit[data-health-group-id]").forEach((unit) => {
    positions.set(unit.dataset.healthGroupId, unit.getBoundingClientRect());
  });
  return positions;
}

function animateHealthLayout(previous) {
  if (!previous.size) return;
  if (window.matchMedia && window.matchMedia("(prefers-reduced-motion: reduce)").matches) return;
  document.querySelectorAll(".health-unit[data-health-group-id]").forEach((unit) => {
    const before = previous.get(unit.dataset.healthGroupId);
    if (!before || typeof unit.animate !== "function") return;
    const after = unit.getBoundingClientRect();
    const x = before.left - after.left;
    const y = before.top - after.top;
    if (Math.abs(x) < 1 && Math.abs(y) < 1) return;
    unit.animate(
      [
        { transform: "translate(" + x + "px, " + y + "px)", opacity: .82 },
        { transform: "translate(0, 0)", opacity: 1 },
      ],
      { duration: 280, easing: "cubic-bezier(.2, .8, .2, 1)" },
    );
  });
}

function renderHealthOrderTransition(previous) {
  render();
  animateHealthLayout(previous);
}

function setHealthDragImage(event, card) {
  if (!event.dataTransfer || !card || !document.body) return;
  const rect = card.getBoundingClientRect();
  const ghost = card.cloneNode(true);
  ghost.classList.remove("dragging", "drag-before", "drag-after");
  ghost.classList.add("health-drag-ghost");
  ghost.style.width = rect.width + "px";
  document.body.appendChild(ghost);
  event.dataTransfer.setDragImage(ghost, Math.min(36, rect.width / 2), 24);
  setTimeout(() => ghost.remove(), 0);
}

async function commitHealthOrder(nextItems, previousItems, focusId) {
  if (healthOrderSaving) return;
  const previousLayout = captureHealthLayout();
  healthOrderSaving = true;
  state.health.items = nextItems;
  const nextGroups = healthRepositoryGroups(nextItems);
  const moved = nextGroups.find((group) => group.id === focusId);
  const position = nextGroups.findIndex((group) => group.id === focusId) + 1;
  healthOrderAnnouncement = "Moved " + healthSourceName(moved) + " to position " + position + " of " + nextGroups.length + ".";
  renderHealthOrderTransition(previousLayout);
  focusHealthHandle(focusId);

  try {
    const data = await postJSON("api/health/order", { order: nextItems.map((item) => item.id) });
    if (data?.prefs) {
      prefs = mergeLayoutPreference(data.prefs);
      reconcilePendingLayout();
      applyLayout();
    }
    if (data?.dashboard) {
      const seq = data.dashboard.seq;
      if (typeof seq !== "number" || seq > lastAppliedSeq) {
        state = data.dashboard;
        adoptAppliedRev();
      }
    }
    loadError = null;
  } catch (error) {
    const failedLayout = captureHealthLayout();
    state.health.items = previousItems;
    healthOrderAnnouncement = "Card order was not saved.";
    loadError = String((error && error.message) || error || "Card order was not saved.");
    renderHealthOrderTransition(failedLayout);
  } finally {
    healthOrderSaving = false;
    document.getElementById("health-grid")?.classList.remove("ordering");
    document.querySelector(".view")?.classList.remove("no-motion");
    focusHealthHandle(focusId);
  }
}

function moveHealthSource(id, delta) {
  if (healthOrderSaving) return;
  const previous = currentHealthItems().slice();
  const previousGroups = healthRepositoryGroups(previous);
  const from = previousGroups.findIndex((group) => group.id === id);
  const to = Math.max(0, Math.min(previousGroups.length - 1, from + delta));
  if (from < 0 || from === to) return;
  const nextGroups = previousGroups.slice();
  const [group] = nextGroups.splice(from, 1);
  nextGroups.splice(to, 0, group);
  return commitHealthOrder(flattenHealthGroups(nextGroups), previous, id);
}

function dropHealthSource(sourceId, targetId, after) {
  if (healthOrderSaving || !sourceId || sourceId === targetId) return;
  const previous = currentHealthItems().slice();
  const previousGroups = healthRepositoryGroups(previous);
  const source = previousGroups.find((group) => group.id === sourceId);
  const nextGroups = previousGroups.filter((group) => group.id !== sourceId);
  let targetIndex = nextGroups.findIndex((group) => group.id === targetId);
  if (!source || targetIndex < 0) return;
  if (after) targetIndex++;
  nextGroups.splice(targetIndex, 0, source);
  return commitHealthOrder(flattenHealthGroups(nextGroups), previous, sourceId);
}

function wireHealthOrdering() {
  const units = Array.from(document.querySelectorAll(".health-unit[data-health-group-id]"));
  const clear = () => {
    draggedHealthId = null;
    document.getElementById("health-grid")?.classList.remove("drag-active");
    clearHealthDragMarkers();
    units.forEach((unit) => { delete unit.dataset.dropAfter; });
  };

  document.querySelectorAll("[data-health-drag]").forEach((handle) => {
    handle.addEventListener("dragstart", (event) => {
      if (healthOrderSaving) {
        event.preventDefault();
        return;
      }
      draggedHealthId = handle.dataset.healthDrag;
      if (event.dataTransfer) {
        event.dataTransfer.effectAllowed = "move";
        event.dataTransfer.setData("text/plain", draggedHealthId);
      }
      handle.setAttribute("aria-grabbed", "true");
      const unit = handle.closest(".health-unit");
      unit?.classList.add("dragging");
      document.getElementById("health-grid")?.classList.add("drag-active");
      setHealthDragImage(event, unit);
    });
    handle.addEventListener("dragend", () => {
      handle.removeAttribute("aria-grabbed");
      clear();
    });
    handle.addEventListener("keydown", (event) => {
      const horizontal = event.key === "ArrowLeft" ? -1 : event.key === "ArrowRight" ? 1 : 0;
      const vertical = event.key === "ArrowUp" ? -1 : event.key === "ArrowDown" ? 1 : 0;
      const delta = horizontal || vertical;
      if (!delta) return;
      event.preventDefault();
      moveHealthSource(handle.dataset.healthDrag, delta);
    });
  });

  units.forEach((unit) => {
    unit.addEventListener("dragover", (event) => {
      if (!draggedHealthId || draggedHealthId === unit.dataset.healthGroupId) return;
      event.preventDefault();
      if (event.dataTransfer) event.dataTransfer.dropEffect = "move";
      const rect = unit.getBoundingClientRect();
      const xDistance = Math.abs(event.clientX - (rect.left + rect.width / 2)) / rect.width;
      const yDistance = Math.abs(event.clientY - (rect.top + rect.height / 2)) / rect.height;
      const after = unit.classList.contains("health-source-group")
        ? event.clientY > rect.top + rect.height / 2
        : xDistance > yDistance
          ? event.clientX > rect.left + rect.width / 2
          : event.clientY > rect.top + rect.height / 2;
      setHealthDropMarker(unit, after);
    });
    unit.addEventListener("drop", (event) => {
      event.preventDefault();
      const sourceId = draggedHealthId || event.dataTransfer?.getData("text/plain");
      const after = unit.dataset.dropAfter === "true";
      const targetId = unit.dataset.healthGroupId;
      clear();
      dropHealthSource(sourceId, targetId, after);
    });
  });
}

// PR and health action buttons post only enough identity to let the loopback server resolve
// the canonical item from its trusted snapshot. 'split' carries the data-* attributes and
// 'target' selects the current session or a mapped repository session. We give inline feedback
// and deliberately do not re-render because the action changes the conversation, not the data.
async function onCardAction(split, target) {
  const mainBtn = split.querySelector(".cb-main") || split;
  const caret = split.querySelector(".cb-caret");
  if (!agentActions.available || mainBtn.disabled || mainBtn.classList.contains("busy") || mainBtn.classList.contains("done")) return;
  const d = split.dataset;
  const t = target || "new-session";
  // Guard across re-renders too: if a streamed 'state' event replaced this card while an
  // earlier click's POST was still pending, the fresh button carries no .busy class, but the
  // pending key still does — so refuse to double-queue the same action (see inflightActions).
  const healthAction = !!d.sourceId;
  const key = healthAction
    ? actionKey(d.kind, d.sourceId)
    : actionKey(d.kind, d.prUrl, d.prRepo, d.prNumber);
  if (inflightActions.has(key)) return;
  const body = healthAction
    ? { kind: d.kind, target: t, source: { id: d.sourceId } }
    : {
        kind: d.kind,
        target: t,
        pr: {
          url: d.prUrl,
          number: Number(d.prNumber),
          repository: d.prRepo,
          title: d.prTitle,
          author: d.prAuthor,
        },
      };
  // If a prior attempt failed, the button was re-enabled immediately but still shows the failure
  // label under a pending ~3.2s restore timer (see the catch below). A retry that lands inside that
  // window would otherwise (a) inherit the .failed styling, (b) capture the failure HTML as its
  // "original" so a later restore reverts to the wrong text, and (c) have its own outcome label
  // clobbered when the stale timer fires mid-flight. Cancel that timer and restore the default label
  // now so this attempt starts from a clean slate.
  if (mainBtn._cbRestore) {
    clearTimeout(mainBtn._cbRestore.timer);
    mainBtn.classList.remove("failed");
    mainBtn.innerHTML = mainBtn._cbRestore.original;
    mainBtn._cbRestore = null;
  }
  const original = mainBtn.innerHTML;
  mainBtn.classList.add("busy");
  mainBtn.disabled = true;
  if (caret) caret.disabled = true;
  inflightActions.add(key);
  try {
    const res = await postJSON(healthAction ? "api/health/action" : "api/agent/action", body);
    mainBtn.classList.remove("busy");
    mainBtn.classList.add("done");
    if (caret) caret.classList.add("done");
    // Label truthfully: if the agent was mid-task the prompt is queued behind it, so
    // don't claim it already started. Otherwise reflect where it's headed — a new
    // session in the PR's repo, or this very session. Use the server's EFFECTIVE target
    // (res.target), not the requested one: a GHES card degrades new-session to
    // current-session server-side, so the requested 't' can overstate what actually ran.
    const effTarget = (res && res.target) || t;
    const label = res && res.queued
      ? "Queued \u2014 starts after current task"
      : (effTarget === "current-session" ? "Running in this session" : (d.doneLabel || "Requested"));
    mainBtn.innerHTML = '<span class="cb-ico">' + ICONS.check + '</span><span class="cb-label">' + esc(label) + "</span>";
  } catch (e) {
    mainBtn.classList.remove("busy");
    mainBtn.classList.add("failed");
    mainBtn.disabled = false;
    if (caret) caret.disabled = false;
    mainBtn.innerHTML = '<span class="cb-ico">' + ICONS.x + '</span><span class="cb-label">' + esc(String((e && e.message) || "Failed")) + "</span>";
    // Restore the original label after a beat so the user can retry. Track the timer + original on
    // the element so a retry landing inside this window can cancel it (see the top of this function)
    // instead of letting a stale timer overwrite the retry's outcome label.
    mainBtn._cbRestore = {
      original,
      timer: setTimeout(() => { mainBtn.classList.remove("failed"); mainBtn.innerHTML = original; mainBtn._cbRestore = null; }, 3200),
    };
  } finally {
    // Clear the pending key once the request settles. The button keeps its own done/failed
    // state; a subsequent SSE re-render restores the default (now re-enabled) button.
    inflightActions.delete(key);
    // If an SSE 'state' event re-rendered this card mid-request, our done/failed feedback landed on
    // the now-detached old nodes, and the visible replacement was rendered disabled while the key was
    // still pending. Re-render so it reflects the just-cleared inflight state instead of staying stuck
    // disabled until the next SSE refresh. When the split is still connected we keep the deliberate
    // no-re-render behavior above so the inline confirmation survives.
    //
    // Only recover while the queue is showing. A split also goes disconnected when the user opens
    // Accounts/Settings/Filters mid-request; those views have no replacement action button to unlock,
    // and an unconditional render() there would rebuild the open form and discard text the user has
    // not committed yet. goView() re-renders the queue when they navigate back, so nothing stays stuck.
    if (!split.isConnected && view === "queue") { render(); }
  }
}

// Close any open card-action dropdown and reset its caret. Called on outside click, Esc,
// scroll, resize, and whenever an action fires.
function closeCbMenus() {
  document.querySelectorAll(".cb-menu").forEach((m) => {
    // Menus are portaled to <body> while open (see openCbMenu). Return the menu to its
    // owning split so it is torn down with the card on the next re-render instead of
    // leaking as a detached <body> orphan; drop it outright if the split is already gone.
    if (m.parentElement === document.body) {
      const owner = m.__ownerSplit;
      if (owner && owner.isConnected) owner.appendChild(m);
      else m.remove();
    }
    m.hidden = true;
  });
  document.querySelectorAll('.cb-caret[aria-expanded="true"]').forEach((c) => c.setAttribute("aria-expanded", "false"));
}

// Open a split-button dropdown as a viewport-fixed overlay. The menu is portaled to <body>
// before positioning: a transitioning .view uses a forward-filling keyframe animation
// (animation-fill-mode: both) whose frames include a transform, and a filling transform
// animation establishes a containing block for position:fixed descendants in Blink/WebKit.
// Left inside .view, the menu's fixed coordinates resolve against .view (which starts below
// the sticky topbar) rather than the viewport, dropping the menu ~1 topbar-height below the
// button. Anchoring it to <body> (which has no transformed ancestor) restores viewport-
// relative fixed positioning. We measure the caret and menu, left-align the menu under the
// split, then flip up/right when it would spill past the viewport.
function openCbMenu(split, caret, menu) {
  const splitRect = split.getBoundingClientRect();
  const caretRect = caret.getBoundingClientRect();
  // Portal to <body> so no transformed/filtered ancestor governs the fixed menu. Remember
  // the owning split so closeCbMenus can restore it.
  menu.__ownerSplit = split;
  document.body.appendChild(menu);
  // Reveal off-paint so offsetWidth/Height are measurable before we place it.
  menu.hidden = false;
  menu.style.visibility = "hidden";
  const mw = menu.offsetWidth;
  const mh = menu.offsetHeight;
  const pad = 8;
  const vw = document.documentElement.clientWidth || window.innerWidth;
  const vh = document.documentElement.clientHeight || window.innerHeight;

  let left = splitRect.left;
  if (left + mw > vw - pad) left = vw - mw - pad;
  if (left < pad) left = pad;

  // Prefer below the caret; flip above when it would overflow the bottom and there is
  // more room up top.
  let top = caretRect.bottom + 5;
  if (top + mh > vh - pad && caretRect.top - mh - 5 > pad) top = caretRect.top - mh - 5;

  menu.style.left = Math.round(left) + "px";
  menu.style.top = Math.round(top) + "px";
  menu.style.visibility = "";
  caret.setAttribute("aria-expanded", "true");
  // Move focus into the menu so keyboard users land on the choices (the menu was portaled to
  // the end of <body>, so a bare Tab would otherwise skip past it in document order). Remember
  // the caret so Escape/Tab can restore focus to it when the menu closes (see the keydown
  // handler wired in render()).
  menu.__ownerCaret = caret;
  const firstItem = menu.querySelector(".cb-menu-item");
  if (firstItem && typeof firstItem.focus === "function") firstItem.focus();
}

// Persist one account's repos without a full refresh/broadcast (the editor owns
// the DOM and a re-render would interrupt typing). The editor is optimistic, so a
// failed save reverts to the previous draft and shows the API error beside the row.
function persistAccountRepos(id, previousRepos) {
  const repos = (draftReposByAcct[id] || []).slice();
  const seq = (repoSaveSeqByAcct[id] || 0) + 1;
  repoSaveSeqByAcct[id] = seq;
  return postJSON("api/account/repos", { id, repos }).then((data) => {
    if (repoSaveSeqByAcct[id] !== seq) return data;
    // Gate the adoption on seq like every other response path (load/withRefresh/SSE/goView): a save
    // that resolves after a newer refresh or pushed snapshot already applied must not roll state
    // (and lastAppliedSeq via adoptAppliedRev) backward. The repoSaveSeqByAcct guard above only
    // orders saves for this account against each other, not against those lastAppliedSeq-keyed paths.
    if (data && data.dashboard) {
      const dseq = data.dashboard.seq;
      if (typeof dseq !== "number" || dseq > lastAppliedSeq) adoptState(data);
    }
    repoErr(id, "");
    return data;
  }).catch((e) => {
    if (repoSaveSeqByAcct[id] === seq) {
      const msg = "Couldn't save repositories: " + String((e && e.message) || e);
      draftReposByAcct[id] = (Array.isArray(previousRepos) ? previousRepos : accountRepos(id)).slice();
      editingByAcct[id] = -1;
      renderRepoList(id);
      repoErr(id, msg);
    }
    return null;
  });
}

async function saveSettings() {
  const release = document.getElementById("release-input").value;
  const showDrafts = document.getElementById("s-drafts").checked;
  const detachedSessions = document.getElementById("s-detached").checked;
  const healthRefresh = document.getElementById("s-health-refresh")?.value;
  const notifications = {
    reviewRequested: document.getElementById("n-review").checked,
    readyToMerge: document.getElementById("n-ready").checked,
    changesRequested: document.getElementById("n-changes").checked,
    ciFailing: document.getElementById("n-ci").checked,
  };
  goView("queue", true);
  await withRefresh(() => postJSON("api/prefs", { release, showDrafts, detachedSessions, healthRefresh, notifications }));
}

async function rescanAccounts() {
  rescanning = true;
  const btn = document.getElementById("rescan-btn");
  if (btn) btn.classList.add("spin");
  try {
    const res = await fetch("api/accounts");
    const data = await readJson(res);
    // Gate on seq like every other response path: if a newer refresh/SSE snapshot applied while this
    // rescan was in flight, adopting it would roll state (and lastAppliedSeq) backward. When it is the
    // newest, adoptState() also advances the revision so a delayed lower-seq response cannot roll
    // the queue back.
    const dseq = data.dashboard && data.dashboard.seq;
    if (typeof dseq !== "number" || dseq > lastAppliedSeq) {
      adoptState(data);
    }
  } catch (e) {
    loadError = String((e && e.message) || e);
  } finally { rescanning = false; render(); }
}

function dismissNotif(id, cardEl) {
  if (cardEl) cardEl.classList.add("removing");
  const go = () => withRefresh(() => postJSON("api/notifications/dismiss", { id }));
  setTimeout(go, 200);
}
const dismissAll = () => withRefresh(() => postJSON("api/notifications/dismiss-all"));
const restoreNotifs = () => withRefresh(() => postJSON("api/notifications/restore"));

/* ---- navigation ---- */

function goView(next, forward) {
  const changedView = view !== next;
  if (view === "accounts" && next !== "accounts") { for (const k in editingByAcct) editingByAcct[k] = -1; }
  prevRank = RANK[view] || 0;
  view = next;
  if (next === "settings" && !prefs) loadSettingsPrefs();
  // Returning to the queue is the moment to fold in any dashboard that streamed in while
  // the user was editing a form on another view.
  if (next === "queue" && pendingState) {
    const payload = pendingState; pendingState = null;
    // The stash can be older than a POST response (repo save, prefs) that advanced lastAppliedSeq
    // while the user was on the form: fold it in only when it is strictly newer than what we
    // already show, mirroring applyPushedState's gate. (No seq → legacy payload, apply as before.)
    const seq = payload.dashboard && payload.dashboard.seq;
    if (typeof seq !== "number" || seq > lastAppliedSeq) {
      adoptState(payload);
    }
  }
  render(changedView ? (forward ?? ((RANK[view] || 0) >= prevRank)) : undefined);
}

/* ---- cards ---- */

const signalExplanations = {
  "review debt": "The PR is not currently approved and its relevant activity is at least 14 days old. Reviews have been waiting too long; this does not mean nobody has reviewed it. Address review to run a fresh review, or Discuss review to work through existing feedback.",
  "finish review": "Review activity exists, but the PR has not reached approval. Finish the review or clarify what is still needed.",
  "newer": "The PR's relevant activity is less than 12 hours old. This is freshness context, not a blocker; allow time for review and CI.",
  "old first": "The PR's relevant activity is at least 7 days old. Prioritize a follow-up on its next review, author, or merge action.",
  "draft": "The author has marked this PR as a draft. Wait for it to be ready for review, or finish the work and mark it ready.",
  "regression": "A regression label is present on this item or, for a PR, a linked issue. Prioritize investigation and confirm the fix restores the previous behavior.",
  "fix ci": "Blocking CI checks are failing. Evaluate CI failures to identify the cause and decide whether a fix or rerun is appropriate.",
  "wait for ci": "The PR is approved, but CI is pending or its result is unknown. Wait for a conclusive result before merging.",
  "proof of presence": "The failing checks match this repository's configured non-blocking proof-of-presence rule. Inspect the informational gate if needed; it alone does not block the review queue.",
  "merge conflicts": "The PR conflicts with its target branch. Resolve conflicts and rerun relevant checks before finishing review or merging.",
  "resolve conflicts": "Your PR conflicts with its target branch. Resolve conflicts and rerun relevant checks.",
  "resolve feedback": "Review conversations remain unresolved. Address each thread and resolve it when the feedback has been handled.",
  "unresolved feedback": "Review conversations remain unresolved. Address each thread and resolve it when the feedback has been handled.",
  "land approval": "The PR is approved and its approval reference is at least 2 days old. Check remaining blockers and land it if it is still ready.",
  "approved but aging": "The PR is approved and its approval reference is at least 2 days old. Check remaining blockers and land it if it is still ready.",
  "merge": "The PR has approval and no pending CI signal in the review model. Confirm required checks, feedback, and merge rules on GitHub before merging.",
  "ready to merge": "The PR meets this queue's approval, CI, conflict, and review requirements. Confirm the live GitHub merge state and merge when appropriate.",
  "re-review": "The author pushed a commit after the latest review. Review the new changes and update your review.",
  "re-review needed": "The author pushed a commit after the latest review. Review the new changes and update your review.",
  "commit after review": "The author pushed a commit after the latest review. Review the new changes and update your review.",
  "author fix": "Changes have been requested. The author should address the feedback or discuss it with the reviewer.",
  "author response": "Changes have been requested. The author should address the feedback or discuss it with the reviewer.",
  "changes requested": "Changes have been requested. Address the feedback or discuss it with the reviewer before seeking approval.",
  "aged out community": "An external contributor's public PR has had no update for more than 14 days. Re-engage the contributor and arrange review or clarify whether the work should continue.",
  "community wait": "An external contributor's public PR has waited at least 12 hours for its first review, or has been reviewed and idle for at least 7 days. Follow up with a review or a clear next step.",
  "community": "This public PR is from an external contributor. Welcome the contribution and help the author reach the next review step.",
  "community list": "This active external-contributor PR is routed to the Community list instead of PR queue. Follow up there.",
  "unstick": "The PR has had no update for at least 7 days. Ask what is blocking progress and agree on the next step.",
  "stalled": "The PR has had no update for at least 7 days. Ask what is blocking progress and agree on the next step.",
  "stalled only": "The PR has gone quiet without a fresher actionable lane. Check whether it still needs work and identify the next owner.",
  "quick win": "A core-team PR awaiting its first review: at most 3 files, 80 changed lines, 2 commits, and 1 linked issue; not release-targeted, idle, conflicting, or carrying unresolved feedback. Pick it up for a small review.",
  "needs reviewer": "No submitted review is recorded. Find a reviewer and start the review.",
  "needs review": "No submitted review is recorded. Find a reviewer and start the review.",
  "no reviews": "No submitted review is recorded. Find a reviewer and start the review.",
  "review started": "The PR has review activity without a more specific actionable bucket. Check the discussion and finish the review.",
  "automation": "The PR is attributed to a bot or automation account. Check the generated changes and CI before approving.",
  "bot": "This item is attributed to a bot or automation account. Check its generated content and follow up with the owning workflow or team.",
  "copilot": "The PR is attributed to a human via Copilot. The human remains the owner; review the generated changes normally.",
  "docs": "This is a generated docs PR in microsoft/aspire.dev with the docs-from-code label. Review the generated documentation for accuracy.",
  "docs review": "This is a generated docs PR in microsoft/aspire.dev with the docs-from-code label. Review the generated documentation for accuracy.",
  "community toolkit": "The PR belongs to CommunityToolkit/Aspire. Review it in the toolkit's specialized lane.",
  "toolkit review": "The PR belongs to CommunityToolkit/Aspire. Review it in the toolkit's specialized lane.",
  "docs lane": "This PR is routed to the generated documentation lane instead of PR queue. Review it there.",
  "community toolkit lane": "This PR is routed to the Community Toolkit lane instead of PR queue. Review it there.",
  "bots / automation lane": "This PR is routed to the automation lane instead of PR queue. Check its changes and CI there.",
  "held by label": "A needs-author-action or no-merge label keeps this PR out of the focused queue. Address the hold before proceeding.",
  "stale activity": "The PR's actionable lane has no fresh activity within 14 days. Reassess the work and arrange the next action.",
  "outside queue": "The PR does not match a focused actionable lane. Check its current state before choosing a next action.",
  "review this": "A review has been requested from you. Review the changes and submit your feedback.",
  "respond here": "Your PR has changes requested. Address the feedback or discuss the review.",
  "finish this": "Your PR is approved and still open. Check remaining CI and merge requirements, then land it when ready.",
  "needs your attention": "Your PR is held by a needs-author-action or no-merge label. Read the label and discussion, and address the hold.",
  "blocking release": "An issue label contains blocking-release. Prioritize the blocker and confirm it is resolved before shipping.",
  "cti team": "The issue title contains [aspiree2e]. Coordinate with the CTI team and validate the reported end-to-end scenario.",
  "afscrome finds": "The issue was reported by afscrome. Triage the finding, reproduce it, and track the next action.",
  "unowned": "No assignee is recorded for this issue. Identify an owner and triage the issue.",
  "needs validation": "The issue matches a validation signal, has linked open PRs, or needs follow-up as an assigned issue. Reproduce the scenario or verify the proposed fix; this tag is not proof of a confirmed bug.",
  "needs pr": "Linked-PR data reports no open PR for this issue. Confirm whether implementation is needed and link the work.",
  "installer/acquisition": "Issue text or labels match installer or acquisition terms. Route to the relevant owner and validate the installation scenario.",
  "typescript/polyglot": "Issue text or labels match TypeScript or polyglot terms. Route to the relevant owner and reproduce in the affected language.",
  "cli channel/versioning": "Issue text or labels match CLI, channel, versioning, feed, or template terms. Check the affected CLI version and channel.",
  "docs/release readiness": "Issue text or labels match documentation or release-readiness terms. Review the documentation or release follow-up.",
  "milestone": "The issue has a milestone. Check its target and remaining work before closing or shipping.",
};

function signalExplanation(s) {
  if (s.kind === "repo-label") return 'GitHub repository label: "' + s.label + '". Use the repository label guidance for meaning and follow-up; this is not a computed dashboard status.';
  const label = String(s.label || "").toLowerCase();
  if (/^(open |ci )/.test(label)) return null;
  if (Object.hasOwn(signalExplanations, label)) return signalExplanations[label];
  // Generated labels include values, e.g. "idle 7d" and "3 reviewers · 0 approvals".
  // Match the concept without hardcoding the count.
  if (/^idle /.test(label)) return "Time since the item's last update. Follow up with the owner if progress has stalled.";
  if (/^approved /.test(label)) return signalExplanations["approved but aging"];
  if (/^reviewed /.test(label)) return "Time since the latest submitted review. Check for newer commits or unanswered feedback before deciding the next step.";
  if (/^release /.test(label)) return "The current release is mentioned in the title, milestone, labels, or a linked issue. Confirm release scope and prioritize the remaining work.";
  if (/^base /.test(label)) return "The PR targets the named release branch. Verify the fix and release or backport requirements for that branch.";
  if (/^\d+ unresolved\b/.test(label)) return signalExplanations["unresolved feedback"];
  if (/^\d+ change requests?$/.test(label)) return signalExplanations["changes requested"];
  if (/^\d+ approvals?$/.test(label)) return "Number of recorded approving review submissions, including earlier reviews from the same reviewer. This is not a count of current approvers. Confirm the latest reviews and branch rules before merging.";
  if (/^\d+ reviewers? · 0 approvals$/.test(label)) return "Reviewers have submitted reviews, but no approving review submissions are recorded. Finish the discussion, address requested changes, or seek an approving review.";
  if (/^\d+ review comments?$/.test(label)) return "Number of comment-only submitted reviews, not individual comments or approvals. Read the feedback and determine what remains before approval.";
  if (/^\d+ open prs?$/.test(label)) return "Open PRs are linked to this issue. Track their progress and validate the outcome before closing the issue.";
  return 'Dashboard tag: "' + s.label + '". Check the item discussion for context and the next step.';
}

function pill(s) {
  const explanation = signalExplanation(s);
  const help = explanation
    ? ' tabindex="0" aria-describedby="agent-action-tooltip" data-tooltip="' + esc(explanation) + '"'
    : "";
  return '<span class="pill ' + (s.tone || "muted") + '"' + help + '>' + esc(s.label) + "</span>";
}

let agentTooltipOwner = null;
let agentTooltipHideTimer = null;

function cancelAgentTooltipHide() {
  clearTimeout(agentTooltipHideTimer);
  agentTooltipHideTimer = null;
}

function showAgentActionTooltip(owner) {
  cancelAgentTooltipHide();
  const tooltip = document.getElementById("agent-action-tooltip");
  if (!tooltip) return;
  // Keep the tooltip under body, outside the collapsible sections' overflow clips
  // and the view's animated transform (which also contains fixed-position children).
  tooltip.textContent = owner.dataset.tooltip;
  tooltip.hidden = false;
  agentTooltipOwner = owner;
  const anchor = owner.getBoundingClientRect();
  const box = tooltip.getBoundingClientRect();
  const width = document.documentElement.clientWidth;
  const height = document.documentElement.clientHeight;
  const pad = 8;
  const left = Math.max(pad, Math.min(anchor.left, width - box.width - pad));
  const below = anchor.bottom + pad;
  const top = below + box.height <= height - pad
    ? below : Math.max(pad, anchor.top - box.height - pad);
  tooltip.style.left = left + "px";
  tooltip.style.top = top + "px";
}

function hideAgentActionTooltip() {
  cancelAgentTooltipHide();
  const tooltip = document.getElementById("agent-action-tooltip");
  if (tooltip) tooltip.hidden = true;
  agentTooltipOwner = null;
}

function scheduleAgentTooltipHide() {
  cancelAgentTooltipHide();
  // Give magnifier users time to cross the 8px gap to the portaled tooltip.
  agentTooltipHideTimer = setTimeout(() => {
    const tooltip = document.getElementById("agent-action-tooltip");
    const owner = agentTooltipOwner;
    if (owner && !owner.contains(document.activeElement)
      && !owner.matches(":hover") && !tooltip?.matches(":hover")) hideAgentActionTooltip();
  }, 300);
}

function wireAgentActionTooltips() {
  const tooltipOwners = ".cb-split[data-tooltip], .pill[data-tooltip], .ci-lane-panel [data-tooltip]";
  document.addEventListener("pointerover", (event) => {
    const owner = event.target.closest?.(tooltipOwners);
    if (owner) showAgentActionTooltip(owner);
    else if (document.getElementById("agent-action-tooltip")?.contains(event.target)) cancelAgentTooltipHide();
  });
  document.addEventListener("pointerout", (event) => {
    const owner = agentTooltipOwner;
    const tooltip = document.getElementById("agent-action-tooltip");
    if (owner && (owner.contains(event.target) || tooltip?.contains(event.target))
      && !owner.contains(event.relatedTarget) && !tooltip?.contains(event.relatedTarget)) scheduleAgentTooltipHide();
  });
  document.addEventListener("focusin", (event) => {
    const owner = event.target.closest?.(tooltipOwners);
    if (owner) showAgentActionTooltip(owner);
  });
  document.addEventListener("focusout", (event) => {
    const owner = agentTooltipOwner;
    if (owner && owner.contains(event.target) && !owner.contains(event.relatedTarget)
      && !owner.matches(":hover")) scheduleAgentTooltipHide();
  });
  document.addEventListener("keydown", (event) => {
    if (event.key === "Escape") hideAgentActionTooltip();
  });
  document.addEventListener("scroll", hideAgentActionTooltip, true);
  if (window.addEventListener) window.addEventListener("resize", hideAgentActionTooltip);
}

function agentActionContainerAttrs() {
  if (agentActions.available) return 'class="cb-split"';
  // Native disabled buttons cannot receive keyboard focus. Put the explanation on
  // their focusable group so both pointer and keyboard users can discover it.
  const reason = esc(agentActions.reason);
  return 'class="cb-split" role="group" tabindex="0" aria-disabled="true"' +
    ' aria-label="' + reason + '" aria-describedby="agent-action-tooltip" data-tooltip="' + reason + '"';
}

// Encode the PR descriptor onto the split container as data-* attributes so the click
// handler can post it back to /api/agent/action without another lookup. The whole card
// body is a link, so buttons live in a sibling row (not nested in the <a>, which is
// invalid). The main button opens a new session in the PR's repo; the caret opens a menu
// to run the same action in the current session instead.
function cardActionBtn(pr, a) {
  const data =
    ' data-kind="' + esc(a.kind) + '"' +
    ' data-done-label="' + esc(a.done || "Requested") + '"' +
    ' data-pr-url="' + esc(pr.url || "") + '"' +
    ' data-pr-number="' + esc(pr.number) + '"' +
    ' data-pr-repo="' + esc(pr.repository || "") + '"' +
    ' data-pr-title="' + esc(pr.title || "") + '"' +
    ' data-pr-author="' + esc(pr.author || "") + '"';
  const icon = a.icon ? '<span class="cb-ico">' + a.icon + "</span>" : "";
  // If a click's POST is still in flight when this card re-renders (e.g. from a streamed
  // 'state' event), keep the replacement split disabled so it can't re-queue the same action.
  const inflight = inflightActions.has(actionKey(a.kind, pr.url || "", pr.repository || "", pr.number));
  const busyCls = inflight ? " busy" : "";
  const disabledAttr = (!agentActions.available || inflight) ? " disabled" : "";
  // open_pr_session can only target github.com, so the server degrades a new-session action on a
  // GHES/EMU (non-dotcom) PR to the current session. Detect that here from the server-resolved PR
  // url and don't advertise "Open in new session" for those cards: render a single current-session
  // button so enterprise users see the honest behavior up front instead of discovering it on click.
  const isDotcom = /^https:\/\/github\.com\//i.test(pr.url || "");
  const mainTarget = isDotcom ? "new-session" : "current-session";
  // aria-live="polite" turns the main button into a live region: onCardAction rewrites its label
  // in place to "Queued\u2026", "Running\u2026", or an error, but the button is disabled while the
  // request runs so focus may move away. Announcing politely surfaces that async result to screen
  // readers even after the button loses focus. A full re-render swaps in a fresh element with its
  // initial label, which does not announce, so only the in-place status updates are spoken.
  const mainBtn = '<button type="button" class="card-btn cb-main' + busyCls + '" data-target="' + mainTarget + '" aria-live="polite"' + disabledAttr + '>' +
    icon + '<span class="cb-label">' + esc(a.label) + "</span></button>";
  // GHES cards only support the current-session target. Without an active session,
  // neither target works, so omit the menu and expose the disabled group's explanation.
  if (!isDotcom || !agentActions.available) {
    return '<div ' + agentActionContainerAttrs() + data + '>' + mainBtn + "</div>";
  }
  return '<div ' + agentActionContainerAttrs() + data + '>' +
    mainBtn +
    '<button type="button" class="card-btn cb-caret" aria-haspopup="true" aria-expanded="false"' +
      ' title="Choose where to run" aria-label="Choose where to run ' + esc(a.label) + '"' + disabledAttr + '>' +
      ICONS.chev + "</button>" +
    '<div class="cb-menu" role="menu" hidden>' +
      cbMenuItem("new-session", ICONS.layers, "Open in new session", "In the PR\u2019s repo") +
      cbMenuItem("current-session", ICONS.chat, "Run in current session", "Here, in this conversation") +
    "</div>" +
  "</div>";
}

function cbMenuItem(target, icon, label, sub) {
  return '<button type="button" class="cb-menu-item" role="menuitem" tabindex="-1" data-target="' + esc(target) + '">' +
    '<span class="cb-mi-ico">' + icon + "</span>" +
    '<span class="cb-mi-text"><span class="cb-mi-label">' + esc(label) + "</span>" +
    '<span class="cb-mi-sub">' + esc(sub) + "</span></span></button>";
}

// Shared action-button descriptors, so a given agent action's label, confirmation text, and
// icon stay identical wherever it is offered. "Resolve" and "Address feedback" are the same
// underlying agent action (address-feedback): both work the unresolved review threads and
// resolve them; they differ only in the surface wording (a signal pill vs. a lane).
var CARD_ACTIONS = {
  test: { kind: "test", label: "Test", done: "Testing requested", icon: ICONS.check },
  review: { kind: "review", label: "Review", done: "Review requested", icon: ICONS.eye },
  resolveConflicts: { kind: "resolve-conflicts", label: "Resolve conflicts", done: "Sent to agent", icon: ICONS.merge },
  reviewDebt: { kind: "review-debt", label: "Address review", done: "Sent to agent", icon: ICONS.eye },
  fixCi: { kind: "fix-ci", label: "Evaluate CI failures", done: "Sent to agent", icon: ICONS.pulse },
  discussReview: { kind: "discuss-review", label: "Discuss review", done: "Sent to agent", icon: ICONS.chat },
  addressFeedback: { kind: "address-feedback", label: "Address feedback", done: "Sent to agent", icon: ICONS.check },
  resolveFeedback: { kind: "address-feedback", label: "Resolve", done: "Sent to agent", icon: ICONS.check },
};

// Combine several action lists into one, first-wins by kind, so a card that qualifies for the
// same underlying action twice (e.g. an "Unresolved feedback" lane card that also carries the
// "N unresolved" signal) shows a single button. Returns null when nothing applies, matching the
// "no actions" contract the card renderers expect.
function mergeActions() {
  var out = [], seen = {};
  for (var i = 0; i < arguments.length; i++) {
    var list = arguments[i];
    if (!list) continue;
    for (var j = 0; j < list.length; j++) {
      var a = list[j];
      if (!a || seen[a.kind]) continue;
      seen[a.kind] = true;
      out.push(a);
    }
  }
  return out.length ? out : null;
}

// Signal-driven actions available on ANY card, keyed off the danger pills the model attaches.
// Wherever a card shows one of these signals it also offers the matching action, so e.g. every
// card with a "merge conflicts" pill gets a Resolve conflicts button and every card with a
// "review debt" pill gets Address review. This is layered onto every surface by mergeActions, so a
// labelled card never renders without its button. Signal labels come from model.mjs and vary by
// surface:
//   * conflicts            -> "merge conflicts"
//   * CI failing           -> "CI failing[ \u00b7 N checks]"
//   * unresolved feedback  -> "{n} unresolved" (createAttentionSignals), "Unresolved feedback"
//                             (the bucket / focus-exclusion reason label), "{n} unresolved thread"
//                             (reviewSignal), or the "resolve feedback" action pill
//   * review debt          -> the serialized reviewDebt flag (isReviewDebtItem), with the
//                             "review debt" pill (constants.mjs reviewDebtSignalLabel) as fallback
//   * re-review            -> "re-review" (actionSignal)
// The review-oriented pills ("review debt" / "re-review") are surfaced on every card regardless of
// ownership: the user asked that a labelled card always carry its action, and a self-review of your
// own aged PR before others weigh in is still useful.
function signalActions(item) {
  // Only app-computed semantic signals authorize actions. Skip raw GitHub label pills (kind
  // "repo-label", set in model.mjs): a repo can define a label literally named "merge conflicts",
  // "re-review", or "3 unresolved", and matching that presentation text would expose a destructive
  // action the PR's structured state does not actually warrant.
  var sigs = ((item && item.signals) || []).filter(function (s) { return s && s.kind !== "repo-label"; });
  function hasSig(re) { return sigs.some(function (s) { return s && re.test(s.label || ""); }); }
  var out = [];
  if (hasSig(/conflict/i)) out.push(CARD_ACTIONS.resolveConflicts);
  if (hasSig(/^CI failing/i)) out.push(CARD_ACTIONS.fixCi);
  if (hasSig(/unresolved|resolve feedback/i)) out.push(CARD_ACTIONS.resolveFeedback);
  // Detect review debt via isReviewDebtItem (the serialized reviewDebt flag OR the pill), not the
  // pill alone: signalsFor caps a card at four pills and oldFirstSignal() emits "review debt" last,
  // so a stacked card (release + regression + CI + ...) can lose the visible pill yet still be debt.
  // Keying off the flag keeps Address review + Discuss review on every review-debt card.
  if (isReviewDebtItem(item)) { out.push(CARD_ACTIONS.reviewDebt); out.push(CARD_ACTIONS.discussReview); }
  if (hasSig(/^re-review$/i)) out.push(CARD_ACTIONS.review);
  return out;
}

// Which action buttons a "PR queue" or "Your PRs outside" card gets. A review-debt card
// (aged without an approving review) offers Address review (a fresh review) plus Discuss review
// (talk through existing feedback) — on every card carrying the debt, including your own, so a
// review-debt card is never actionless. Focus cards carry a reviewDebt flag (isReviewDebtItem)
// because signalsFor truncates the displayed pills, so the debt is detected even when the "review
// debt" pill is not among the visible signals. For your own PR, changes requested takes precedence:
// the ball is in your court, so those cards offer Address feedback + Discuss review (mirroring the
// "Respond here" For You pick). Someone else's non-debt PR offers Test + Review. Signal-driven
// actions (conflicts, CI, unresolved) are layered on for every card, since fixing those is the
// author's job.
function focusCardActions(item) {
  var pr = (item && item.pr) || {};
  var ctx = [];
  var sig = signalActions(item);
  if (pr.isMine) {
    if (isAuthorResponseItem(item)) {
      ctx = [CARD_ACTIONS.addressFeedback, CARD_ACTIONS.discussReview];
      // Changes requested takes precedence over review debt on your own PR: you respond, you don't
      // start a review of your own aged PR. signalActions now layers review-debt off the serialized
      // flag (an aged, non-approved PR is debt even with changes requested), so drop just that action
      // here to keep the precedence. Conflict / CI / unresolved signals still layer normally.
      sig = sig.filter(function (a) { return a.kind !== CARD_ACTIONS.reviewDebt.kind; });
    } else if (isReviewDebtItem(item)) {
      ctx = [CARD_ACTIONS.reviewDebt, CARD_ACTIONS.discussReview];
    }
  } else if (isReviewDebtItem(item)) {
    ctx = [CARD_ACTIONS.reviewDebt, CARD_ACTIONS.discussReview];
  } else {
    ctx = [CARD_ACTIONS.test, CARD_ACTIONS.review];
  }
  return mergeActions(ctx, sig);
}

// "For you" picks that carry an actionable label get an interactive split button. The pick's
// action label maps to the matching agent action; "Respond here" (your PR has feedback waiting)
// offers Address feedback + Discuss review. Signal-driven actions are layered on, so a pick that
// also carries a problem signal (conflicts/CI/unresolved) still surfaces it, deduped by kind.
function forYouCardActions(item) {
  var action = item && item.action;
  var ctx = [];
  if (action === "Resolve conflicts") ctx = [CARD_ACTIONS.resolveConflicts];
  else if (action === "Fix CI") ctx = [CARD_ACTIONS.fixCi];
  else if (action === "Review this" || action === "Follow up") ctx = [CARD_ACTIONS.review];
  else if (action === "Respond here") ctx = [CARD_ACTIONS.addressFeedback, CARD_ACTIONS.discussReview];
  return mergeActions(ctx, signalActions(item));
}

// Which action buttons a breakdown-lane card gets, keyed on the lane's signal bucket. Review/Test
// only make sense for a PR the viewer would review, so they are withheld on the viewer's own PRs.
// The "Merge conflicts" lane is covered by signalActions alone: createAttentionSignals hoists that
// pill right after the action signal so it always survives signalsFor's top-4 cap. The "CI failing"
// pill is NOT hoisted, so on a stacked PR (release + regression + base) it can be pushed past the
// top 4 and dropped, leaving signalActions with no CI pill to key off. So the CI lane is mapped
// explicitly here (like "Unresolved feedback"); fixing CI is the author's job, so it is offered on
// your own PRs too rather than gated on !isMine.
function laneCardActions(lane, item) {
  var pr = (item && item.pr) || {};
  var label = lane && lane.label;
  var ctx = [];
  if (label === "Needs review") {
    ctx = pr.isMine ? [] : [CARD_ACTIONS.test, CARD_ACTIONS.review];
  } else if (label === "Re-review needed" || label === "Review started" || label === "Quick wins") {
    ctx = pr.isMine ? [] : [CARD_ACTIONS.review];
  } else if (label === "Unresolved feedback") {
    ctx = [CARD_ACTIONS.addressFeedback, CARD_ACTIONS.discussReview];
  } else if (label === "CI failing") {
    ctx = [CARD_ACTIONS.fixCi];
  }
  return mergeActions(ctx, signalActions(item));
}

function isReviewDebtItem(item) {
  if (!item) return false;
  if (item.reviewDebt) return true;
  // Fall back to the pill only for an app-computed signal, never a raw GitHub label named "review
  // debt" (kind "repo-label"), so a label can't spoof the Address review / Discuss review actions.
  return (item.signals || []).some((s) => s && s.kind !== "repo-label" && s.label === "review debt");
}

// Your own PR is "author response" when a reviewer requested changes (pr.review.state), or when the
// "Your PRs outside PR queue" lane tagged the card with the "Author response" exclusion pill.
// Either way the ball is in your court, so focusCardActions offers Address feedback + Discuss review.
function isAuthorResponseItem(item) {
  var pr = (item && item.pr) || {};
  if (pr.review && pr.review.state === "changes_requested") return true;
  return ((item && item.signals) || []).some((s) => s && /^Author response$/i.test(s.label || ""));
}

function urgencyBadge(item) {
  return item.urgent
    ? '<span class="urgent-badge" title="review-urgent, urgent-review, or fixes-ci label: prioritized ahead of regular eligible PRs.">Urgent</span>'
    : "";
}

function prCard(item, actions) {
  const pr = item.pr;
  const main = '<a class="card-main" href="' + esc(pr.url) + '" target="_blank" rel="noreferrer">' +
    '<div class="card-top"><div class="card-title">' + esc(pr.title) + "</div></div>" +
    '<div class="card-sub">' +
      avatarTag(pr.authorAvatarUrl, pr.author, "avatar", 36) +
      '<span class="repo">' + esc(shortRepo(pr.repository)) + " #" + pr.number + "</span>" +
      "<span>by " + esc(pr.author) + "</span>" +
    "</div>" +
    (item.reason ? '<div class="reason">' + esc(item.reason) + "</div>" : "") +
  "</a>";
  const signals = (item.signals && item.signals.length)
    ? '<div class="pills">' + item.signals.map(pill).join("") + "</div>"
    : "";
  const acts = (actions && actions.length)
    ? '<div class="card-actions">' + actions.map((a) => cardActionBtn(pr, a)).join("") + "</div>"
    : "";
  return '<div class="card' + (item.urgent ? " card-urgent" : "") + '">' + urgencyBadge(item) + main + signals + acts + "</div>";
}

function issueCard(item) {
  const is = item.issue;
  const main = '<a class="card-main" href="' + esc(is.url) + '" target="_blank" rel="noopener noreferrer">' +
    '<div class="card-top"><div class="card-title">' + esc(is.title) + "</div></div>" +
    '<div class="card-sub">' +
      avatarTag(is.authorAvatarUrl, is.author, "avatar", 36) +
      '<span class="repo">' + esc(shortRepo(is.repository)) + " #" + is.number + "</span>" +
      "<span>by " + esc(is.author) + "</span>" +
    "</div></a>";
  const signals = (item.signals && item.signals.length)
    ? '<div class="pills">' + item.signals.map(pill).join("") + "</div>"
    : "";
  const linkedPullRequests = (is.linkedPullRequests || []).filter((pr) => pr.state !== "CLOSED");
  const linked = linkedPullRequests.length
    ? linkedPullRequests.map((pr) => {
        const state = pr.state === "MERGED" ? "merged" : (pr.state === "OPEN" ? "open" : "unknown");
        const stateLabel = state === "merged" ? "Merged" : (state === "open" ? "Open" : "Linked");
        const stateIcon = state === "merged" ? ICONS.merge : ICONS.pr;
        return (
        '<a class="card-main linked-pr" href="' + esc(pr.url) + '" target="_blank" rel="noopener noreferrer" title="' + stateLabel + " pull request " +
          esc(shortRepo(pr.repository)) + " #" + pr.number + '" aria-label="' + stateLabel + " pull request: " + esc(pr.title) + '">' +
          '<span class="linked-pr-icon ' + state + '">' + stateIcon + '</span><span class="linked-pr-title">' + esc(pr.title) + "</span></a>"
        );
      }).join("")
    : "";
  return '<div class="card">' + main + signals + linked + "</div>";
}

function laneIcon(lane) {
  switch (lane.id) {
    case "review-queue": case "needs-review": case "assigned": return ICONS.eye;
    case "ready-to-merge": case "ready": return ICONS.merge;
    case "ci-failing": case "blocked": return ICONS.xcircle;
    case "unresolved": return ICONS.chat;
    case "your-prs": case "yours": case "in-progress": return ICONS.pr;
    case "triage": return ICONS.tag;
    case "active": return ICONS.clock;
    default: return ICONS.dot2;
  }
}

function laneHtml(lane) {
  const collapsed = collapsedLanes.has(lane.id);
  const items = collapsed ? "" : (lane.items || []).map((it) => (it.pr ? prCard(it, laneCardActions(lane, it)) : issueCard(it))).join("");
  const tone = lane.tone || "muted";
  const repos = new Set((lane.items || []).map((it) => (it.pr || it.issue || {}).repository).filter(Boolean));
  const repoLabel = repos.size + (repos.size === 1 ? " repo" : " repos");
  const capped = typeof lane.cappedTotal === "number" && lane.cappedTotal > lane.items.length;
  const detail = capped
    ? "top " + lane.items.length + " of " + lane.cappedTotal
    : repoLabel;
  return '<section class="lane' + (collapsed ? " collapsed" : "") + '" data-lane="' + esc(lane.id) +
    '"' + (collapsed ? ' data-deferred="true"' : "") + '>' +
    '<button class="lane-head" data-lane-toggle="' + esc(lane.id) + '" aria-expanded="' + (collapsed ? "false" : "true") + '">' +
      '<span class="lane-ico t-' + tone + '">' + laneIcon(lane) + "</span>" +
      '<span class="lane-title">' + esc(lane.label) + "</span>" +
      '<span class="lane-count">' + lane.items.length + "</span>" +
      '<span class="lane-detail' + (capped ? " capped" : "") + '">' + detail + "</span>" +
      '<span class="lane-caret">' + ICONS.chev + "</span>" +
    "</button>" +
    '<div class="lane-body"><div class="inner"><div class="grid">' + items + "</div></div></div>" +
  "</section>";
}

/* ---- review attention board (full pr-dashboard parity) ---- */

function slugId(s) {
  return "b-" + String(s).toLowerCase().replace(/[^a-z0-9]+/g, "-").replace(/^-+|-+$/g, "");
}

// Buckets and the long Community list start collapsed so the focused queue stays the
// headline. New buckets can arrive in later partial snapshots; user toggles still win.
let reviewDefaultsSeeded = false;
const seededReviewBuckets = new Set();
function seedReviewCollapse(att) {
  for (const b of att.buckets || []) {
    const id = slugId(b.label);
    if (!seededReviewBuckets.has(id)) {
      seededReviewBuckets.add(id);
      collapsedLanes.add(id);
    }
  }
  if (reviewDefaultsSeeded) return;
  reviewDefaultsSeeded = true;
  collapsedLanes.add("community");
  collapsedLanes.add("attention-breakdown");
  collapsedLanes.add("later-in-queue");
}

function developerCountsHtml(list) {
  if (!list || !list.length) return "";
  const rows = list.map((d) =>
    '<div class="dev-row">' +
      avatarTag(d.avatarUrl || null, d.actor, "dev-av", 36) +
      '<div class="dev-main">' +
        '<span class="dev-name">' + esc(d.actor) + "</span>" +
        (d.latestUpdatedAt ? '<span class="dev-when">updated ' + timeAgo(d.latestUpdatedAt) + "</span>" : "") +
      "</div>" +
      '<span class="dev-count">' + d.openPullRequestCount + "</span>" +
    "</div>"
  ).join("");
  const activeCount = list.length;
  const totalPrs = list.reduce((n, d) => n + (d.openPullRequestCount || 0), 0);
  return collapsibleSect({
    id: "core-team",
    title: "Core team open PRs",
    icon: ICONS.usersSm,
    iconTone: "accent",
    count: totalPrs,
    note: activeCount + " active author" + (activeCount === 1 ? "" : "s"),
    subtitle: "Who is carrying open work across the loaded queue right now.",
    body: '<div class="dev-counts">' + rows + "</div>",
  });
}

// A collapsible secondary reference group (Community / Core team / Attention
// breakdown). Quieter header than the primary queues; collapse state persists.
function collapsibleSect(opts) {
  const id = opts.id;
  const collapsed = collapsedLanes.has(id);
  const deferred = collapsed && typeof opts.body === "function";
  const body = deferred ? "" : (typeof opts.body === "function" ? opts.body() : opts.body || "");
  const count = (opts.count != null)
    ? '<span class="sect-count">' + esc(String(opts.count)) + "</span>" : "";
  return '<section class="sect-group collapsible' + (collapsed ? " collapsed" : "") + '" data-sect="' + esc(id) +
    '"' + (deferred ? ' data-deferred="true"' : "") + '>' +
    '<button class="sect-head" data-collapse="' + esc(id) + '" aria-controls="' + esc(id) + '-body" aria-expanded="' + (collapsed ? "false" : "true") + '">' +
      (opts.icon ? '<span class="sect-icon t-' + (opts.iconTone || "muted") + '">' + opts.icon + "</span>" : "") +
      '<span class="sect-title">' + esc(opts.title) + "</span>" +
      (opts.note ? '<span class="sect-note">' + esc(opts.note) + "</span>" : "") +
      count +
      '<span class="sect-caret t-' + (opts.iconTone || "muted") + '">' + ICONS.chev + "</span>" +
    "</button>" +
    '<div class="collapse-body" id="' + esc(id) + '-body"' + (collapsed ? " inert" : "") + '><div class="collapse-inner">' +
      (opts.subtitle ? '<p class="sect-sub">' + esc(opts.subtitle) + "</p>" : "") +
      body +
    "</div></div>" +
  "</section>";
}

// A clean, always-expanded primary queue (PR queue / For you / Your PRs
// outside). Masonry cards with a title, count metric, and descriptive subtitle.
function queuePanel(opts) {
  const items = opts.items || [];
  const n = items.length;
  const capped = typeof opts.cappedTotal === "number" && opts.cappedTotal > n;
  const metric = capped ? "top " + n + " of " + opts.cappedTotal : n + " shown";
  const cardActions = typeof opts.cardActions === "function" ? opts.cardActions : null;
  let body;
  if (n) {
    const cards = items.map((it, index) => {
      const card = it.pr ? prCard(it, cardActions ? cardActions(it) : null) : issueCard(it);
      if (!opts.numbered) return card;
      const position = it.queuePosition || index + 1;
      return '<li value="' + position + '"><span class="queue-position">' + position + ".</span>" + card + "</li>";
    }).join("");
    body = opts.numbered ? '<ol class="focus-queue" role="list" aria-label="PR queue, urgent first, then first-readiness order">' + cards + "</ol>"
      : '<div class="grid">' + cards + "</div>";
  } else {
    body = '<div class="lane-empty">' + esc(opts.emptyText || "Nothing here right now.") + "</div>";
  }
  const collapsed = collapsedLanes.has(opts.id);
  return '<section class="qpanel collapsible' + (collapsed ? " collapsed" : "") + '" data-q="' + esc(opts.id) + '">' +
    '<button class="qhead" data-collapse="' + esc(opts.id) + '" aria-expanded="' + (collapsed ? "false" : "true") + '">' +
      '<span class="qdot t-' + (opts.tone || "muted") + '">' + (opts.icon || ICONS.dot2) + "</span>" +
      '<span class="qtitle">' + esc(opts.title) + "</span>" +
      '<span class="qmetric' + (capped ? " capped" : "") + '">' + metric + "</span>" +
      '<span class="qcaret t-' + (opts.tone || "muted") + '">' + ICONS.chev + "</span>" +
    "</button>" +
    '<div class="collapse-body"><div class="collapse-inner qbody">' +
      (opts.subtitle ? '<p class="qsub">' + esc(opts.subtitle) + "</p>" : "") +
      body +
    "</div></div>" +
  "</section>";
}

function reviewBoardHtml() {
  const att = state.attention;
  seedReviewCollapse(att);
  let html = "";

  // 1. PR queue — the focused, team-managed review queue (the headline).
  html += queuePanel({
    id: "pr-queue", title: "PR queue", tone: "danger", icon: ICONS.alertSm,
    subtitle: "Urgent PRs first; first readiness, oldest first within each group. Blocked PRs keep their readiness when they return.",
    items: att.focus || [], cappedTotal: att.focusTotal,
    numbered: true,
    cardActions: focusCardActions,
    emptyText: state.loading ? "Still checking watched repositories." :
      "Nothing is waiting on a reviewer right now \u00b7 anything blocked sits in the breakdown below.",
  });

  const remainder = att.focusRemainder || [];
  if (remainder.length) {
    html += collapsibleSect({
      id: "later-in-queue", title: "Later in queue", icon: ICONS.clock,
      count: remainder.length,
      subtitle: "Find a PR\u2019s position here. Prioritize the first 10 in PR queue for review.",
      body: '<ol class="queue-remainder" start="' + remainder[0].queuePosition + '" role="list" aria-label="Later in queue, urgent first, then first-readiness order">' +
        remainder.map((item) => '<li value="' + item.queuePosition + '"><span class="queue-position">' + item.queuePosition +
          '.</span><div class="queue-reference">' + urgencyBadge(item) + ' <a href="' + safeHref(item.pr.url) + '" target="_blank" rel="noreferrer">' +
          esc(item.pr.title) + '</a><span class="repo">' + esc(item.pr.repository) + " #" + item.pr.number + "</span></div></li>").join("") +
        "</ol>",
    });
  }

  // 2. For you — personalized highest-leverage actions beneath the shared priority.
  if (att.forMe && att.forMe.length) {
    html += queuePanel({
      id: "for-you", title: "For you", tone: "accent", icon: ICONS.sparkle,
      subtitle: "Your highest-leverage actions across every repo.",
      items: att.forMe.slice(0, 6), cappedTotal: att.forMe.length,
      cardActions: forYouCardActions,
    });
  }

  // 3. Your PRs outside PR queue — the viewer's own out-of-queue work.
  html += queuePanel({
    id: "outside-focus", title: "Your PRs outside PR queue", tone: "info", icon: ICONS.pr,
    subtitle: "Open non-draft PRs you authored that do not currently qualify for the focused queue.",
    items: (att.focusExclusions || []).slice(0, 10), cappedTotal: (att.focusExclusions || []).length,
    cardActions: focusCardActions,
    emptyText: state.loading ? "Still checking watched repositories." :
      "None right now \u00b7 every open PR you authored is already in the queue or still in draft.",
  });

  // 4. Community — external-contributor PRs, collapsible reference group.
  if (att.community && att.community.length) {
    const repos = new Set(att.community.map((c) => (c.pr || {}).repository).filter(Boolean));
    html += collapsibleSect({
      id: "community",
      title: "Community",
      icon: ICONS.globe,
      iconTone: "success",
      count: att.community.length,
      note: "external contributors \u00b7 " + repos.size + (repos.size === 1 ? " repo" : " repos"),
      subtitle: "Recently active external-contributor PRs, tracked apart from the core-team queue.",
      body: () => '<div class="grid">' + att.community.map((it) => (it.pr ? prCard(it, signalActions(it)) : issueCard(it))).join("") + "</div>",
    });
  }

  // 5. Core team open PRs — who is carrying open work right now.
  html += developerCountsHtml(att.developerCounts);

  // 6. Attention breakdown — every signal lane, collapsed by default, at the bottom.
  const buckets = (att.buckets || []).filter((b) => b.items && b.items.length);
  if (buckets.length) {
    const total = buckets.reduce((n, b) => n + b.items.length, 0);
    html += collapsibleSect({
      id: "attention-breakdown",
      title: "Attention breakdown",
      icon: ICONS.layers,
      iconTone: "warning",
      count: total,
      note: buckets.length + " lane" + (buckets.length === 1 ? "" : "s"),
      subtitle: "Every signal lane behind the queue. Expand one to see the PRs it groups.",
      body: () => buckets.map((b) => laneHtml({ id: slugId(b.label), label: b.label, tone: b.tone, items: b.items })).join(""),
    });
  }

  return html;
}

/* ---- topbar ---- */

function tabs() {
  const mode = requestedMode || (state ? state.mode : "review");
  const defs = [["review", "Review"], ["issues", "Issues"], ["ship", "Ship"], ["health", "Health"]];
  return '<div class="tabs">' + defs.map(([id, label]) =>
    '<button class="tab ' + (mode === id ? "active" : "") + '" data-mode="' + id + '">' + label + "</button>"
  ).join("") + "</div>";
}

function avatarStack(accts, size) {
  if (!accts || !accts.length) return "";
  const shown = accts.slice(0, 3);
  return '<span class="stack">' + shown.map((a) =>
    '<span class="stk-av' + (a.enterprise ? " ent" : "") + '" title="' +
      esc(a.login + (a.enterprise ? " \u00b7 " + (a.host || "Enterprise") : "")) + '">' +
      acctAvatar(a, size) +
      (a.enterprise ? '<span class="ent-dot" title="Enterprise">' + ICONS.building + "</span>" : "") +
    "</span>"
  ).join("") + (accts.length > shown.length ? '<span class="stk-more">+' + (accts.length - shown.length) + "</span>" : "") + "</span>";
}

function accountChip() {
  const active = (state && state.activeAccounts) || [];
  const anyEnt = active.some((a) => a.enterprise);
  let inner;
  if (!active.length) {
    inner = '<span class="sdot bg-muted"></span><span class="name">Accounts</span>';
  } else if (active.length === 1) {
    inner = avatarStack(active, 40) + '<span class="name">' + esc(active[0].login) + "</span>" +
      (anyEnt ? '<span class="ent-badge sm" title="GitHub Enterprise">' + ICONS.building + "Enterprise</span>" : "");
  } else {
    inner = avatarStack(active, 40) + '<span class="name">' + active.length + " accounts</span>" +
      (anyEnt ? '<span class="ent-badge sm" title="Includes a GitHub Enterprise account">' + ICONS.building + "</span>" : "");
  }
  return '<button class="acct-chip ' + (view === "accounts" ? "active" : "") + '" id="acct-btn" title="GitHub accounts">' +
    inner + ICONS.chev + "</button>";
}

function topbarHtml() {
  const notifCount = (state && state.notifications || []).length;
  const autoApply = autoApplyEnabled();
  const showUpdate = hasPendingUpdate() && !autoApply;
  const left = view === "queue"
    ? tabs()
    : '<button class="backbtn" id="back-btn">' + ICONS.back + "Back</button>";
  const right =
    (state ? accountChip() : "") +
    '<div class="tb-actions">' +
    (view === "queue" ? '<select class="layout-select" id="layout-select" aria-label="Dashboard layout"' + (!prefs ? " disabled" : "") + '>' +
      '<option value="grid"' + (prefs?.layout !== "rows" ? " selected" : "") + '>Grid</option>' +
      '<option value="rows"' + (prefs?.layout === "rows" ? " selected" : "") + '>Rows</option></select>' : "") +
    (healthOff() ? "" : '<button class="iconbtn live-tooltip ' + (refreshing ? "spin" : "") + '" id="refresh-btn" aria-label="' + refreshTooltip() +
      '" data-tooltip="' + refreshTooltip() + '">' + ICONS.refresh + "</button>") +
    '<button class="update-ready ' + (applyingUpdate ? "busy" : "") + '" id="apply-update-btn" type="button" ' +
      (showUpdate ? "" : "hidden ") + (applyingUpdate ? "disabled " : "") +
      'title="Apply the latest completed background update"><span class="update-dot"></span>Apply<span class="update-detail"> update</span></button>' +
    '<button class="refresh-pref ' + (autoApply ? "active" : "") + '" id="auto-apply-btn" type="button" role="switch" aria-checked="' +
      (autoApply ? "true" : "false") + '" title="' +
      (autoApply ? "Background updates apply automatically" : "Background updates wait until you apply them") +
      '"><span class="status-dot"></span><span class="refresh-label">Auto</span></button>' +
    '<button class="iconbtn ' + (view === "filters" ? "active" : "") + '" id="filters-btn" title="What\u2019s filtered">' + ICONS.funnel + "</button>" +
    '<button class="iconbtn ' + (view === "notifications" ? "active" : "") + '" id="bell-btn" title="Notifications">' + ICONS.bell +
      (notifCount ? '<span class="badge">' + notifCount + "</span>" : "") + "</button>" +
    '<button class="iconbtn ' + (view === "settings" ? "active" : "") + '" id="gear-btn" title="Settings">' + ICONS.gear + "</button>" +
    "</div>";
  return '<div class="topbar" id="topbar">' +
    '<button class="brand" id="brand-home" type="button" title="Back to review queue"><span class="mark">' + LOGO + '</span><span class="brand-text">Aspire Team App</span></button>' +
    left + '<span class="spacer"></span>' + right + "</div>";
}

/* ---- views ---- */

const HEALTH_STATUS = {
  healthy: { label: "Healthy", tone: "success" },
  running: { label: "Running", tone: "warning" },
  degraded: { label: "Degraded", tone: "warning" },
  failing: { label: "Failing", tone: "danger" },
  unavailable: { label: "Unavailable", tone: "muted" },
  unknown: { label: "Unknown", tone: "muted" },
};

function healthMeta(item) {
  return HEALTH_STATUS[item && item.state] || HEALTH_STATUS.unknown;
}

function healthRelativeTime(value) {
  if (!value || !Number.isFinite(new Date(value).getTime())) return "";
  return timeAgo(value);
}

function healthLastSuccess(item) {
  if (typeof item.daysSinceSuccess === "number") {
    return item.daysSinceSuccess === 0 ? "Today" : item.daysSinceSuccess + "d ago";
  }
  return "Not found";
}

function healthActionBtn(item, kind, label, target) {
  const key = actionKey(kind, item.id);
  const busy = inflightActions.has(key);
  const icon = kind === "diagnose-health" ? ICONS.pulse : ICONS.sparkle;
  const doneLabel = target === "new-session" ? "Repo session requested" : "Requested";
  return '<span ' + agentActionContainerAttrs() + ' data-kind="' + esc(kind) + '" data-source-id="' + esc(item.id) +
    '" data-done-label="' + esc(doneLabel) + '"><button class="card-btn cb-main' + (busy ? ' busy spin' : '') +
    '" type="button" data-target="' + esc(target) + '"' + (!agentActions.available || busy ? ' disabled' : '') +
    (busy ? ' aria-busy="true"' : '') +
    '><span class="cb-ico">' + (busy ? ICONS.refresh : icon) + '</span><span class="cb-label">' +
    esc(label) + "</span></button></span>";
}

function healthLatest(item) {
  if (!item.latest) return '<div class="health-latest">No recent validation signal is available.</div>';
  const latest = item.latest;
  const ago = healthRelativeTime(latest.at);
  let primary;
  if (item.provider === "github") {
    const sha = String(latest.id || "").slice(0, 7);
    primary = (sha ? "Commit " + sha : "Default-branch head") + (latest.actor ? " by " + latest.actor : "");
  } else {
    const result = latest.result || latest.status;
    primary = "Build " + (latest.number || latest.id || "") + (result ? " (" + result + ")" : "");
  }
  return '<div class="health-latest"><div class="health-latest-line"><b>' + esc(primary) + '</b>' +
    (ago ? '<time datetime="' + esc(latest.at || "") + '">' + esc(ago) + "</time>" : "") + "</div>" +
    (latest.message ? '<span class="commit-message" title="' + esc(latest.message) + '">' +
      esc(latest.message) + "</span>" : "") + "</div>";
}

function healthReasons(item) {
  const reasons = Array.isArray(item.reasons) ? item.reasons : [];
  const content = (reason) => {
    const summary = esc(reason.summary || "Health evidence is unavailable.");
    return reason.url
      ? '<a href="' + safeHref(reason.url) + '" target="_blank" rel="noreferrer">' + summary + "</a>"
      : "<span>" + summary + "</span>";
  };
  const primary = reasons[0] || {
    summary: item.state === "healthy" ? "Latest validation succeeded." : "No additional diagnostic evidence is available.",
  };
  const secondary = reasons.slice(1, 3);
  const icon = item.state === "healthy"
    ? ICONS.check
    : item.state === "failing"
      ? ICONS.alertSm
      : item.state === "running" || item.state === "degraded"
        ? ICONS.clock
        : ICONS.pulse;
  return '<div class="health-reasons"><div class="health-reason-banner"><span class="health-reason-icon">' +
    icon + '</span><div class="health-reason-content"><p class="health-primary-reason">' + content(primary) + "</p>" +
    (secondary.length
      ? '<ul class="health-secondary-reasons">' + secondary.map((reason) => "<li>" + content(reason) + "</li>").join("") + "</ul>"
      : "") + "</div></div></div>";
}

function healthEvidence(item) {
  const evidence = Array.isArray(item.evidence) ? item.evidence : [];
  if (!evidence.length) return "";
  const count = Math.min(evidence.length, 5);
  return '<details class="health-details"><summary><span>Evidence (' + count +
    ')</span><span class="health-details-chevron" aria-hidden="true">' + ICONS.chev + '</span></summary><div class="health-evidence">' +
    evidence.slice(0, 5).map((entry) =>
    '<a href="' + safeHref(entry.url || item.url) + '" target="_blank" rel="noreferrer"><span class="ev-label">' +
    esc(entry.label || "Evidence") + '</span><span class="ev-detail">' + esc(entry.detail || "") + "</span></a>"
  ).join("") + "</div></details>";
}

function healthCard(item, index, total, options = {}) {
  const meta = healthMeta(item);
  const provider = item.provider === "azure-devops" ? "Azure DevOps" : "GitHub";
  const providerIcon = item.provider === "azure-devops" ? ICONS.building : ICONS.pulse;
  const branch = String(item.branch || "Unknown").replace(/^refs\/heads\//, "");
  const grouped = !!options.grouped;
  const showHandle = options.showHandle !== false;
  const groupId = options.groupId || item.groupId || item.id;
  const orderName = options.groupName || item.groupName || item.name || item.repository || "health source";
  const titleText = grouped && item.provider === "github"
    ? "Default branch"
    : item.name || item.repository || "Health source";
  const title = item.url
    ? '<a href="' + safeHref(item.url) + '" target="_blank" rel="noreferrer">' +
      esc(titleText) + "</a>"
    : "<span>" + esc(titleText) + "</span>";
  let providerContext = item.provider === "azure-devops" && item.organizationName && item.project
    ? provider + " \u00b7 " + item.organizationName + "/" + item.project
    : item.provider === "github" && item.host
      ? provider + " \u00b7 " + item.host
      : provider;
  if (item.provider === "azure-devops" && item.discovered) {
    const discoveryKind = item.discovery?.kind;
    const discoveryLabel = discoveryKind === "official-default"
      ? "Official default"
      : discoveryKind === "azure-cli-default" || !discoveryKind
        ? "Auto\u2011discovered"
        : null;
    if (discoveryLabel) providerContext += " \u00b7 " + discoveryLabel;
  }
  const streak = item.failureStreak > 0
    ? String(item.failureStreak) + (item.failureStreakLowerBound ? "+" : "")
    : "0";
  const actionTarget = item.canOpenRepoSession ? "new-session" : "current-session";
  const fixLabel = item.canOpenRepoSession ? "Fix in repo" : "Work fix here";
  const handle = showHandle
    ? '<button class="health-drag" type="button" draggable="' + (state?.loading ? "false" : "true") +
      '"' + (state?.loading ? " disabled" : "") + ' data-health-drag="' +
      esc(groupId) + '" aria-label="Reorder ' + esc(orderName) +
      ". Position " + (index + 1) + " of " + total +
      '." aria-describedby="health-order-help" title="Drag to reorder. Arrow keys also move this group."></button>'
    : "";
  const orderStatus = showHandle
    ? '<span class="health-order-status" aria-hidden="true">' + (index + 1) + " of " + total + "</span>"
    : "";

  return '<article class="health-card ' + esc(item.state || "unknown") + (grouped ? " grouped-source" : "") +
    '" data-health-id="' + esc(item.id) + '">' +
    '<div class="health-card-top">' + handle +
    '<span class="health-provider">' + providerIcon + '</span><div class="health-title">' +
    title + '<span class="provider-name">' + esc(providerContext) + '</span></div><span class="health-state"><span class="health-state-dot"></span>' +
    esc(meta.label) + "</span></div><div class=\"health-card-body\">" +
    healthLatest(item) +
    healthReasons(item) +
    '<div class="health-metrics"><div class="health-metric"><span class="k">Last success</span><span class="v">' +
    esc(healthLastSuccess(item)) + '</span></div><div class="health-metric"><span class="k">Failure streak</span><span class="v">' +
    esc(streak) + '</span></div><div class="health-metric"><span class="k">Branch</span><span class="v" title="' +
    esc(branch) + '">' + esc(branch) + "</span></div></div>" +
    healthEvidence(item) + "</div>" +
    '<div class="health-actions">' + healthActionBtn(item, "diagnose-health", "Diagnose here", "current-session") +
    healthActionBtn(item, "fix-health", fixLabel, actionTarget) +
    orderStatus + "</div></article>";
}

function healthView() {
  if (healthOff()) {
    return '<div class="state"><p>Health is turned off. Open Settings to turn it on.</p></div>';
  }
  const health = state.health || {};
  const groups = healthReportGroups(Array.isArray(health.items) ? health.items : []);
  const errors = state.errors && state.errors.length
    ? '<div class="errbar">' + esc(state.errors.join(" \u00b7 ")) + "</div>"
    : "";
  const cis = groups.map(groupCi);
  const pageIndex = healthPage ? groups.findIndex((group) => group.id === healthPage) : -1;
  if (pageIndex < 0) healthPage = null;
  const freshness = '<p class="ci-fresh" id="ci-fresh" role="status">' + ciFreshnessHtml() + "</p>";
  const body = groups.length
    ? (pageIndex >= 0 ? healthRepoPage(groups[pageIndex], cis[pageIndex]) : healthBrokenHtml(groups, cis))
    : (prefs?.healthRefresh === "manual" && !state.loading
      ? '<div class="state"><p>' + esc(state.message || "No cached Health sources for the current configuration.") +
        '</p></div>'
      : '<div class="state"><div class="ico">' + ICONS.pulse + "</div><h2>" +
      (state.loading ? "Checking repository health\u2026" : "No health sources configured") + "</h2><p>" +
      (state.loading ? "Results appear as each source completes." : "Watch a GitHub repository or add an Azure DevOps pipeline in Settings.") +
      "</p></div>");

  const navigation = '<div class="ci-navigation">' + (groups.length ? healthSwitcher(groups, cis) : "") +
    '<span class="ci-age" id="ci-age" role="status">' + ciFreshnessHtml(true) + "</span></div>";
  return (pageIndex >= 0 ? "" : errors) + '<div class="health-shell">' + navigation + body + freshness +
    '<span hidden id="health-order-help">Drag or use the arrow keys to reorder repositories.</span>' +
    '<p class="health-order-status" id="health-order-announcement" aria-live="polite">' +
    esc(healthOrderAnnouncement) + "</p></div>";
}

/* ---- CI health: overview and repository pages ----
   Repositories get one of two collection levels (constants.mjs ciHealthRepositories):
   - "full" (microsoft/aspire): seven-day lane status from published snapshots.
   - "recent" (every other repository): the latest status of each Health source only.
   The overview uses a cadence-aware failure rating for rolling lanes and latest failures elsewhere. */

let ciReport = null;       // { config, repositories: { "<owner>/<name>": { report, generation } } }
let ciReportError = null;
let pendingCiReport = null;
const explicitCiGenerations = new Map();
let ciGenerationAcknowledgment = 0;
let ciReportLoading = null;
let ciReportWasVisible = false;
let previousCiRefreshMode;
let ciPollTimer = null;
let ciAgeTimer = null;
let ciGenerateStarting = false;
let queuedToolbarRepository = null;
let healthPage = null;     // null = overview; otherwise a health repository group id
const ciOpenLanes = new Set(); // report lane ids whose card is open under their table row

const CI_TONE_RANK = { danger: 0, warning: 1, none: 2, success: 3 };
const CI_TONE_LABEL = { danger: "Unhealthy", warning: "Degraded", success: "Healthy", none: "Unrated" };
const CI_LATEST_TONE = { failing: "danger", degraded: "warning", healthy: "success" };
const CI_LANE_GROUPS = ["Main", "Release", "Other scheduled workflows", "PR CI", "Other workflows"];
const CI_SCHEDULED_GROUPS = new Set(["Scheduled and outerloop", "Other scheduled workflows"]);

function hasPendingUpdate() {
  return !!(updateAvailable || pendingCiReport && ciReportVisible());
}

function ciConfig() {
  return (ciReport && ciReport.config) || { repositories: {} };
}

function ciRepoWatched(repository) {
  // The report endpoint has already checked scope. Once preferences arrive, they also
  // hide an old report immediately if the user stopped watching the repository.
  return !prefs?.accounts || Object.entries(prefs.accounts).some(([id, account]) =>
    (!id.includes("/") || id.startsWith("acct:github.com/")) &&
    account?.active && account.repos?.some((repo) => repo.toLowerCase() === repository));
}

function healthReportGroups(items) {
  const groups = healthRepositoryGroups(items);
  for (const repository of Object.keys(ciConfig().repositories)) {
    if (!ciRepoWatched(repository) || !ciRepo(repository)?.report) continue;
    const id = "repository:github.com/" + repository;
    const group = groups.find((entry) => entry.id === id || entry.items.some((item) =>
      item.provider === "github" && (!item.host || item.host === "github.com") && item.repository === repository));
    if (group) group.snapshotRepository = repository;
    else groups.push({ id, name: repository, items: [], snapshotRepository: repository });
  }
  return groups;
}

// Report age is independent of the publisher's snapshot cadence.
const CI_STALE_MS = 60 * 60 * 1000;
const CI_REFRESH_MIN_AGE_MS = 10 * 60 * 1000;

function ciReportStamp(report) {
  return report?.renderedAt || report?.cutoff;
}

function ciReportIsOld(report) {
  return Date.now() - Date.parse(ciReportStamp(report)) > CI_STALE_MS;
}

function ciFailureMessage(last) {
  const provider = last?.code === "azdo_auth_required" ? "Azure DevOps"
    : ["github_auth_required", "github_access_denied"].includes(last?.code) ? "GitHub Actions" : null;
  return (provider ? provider + " lanes could not refresh: " : "") + last.message;
}

function ciAzureAccessNote(report) {
  const reason = report?.azureAccess?.reason;
  if (!reason) return "";
  const reasons = {
    sign_in_required: "Azure CLI sign-in required",
    access_denied: "this account cannot read the pipelines",
    unreachable: "Azure CLI or the service could not be reached",
    snapshot_unavailable: "published snapshot unavailable; check Azure CLI access",
  };
  return "No Azure DevOps access (" + (Object.hasOwn(reasons, reason) ? reasons[reason] : "builds unavailable") + ")";
}

// Keep ages visible without repeating the exact timestamps or routine collection details.
function ciFreshnessHtml(compact = false) {
  const scopedRepo = healthPage && healthReportGroups().find((group) => group.id === healthPage);
  const repository = scopedRepo ? groupCi(scopedRepo).repository : null;
  const repos = Object.entries(ciReport?.repositories || {}).filter(([name]) => ciRepoWatched(name) && (!scopedRepo || name === repository));
  if (!repos.length && !compact && ciReportError) return '<span class="ci-fresh-old">' + esc(ciReportError) + "</span>";
  const parts = repos.map(([name, data]) => {
    const label = repos.length > 1 ? esc(name) + ": " : "";
    const cutoff = data.report?.cutoff;
    const azureCutoff = data.report?.azureCutoff;
    const azureAccess = ciAzureAccessNote(data.report);
    const times = [cutoff && "GitHub: " + ciTime(cutoff), azureCutoff && "Azure: " + ciTime(azureCutoff)]
      .filter(Boolean).join(" \u00b7 ");
    if (compact) {
      const stamp = ciReportStamp(data.report);
      if (!data.generation?.running && !stamp) return "";
      const old = !data.generation?.running && ciReportIsOld(data.report);
      const text = data.generation?.running ? "Updating\u2026" : "Updated " + timeAgo(stamp);
      return '<span class="' + (old ? "ci-age-old" : "") + '" title="' + esc(times) + '">' + label + esc(text) + "</span>";
    }
    if (data.generation && data.generation.running) return "<span>" + label + "refreshing CI data\u2026</span>";
    if (data.generation?.last && !data.generation.last.ok) {
      return '<span class="ci-fresh-old">' + label + esc(ciFailureMessage(data.generation.last)) +
        (data.report ? " Previous report remains visible and may be out of date." : "") + "</span>";
    }
    if (!cutoff && !azureCutoff) return "<span>" + label + "no CI report yet</span>";
    const ages = [cutoff && "GitHub " + timeAgo(cutoff), azureCutoff && "Azure " + timeAgo(azureCutoff)]
      .filter(Boolean).join(" \u00b7 ");
    return '<span class="' + (ciReportIsOld(data.report) ? "ci-age-old" : "") + '" title="' + esc(times) + '">' + label +
      esc(ages) + "</span>" + (azureAccess ? ' \u00b7 <span class="ci-fresh-old">' + esc(azureAccess) + "</span>" : "") +
      (data.report?.collectionMessage ? " \u00b7 " + esc(data.report.collectionMessage) : "");
  });
  if (ciReportError && !compact) parts.push('<span class="ci-fresh-old">' + esc(ciReportError) + "</span>");
  return parts.filter(Boolean).join(" \u00b7 ");
}

function ciRepo(repository) {
  return (ciReport && ciReport.repositories && ciReport.repositories[repository]) || null;
}

// Which report each repository shows, e.g. "microsoft/aspire=20261214T192304Z-team-canvas".
function ciAudits(data) {
  const repos = (data && data.repositories) || {};
  return Object.keys(repos).sort().map((name) => name + "=" + ((repos[name].report && repos[name].report.audit) || "")).join(" ");
}

function ciReportVisible() {
  return view === "queue" && state?.mode === "health" && !requestedMode && !healthOff();
}

function healthOff() {
  return state?.mode === "health" && prefs?.healthRefresh === "off" && (!requestedMode || requestedMode === "health");
}

function laneMatches(pattern, id) {
  return pattern.endsWith("*") ? id.startsWith(pattern.slice(0, -1)) : id === pattern;
}

function sourceLane(item) {
  const branch = String(item.branch || "").replace(/^refs\/heads\//, "");
  const github = item.provider === "github";
  return {
    id: item.id,
    provider: item.provider,
    group: branch === "main" ? "Main" : /^release\/\d+\.\d+$/.test(branch) ? "Release" : "Other workflows",
    label: github ? "Default branch" + (branch ? " (" + branch + ")" : "") : item.name || "Azure DevOps pipeline",
    url: item.url || null,
    tone: CI_LATEST_TONE[item.state] || "none",
    status: healthMeta(item).label,
    latest: true,
  };
}

function uncoveredCiLane(item) {
  const lane = sourceLane(item);
  return item.provider === "azure-devops" ? { ...lane, group: "Other workflows" } : lane;
}

function worstTone(lanes) {
  const rated = lanes.filter((lane) => lane.tone !== "none");
  if (!rated.length) return "none";
  return rated.reduce((worst, lane) => (CI_TONE_RANK[lane.tone] < CI_TONE_RANK[worst] ? lane.tone : worst), "success");
}

function groupCi(group) {
  const config = ciConfig();
  // The snapshot describes github.com only; an Enterprise repository with the same owner/name
  // must not borrow the github.com report.
  const github = group.items.find((item) => item.provider === "github" && (!item.host || item.host === "github.com"));
  const candidate = group.snapshotRepository || github?.repository;
  const repoConfig = (candidate && ciRepoWatched(candidate) && config.repositories[candidate]) || null;
  const full = !!(repoConfig && repoConfig.collection === "full");
  const repository = full ? candidate : null;
  const report = (full && (ciRepo(repository) || {}).report) || null;
  const sources = group.items.map(sourceLane).sort((a, b) => a.label.localeCompare(b.label) || a.id.localeCompare(b.id));
  if (!report) {
    // Recent repositories, and full ones before their first report: latest status only.
    return { full, repository, report: null, lanes: [], critical: sources, tone: worstTone(sources) };
  }
  // Criticality controls inclusion on Overview, not a lane's branch group.
  const lanes = (report.lanes || []).map((lane) => {
    const critical = Object.hasOwn(lane, "critical")
      ? lane.critical === true
      : (repoConfig.critical || []).some((pattern) => laneMatches(pattern, lane.id));
    return { ...lane, critical, group: ciLaneGroup(lane) };
  });
  const uncovered = group.items.filter((item) => {
    if (item === github) return !lanes.some((lane) => lane.id === "github-ci-main");
    if (item.provider !== "azure-devops") return true;
    const branch = String(item.branch || "").replace(/^refs\/heads\//, "");
    const internal = item.id === "azdo:dnceng/internal/1602";
    const id = internal && branch === "main" ? "azdo-internal-main"
      : item.id === "azdo:dnceng/internal/1693" && branch === "main" ? "azdo-source-index-main"
      : internal && /^release\/\d+\.\d+$/.test(branch) ? "azdo-internal-release-" + branch.slice(8) : null;
    return !lanes.some((lane) => lane.id === id);
  });
  const critical = [...lanes.filter((lane) => lane.critical), ...uncovered.map(uncoveredCiLane)];
  return { full, repository, report, lanes, critical, tone: worstTone(critical) };
}

function ciTime(iso) {
  if (!iso) return "unknown";
  const d = new Date(iso);
  if (isNaN(d.getTime())) return "unknown";
  return d.toLocaleString("en-US", { timeZone: "America/New_York", month: "short", day: "numeric", hour: "numeric", minute: "2-digit" }) + " ET";
}

function ciPct(rate) {
  return typeof rate === "number" ? (Math.round(rate * 10) / 10) + "%" : "\u2014";
}

// Below this many runs a percentage swings too far on one result, so show the count instead.
const CI_MIN_RATE_RUNS = 5;

function ciRateText(window) {
  return window.evaluated < CI_MIN_RATE_RUNS ? window.passed + "/" + window.evaluated : ciPct(window.rate);
}

// "47.1% ↓ from 57.6%": the 7-day rate and its direction against the 7 days before. A change
// under one point reads as steady.
function ciWeekParts(lane) {
  const current = lane.current;
  if (!current || !current.evaluated) return null;
  const prior = lane.prior;
  if (!prior || !prior.evaluated) return { rate: ciRateText(current), change: "" };
  const diff = current.rate - prior.rate;
  const arrow = Math.abs(diff) < 1 ? "\u2248" : diff < 0 ? "\u2193" : "\u2191";
  return { rate: ciRateText(current), change: arrow + " from " + ciRateText(prior) };
}

// Latest first tries, oldest first; each mark links to its run.
function ciRunsHtml(runs) {
  if (!Array.isArray(runs) || !runs.length) return "";
  return '<span class="ci-runs">' + runs.map((run) => {
    const outcome = run.status === "running" ? "running" : run.initial === "success" ? "pass" : run.initial === "failure" ? "fail" : "other";
    const word = outcome === "pass" ? "passed" : outcome === "fail" ? "failed" : String(run.initial || "unknown");
    const title = esc([ciTime(run.at) + " \u00b7 " + (outcome === "running" ? "still running" : "first try " + word),
      run.running && outcome !== "running" ? "rerun in progress" : ""].filter(Boolean).join("\n"));
    const mark = outcome === "pass" ? "\u2713" : outcome === "fail" ? "\u2717" : outcome === "running" ? "\u25CF" : "\u2022";
    return run.url
      ? '<a class="ci-run ' + outcome + '" href="' + safeHref(run.url) + '" target="_blank" rel="noreferrer" title="' + title + '">' + mark + "</a>"
      : '<span class="ci-run ' + outcome + '" title="' + title + '">' + mark + "</span>";
  }).join("") + "</span>";
}

function ciIdleLabel(lane) {
  const last = lane.tone === "danger" ? " \u00b7 last run failed" : lane.tone === "success" ? " \u00b7 last run passed" : "";
  return "Idle since " + ciTime(lane.idle) + last;
}

function ciDot(tone) {
  const status = esc(CI_TONE_LABEL[tone] || CI_TONE_LABEL.none);
  return '<span class="ci-dot ' + esc(tone) + '" role="img" aria-label="' + status + '" title="' + status + '"></span>';
}

function ciLegendHtml() {
  return '<p class="ci-section-note ci-legend" title="Last runs are first tries, oldest to newest. Idle lanes keep their last result. ' +
    "Arrows compare with the prior 7 days; under " + CI_MIN_RATE_RUNS + " runs show as a count. " +
    'Select a lane for its chart and builds.">' +
    '<span class="ci-run pass">\u2713</span> passed \u00b7 <span class="ci-run fail">\u2717</span> failed \u00b7 ' +
    '<span class="ci-run running">\u25CF</span> running \u00b7 dot = 7-day health</p>';
}

function ciLaneMetrics(lane) {
  const metric = (name, period, current) => {
    const days = lane.daily || [];
    const range = days.length < 14 ? '' : ' data-tooltip="' + esc(ciChartRange(days.at(current ? -7 : -14).date,
      days.at(current ? -1 : -8).date)) + ' (UTC)"';
    return '<div class="ci-lane-metric' + (current ? ' current' : '') + '"' + range + '><span>' +
      name + '</span><strong>' + (period ? period.rate == null ? "N/A" : period.rate.toFixed(1) + "%" : "Unavailable") + '</strong>' +
      (period ? '<small>' + period.passed + '/' + period.evaluated + ' passed on first try</small>' : '') + '</div>';
  };
  const change = lane.current?.rate != null && lane.prior?.rate != null ? lane.current.rate - lane.prior.rate : null;
  return '<div class="ci-lane-metrics">' + metric("Prior 7 days", lane.prior, false) +
    '<span class="ci-lane-delta" aria-label="Change versus prior 7 days"><span>\u2192</span><span>' +
    (change === null ? '\u2014' : (change >= 0 ? '+' : '') + change.toFixed(1) + ' pp') +
    '</span></span>' + metric("Last 7 days", lane.current, true) + '</div>';
}

const ciChartDateFormat = new Intl.DateTimeFormat("en-US", { timeZone: "UTC", month: "short", day: "numeric" });

function ciChartDate(date) {
  return ciChartDateFormat.format(new Date(date + "T00:00:00Z"));
}

function ciChartRange(start, end) {
  const format = start.slice(0, 4) === end.slice(0, 4) ? ciChartDateFormat :
    new Intl.DateTimeFormat("en-US", { timeZone: "UTC", month: "short", day: "numeric", year: "numeric" });
  return format.formatRange(new Date(start + "T00:00:00Z"), new Date(end + "T00:00:00Z"));
}

function ciLaneChart(lane) {
  const daily = lane.daily || [];
  if (!daily.some((day) => day.passed !== null)) return '<p class="ci-none">No daily coverage in this snapshot.</p>';
  const top = 22, baseline = 202, volumeTop = 247, volumeBottom = 302;
  const step = 634 / daily.length;
  const width = Math.min(42, step * .65);
  const x = (index) => 48 + (index + .5) * step;
  const y = (rate) => baseline - (baseline - top) * rate / 100;
  const busiest = Math.max(1, ...daily.map((day) => day.passed + day.failed));
  // Round the lane-local volume scale to readable integral ticks.
  const roughStep = Math.max(1, busiest / 5);
  const unit = 10 ** Math.floor(Math.log10(roughStep));
  const countStep = [1, 2, 5, 10].map((factor) => factor * unit).find((value) => value >= roughStep);
  const maximum = Math.ceil(busiest / countStep) * countStep;
  const hatch = 'ci-hatch-' + lane.id.replace(/[^a-zA-Z0-9_-]/g, '-');
  const rect = (kind, left, top, w, h, extra = '') => '<rect class="' + kind + '" x="' + left +
    '" y="' + top + '" width="' + w + '" height="' + h + '"' + extra + '>';
  const tooltip = (label) => ' aria-label="' + esc(label) + '" data-tooltip="' + esc(label) + '"';
  const dot = (kind, index, rate, title) => '<circle class="' + kind + '" cx="' + x(index) + '" cy="' + y(rate) +
    '" r="4" tabindex="0"' + tooltip(title) + '/>';
  const grid = (height, label) => '<line class="grid" x1="48" x2="682" y1="' + height + '" y2="' + height +
    '"/><text x="40" y="' + (height + 4) + '" text-anchor="end">' + label + '</text>';
  const bands = daily.map((day, i) => day.partial ? rect("partial-day", x(i) - step / 2, top, step, volumeBottom - top,
    tooltip(day.date + ': partial day')) + '</rect>' : '').join('');
  let dots = "", empty = "", ticks = "";
  const trendSegments = [];
  let previousPoint = null, activeSegment = null;
  const bars = daily.map((day, i) => {
    const total = day.passed + day.failed;
    let label = day.date + ': ';
    const center = x(i), left = center - width / 2;
    if ((i % 7 === 0 && daily.length - 1 - i >= 2) || i === daily.length - 1) {
      ticks += '<line class="grid" x1="' + center + '" x2="' + center + '" y1="' + top + '" y2="' + volumeBottom + '"/>' +
        '<text text-anchor="middle" x="' + center + '" y="321">' + esc(ciChartDate(day.date)) + (day.partial ? '*' : '') + '</text>';
    }
    if (typeof day.trend === "number") {
      const incomplete = day.trendCoveredDays < 7;
      const point = center + ' ' + y(day.trend);
      if (previousPoint) {
        const dashed = previousPoint.incomplete || incomplete;
        if (activeSegment?.dashed !== dashed) {
          activeSegment = { dashed, path: 'M' + previousPoint.point };
          trendSegments.push(activeSegment);
        }
        activeSegment.path += ' L' + point;
      }
      previousPoint = { point, incomplete };
      dots += dot('trend' + (day.partial ? ' partial' : '') + (incomplete ? ' incomplete' : ''), i, day.trend,
        label + '7-day trend ' + ciPct(day.trend) +
        (day.trendCount ? ' (' + day.trendPassed + '/' + day.trendCount + ' passed)' : '') +
        (day.trendCoveredDays != null ? ', ' + day.trendCoveredDays + ' of 7 days covered' : '') +
        (day.partial ? ', partial day' : ''));
    } else {
      previousPoint = null;
      activeSegment = null;
    }
    if (!total) {
      const covered = day.passed !== null;
      if (covered && !day.hasRuns) empty += dot("empty", i, 0, label + 'no runs');
      label += !covered ? 'missing coverage' : day.hasRuns ? 'no evaluated builds' : 'no runs';
      return '<text text-anchor="middle" x="' + center + '" y="297" tabindex="0"' + tooltip(label) + '>' +
        (covered ? '0' : '?') + '</text>' +
        (covered ? '' : '<text text-anchor="middle" x="' + center + '" y="' + (baseline - 5) + '">?</text>');
    }
    label += day.passed + '/' + total + ' passed on first try (' + ciPct(100 * day.passed / total) +
      '), ' + day.failed + ' failed' + (day.partial ? ', partial day' : '');
    const edge = y(100 * day.passed / total);
    const volume = (volumeBottom - volumeTop) * total / maximum;
    const low = total < CI_MIN_RATE_RUNS;
    // Keep low-volume fills distinguishable from the canvas in both color modes.
    const opacity = ' fill-opacity="' + Math.min(1, .8 + .2 * total / 10) + '"';
    return '<g tabindex="0"' + tooltip(label) + '>' +
      (day.passed ? rect("daily-pass", left, edge, width, baseline - edge, opacity) + '</rect>' : '') +
      (day.failed ? rect(low ? "daily-fail low-volume" : "daily-fail", left, top, width, edge - top,
        ' fill="url(#' + hatch + ')"' + opacity) + '</rect>' : '') +
      rect("bar-outline", left, top, width, baseline - top) + '</rect>' +
      rect("volume-bar", left, volumeBottom - volume, width, volume) + '</rect></g>';
  }).join('');
  const endpoint = daily.findLast((day) => typeof day.trend === "number");
  // Empty markers sit above the trend so a no-run day can't look like a 0% daily rate.
  return '<figure><figcaption><b>Daily rate + trailing 7-day trend</b> \u00b7 ' +
    esc(ciChartRange(daily[0].date, daily.at(-1).date)) + ' (' + daily.length + ' UTC dates, cutoff day partial) \u00b7 volume below</figcaption>' +
    '<svg class="ci-lane-chart" viewBox="0 0 730 330" role="img" aria-label="Daily first-try pass rate and seven-day trend">' +
    '<defs><pattern id="' + hatch + '" width="7" height="7" patternUnits="userSpaceOnUse">' +
    '<rect class="hatch-background" width="7" height="7"/><path class="hatch-line" d="M-2 2L2-2M0 7L7 0M5 9L9 5"/></pattern></defs>' +
    bands + ticks + [0, 50, 100].map((rate) => grid(y(rate), rate + '%')).join('') +
    '<text x="48" y="235">Evaluated builds (lane scale)</text>' + grid(volumeTop, maximum) + grid(volumeBottom, 0) +
    bars + trendSegments.map(({ path, dashed }) => '<path class="trend-halo' + (dashed ? ' incomplete-line' : '') +
      '" d="' + path + '"/><path class="trend-line' + (dashed ? ' incomplete-line' : '') + '" d="' + path + '"/>').join('') +
    dots + empty + '</svg><small>Blue line: trailing 7-day pass rate' + (endpoint ? '; latest plotted: <b>' +
      ciPct(endpoint.trend) + '</b> (ending ' + esc(ciChartDate(endpoint.date)) + ')' : '') +
    '. Each point pools evaluated builds from the last seven UTC dates. Dashed means incomplete coverage; gaps mean no evaluated builds. ' +
    'Hollow blue includes the snapshot cutoff day; hollow gray means no runs. ' +
    'Hatched red means failed; fainter bars mean fewer builds. ? = missing coverage; * = partial day.</small></figure>';
}

function ciLaneBuildNotes(lane) {
  const evidence = (lane.runs || []).filter((run) => run.failedTests);
  const covered = (lane.daily || []).filter((day) => day.passed !== null);
  const notes = lane.buildNotes;
  if (!notes && !evidence.length && !covered.length) return "";
  const latest = notes?.latest;
  const at = (run) => run.url ? '<a href="' + safeHref(run.url) + '" target="_blank" rel="noreferrer">' +
    esc(ciTime(run.at)) + '</a>' : esc(ciTime(run.at));
  return '<details class="ci-lane-notes"><summary>Build notes</summary>' +
    '<p>Rates reflect first tries. Reruns do not erase first-try failures.</p>' +
    (notes?.firstDate ? '<p>Retained coverage: ' + esc(ciChartRange(notes.firstDate, notes.lastDate)) + ' (UTC).</p>' : '') +
    (covered.length ? '<p>Snapshot covers ' + covered.length + ' of ' + lane.daily.length + ' chart dates (UTC).</p>' : '') +
    (latest ? '<p>Latest completed outcome: ' + at(latest) + ' \u00b7 ' + esc(
      latest.final === "success" ? "Passed" : latest.final === "failure" ? "Failed" :
        (latest.final || "unknown").replaceAll("_", " ").replace(/^./, (char) => char.toUpperCase())) + '</p>' : '') +
    (evidence.length ? '<ul>' + [...evidence].reverse().map((run) => '<li>' + at(run) + ' \u00b7 ' +
      'Failed \u00b7 ' + (run.failedTestsLowerBound ? "at least " : "") + esc(run.failedTests) +
      ' failed tests in published evidence</li>').join('') + '</ul>' : '') + '</details>';
}

function ciLaneChartValues(daily) {
  if (!daily?.some((day) => day.passed !== null)) return "";
  const cell = (passed, count, rate) => count == null ? "Unavailable" : count === 0 ? "0 builds" : passed + '/' + count + ' \u00b7 ' + ciPct(rate);
  return '<details class="ci-lane-values"><summary>Chart values</summary><table><thead><tr><th>UTC date</th>' +
    '<th>Daily outcomes</th><th>7-day pass rate</th></tr></thead><tbody>' +
    daily.map((day) => '<tr><th scope="row">' + esc(day.date) + (day.partial ? ' (partial)' : '') + '</th><td>' +
      cell(day.passed, day.passed === null ? null : day.passed + day.failed, 100 * day.passed / (day.passed + day.failed)) +
      '</td><td>' + cell(day.trendPassed, day.trendCount, day.trend) +
      (day.trendCoveredDays < 7 ? ' (' + day.trendCoveredDays + ' of 7 days covered)' : '') + '</td></tr>').join('') + '</tbody></table></details>';
}

function ciLaneDetailRow(lane) {
  return '<tr class="ci-lane-detail" data-lane-detail="' + esc(lane.id) + '"><td colspan="4"><div class="ci-lane-panel">' +
    (lane.url ? '<a class="ci-lane-pipeline" href="' + safeHref(lane.url) + '" target="_blank" rel="noreferrer">Pipeline \u2197</a>' : '') +
    ciLaneMetrics(lane) + (lane.buildNotes?.hasGaps ? '<small>Gaps in coverage; eligible builds may be missing.</small>' : '') +
    ciLaneBuildNotes(lane) + ciLaneChart(lane) +
    (lane.buildNotes?.reruns != null ? '<small>' + (lane.buildNotes.reruns ? 'Last 7 days: ' + lane.buildNotes.reruns + ' of ' +
      lane.current.evaluated + ' builds rerun; ' + lane.buildNotes.recovered + ' first-try failures later passed.' :
      'No reruns in the last 7 days.') + '</small>' : '') + ciLaneChartValues(lane.daily) + '</div></td></tr>';
}

// Lane details under PR CI: its color rule (green starts below the target) and reruns.
function ciLaneNote(lane) {
  const parts = [];
  if (typeof lane.target === "number") {
    parts.push("Target " + lane.target + "%" + (typeof lane.greenFrom === "number"
      ? "; rated green from " + ciPct(lane.greenFrom) + ", orange from " + ciPct(lane.orangeFrom)
      : ""));
  }
  if (typeof lane.afterReruns === "number" && lane.current && lane.current.evaluated) {
    parts.push("7 days: " + lane.afterReruns + "/" + lane.current.evaluated + " green after reruns");
  }
  return parts.length ? "<small>" + esc(parts.join(" \u00b7 ")) + "</small>" : "";
}

function ciLaneCredentialNote(lane, report) {
  const generation = ciRepo(report.repository)?.generation;
  const last = generation?.last;
  if (generation?.running || !last || last.ok) return "";
  // Lane URLs are already part of older saved reports, including those created
  // before the canvas could attach credential failures to individual lanes.
  const url = lane.url || "";
  const matches = last.code === "azdo_auth_required" && /^https:\/\/(?:dev\.azure\.com|[^/]+\.visualstudio\.com)\//i.test(url)
    || ["github_auth_required", "github_access_denied"].includes(last.code)
      && (/^https:\/\/github\.com\//i.test(url) || lane.id === "github-pr-ci");
  return matches ? '<small class="ci-lane-credential">Last refresh failed: ' + esc(last.message) + "</small>" : "";
}

function ciLaneTable(lanes, report, repositoryHeading) {
  const heading = repositoryHeading ? "<h2>" + esc(repositoryHeading) + "</h2>" : "";
  if (!lanes.length && !heading) return "";
  return '<section class="ci-section ci-lanes">' + heading +
    (lanes.length ? ciLegendHtml() + ciLaneTables(lanes, report) : "") + "</section>";
}

function ciLaneGroup(lane) {
  return CI_SCHEDULED_GROUPS.has(lane.group) ? "Other scheduled workflows" : lane.group;
}

function compareCiLaneProviders(a, b) {
  return Number(b.provider === "azure-devops") - Number(a.provider === "azure-devops");
}

function ciLaneGroups(lanes, repository) {
  return CI_LANE_GROUPS.map((name) => {
    const rows = lanes.filter((lane) => ciLaneGroup(lane) === name);
    if (repository === "microsoft/aspire") rows.sort(compareCiLaneProviders);
    return { name, rows };
  }).filter(({ rows }) => rows.length);
}

function ciLaneColumns() {
  return "<thead><tr><th>Lane</th><th>Last 48 hours</th><th>Last 7 days</th><th>Last runs</th></tr></thead>";
}

function ciLaneTables(lanes, report) {
  return ciLaneGroups(lanes, report.repository).map(({ name, rows }) => {
    return '<div class="ci-table-wrap"><table class="ci-table"><caption>' + esc(name) + "</caption>" +
      ciLaneColumns() + "<tbody>" + ciLaneRows(rows, report, null) + "</tbody></table></div>";
  }).join("");
}

function ciLaneRows(lanes, report, overviewGroup) {
  return lanes.map((lane) => {
    const open = !overviewGroup && ciOpenLanes.has(lane.id);
    const h48 = lane.last48h;
    const week = ciWeekParts(lane);
    const numbers = lane.latest
      ? '<td><span class="ci-none">\u2014</span></td><td><span class="ci-none">\u2014</span></td>'
      : lane.idle
      // An idle lane has nothing new to rate; say when it went quiet and how it last ended.
      ? '<td colspan="2" class="ci-idle">' + esc(ciIdleLabel(lane)) + "</td>"
      : "<td>" + (h48 && h48.evaluated
        ? '<b class="ci-pct">' + h48.passed + "/" + h48.evaluated + '</b> <span class="ci-none">passed</span>'
        : '<span class="ci-none">' + (h48 ? "\u2014" : "Coverage unavailable") + "</span>") + "</td><td>" + (week
        ? '<b class="ci-pct">' + esc(week.rate) + "</b>" + (week.change ? ' <span class="ci-change">' + esc(week.change) + "</span>" : "")
        : '<span class="ci-none">' + (lane.current === null ? "Coverage unavailable" : "No runs") + "</span>") + "</td>";
    const navigation = overviewGroup
      ? ' data-health-page="' + esc(overviewGroup.id) + '"' + (lane.latest ? "" : ' data-health-lane="' + esc(lane.id) + '"')
      : ' data-ci-lane="' + esc(lane.id) + '" aria-expanded="' + open + '"';
    return '<tr class="ci-lane-row ' + esc(lane.tone) + '"' + (overviewGroup ? "" : ' id="ci-lane-' + esc(lane.id) + '"') +
      '><td><div class="ci-lane-name">' + ciDot(lane.tone) +
      '<button type="button" class="ci-lane-toggle"' + navigation + ">" + esc(lane.label) + "</button>" +
      (overviewGroup || lane.critical || lane.group === "Other workflows" ? "" : '<span class="ci-critical">not critical</span>') +
      "</div>" + (overviewGroup ? (lane.overview ? "<small>" + esc(lane.overview.window) + ": " +
        esc(ciRateText(lane.overview)) + " passed</small>" : "") : ciLaneNote(lane) + ciLaneCredentialNote(lane, report)) + "</td>" + numbers + "<td>" +
      (lane.latest ? esc("Latest: " + lane.status) : ciRunsHtml(lane.runs)) + "</td></tr>" +
      (open ? ciLaneDetailRow(lane) : "");
  }).join("");
}

function toggleCiLane(button) {
  const id = button.dataset.ciLane;
  const row = button.closest("tr");
  const detail = row && row.nextElementSibling;
  if (ciOpenLanes.has(id)) {
    ciOpenLanes.delete(id);
    if (detail && detail.dataset.laneDetail === id) detail.remove();
    button.setAttribute("aria-expanded", "false");
    return;
  }
  const group = healthReportGroups().find((entry) => entry.id === healthPage);
  const lane = group && groupCi(group).lanes.find((entry) => entry.id === id);
  if (!lane || !row) return;
  ciOpenLanes.add(id);
  button.setAttribute("aria-expanded", "true");
  row.insertAdjacentHTML("afterend", ciLaneDetailRow(lane));
}

function healthSwitcher(groups, cis) {
  return '<nav class="ci-switcher' + (healthOrderSaving ? ' ordering' : '') + '" id="health-grid" aria-label="Health pages">' +
    '<button type="button" class="ci-chip' + (!healthPage ? " active" : "") +
    '" data-health-page=""' + (!healthPage ? ' aria-current="page"' : "") + ">Overview</button>" +
    groups.map((group, index) => '<span class="health-unit ci-repo-tab" data-health-group-id="' + esc(group.id) + '">' +
      (group.items.length ? '<button class="health-drag" type="button" draggable="' +
      (state?.loading ? "false" : "true") + '"' + (state?.loading ? " disabled" : "") + ' data-health-drag="' +
      esc(group.id) + '" aria-label="Reorder ' + esc(group.name) + ". Position " + (index + 1) + " of " + groups.length +
      '." aria-describedby="health-order-help" title="Drag to reorder. Arrow keys also move this group."></button>' : "") +
      '<button type="button" class="ci-chip' + (healthPage === group.id ? " active" : "") +
      '" data-health-page="' + esc(group.id) + '"' + (healthPage === group.id ? ' aria-current="page"' : "") + ">" +
      ciDot(cis[index].tone) + esc(group.name) + "</button></span>").join("") + "</nav>";
}

function healthBrokenHtml(groups, cis) {
  const bodies = groups.map((group, index) => {
    const ci = cis[index];
    const broken = ci.critical.filter((lane) => lane.latest ? lane.tone === "danger" : lane.overview?.broken)
      .map((lane) => ({ ...lane, tone: "danger" }));
    const rows = ciLaneGroups(broken, ci.repository || group.name).flatMap(({ rows }) => rows);
    return rows.length ? '<tbody><tr><th scope="rowgroup" colspan="4">' + esc(group.name) + "</th></tr>" +
      ciLaneRows(rows, ci.report, group) + "</tbody>" : "";
  }).join("");
  // A partial board cannot prove the absence of failures.
  const list = bodies
    ? '<div class="ci-table-wrap"><table class="ci-table" aria-label="Broken CI lanes">' + ciLaneColumns() + bodies + "</table></div>"
    : state.loading
      ? '<p class="ci-empty" role="status">Checking sources\u2026 broken lanes appear as each repository loads.</p>'
      : '<p class="ci-empty">' + ICONS.check + " No critical failures shown.</p>";
  return '<section class="ci-section"><h2>What\u2019s broken</h2><p class="ci-section-note">' +
    "Only red lanes. The rating uses each lane’s run cadence, or its latest result when there isn’t enough history.</p>" + list + "</section>";
}

// Notes that need attention go above the lane tables; routine details stay in the footer.
function ciAlertsHtml(repository) {
  const data = ciRepo(repository) || {};
  const r = data.report;
  const gen = data.generation || {};
  const last = gen.last;
  const notes = [];
  if (gen.running) {
    notes.push('<div class="ci-note" role="status">' +
      (gen.collecting ? "Refreshing GitHub data with CiHealth" : "Checking published CI snapshots") + "\u2026</div>");
  } else if (last && !last.ok) {
    notes.push('<div class="errbar" role="alert">' + esc(ciFailureMessage(last)) + " (" + esc(ciTime(last.finishedAt)) + ")" +
      (r ? " Previous report remains visible and may be out of date." : "") + "</div>");
  }
  const azureAccess = ciAzureAccessNote(r);
  if (azureAccess) {
    notes.push('<div class="ci-note" role="status">' + esc(azureAccess) + ". Azure rolling history is unavailable.</div>");
  }
  if (r?.collectionMessage) notes.push('<div class="ci-note" role="status">' + esc(r.collectionMessage) + "</div>");
  if (data.error) notes.push('<div class="errbar" role="alert">' + esc(data.error) + "</div>");
  if (ciReportError) notes.push('<div class="errbar" role="alert">' + esc(ciReportError) + "</div>");
  return notes.join("");
}

function ciFooterHtml(repository) {
  const data = ciRepo(repository) || {};
  const r = data.report;
  const gen = data.generation || {};
  const button = prefs?.healthRefresh === "manual" ? "" : '<button class="btn" id="ci-generate-btn" type="button" data-ci-repo="' + esc(repository) + '"' +
    (gen.running || ciGenerateStarting ? " disabled" : "") + ">" +
    ICONS.refresh + (gen.running ? "Checking\u2026" : "Check for updates") + "</button>";
  if (!r) {
    return '<div class="ci-head-row"><div class="ci-title"><h3>Rolling CI report</h3><p>' +
      (ciReport
        ? "No CI snapshots loaded yet. Use the toolbar Refresh button to check for published data."
        : "Loading CI snapshot status\u2026") +
      '</p></div><div class="page-actions">' + (ciReport ? button : "") + "</div></div>";
  }
  return '<div class="ci-head-row"><div class="ci-title"><h3>Rolling CI report</h3>' +
      "<p>" + [r.cutoff && "GitHub through " + esc(ciTime(r.cutoff)),
        r.azureCutoff && "Azure through " + esc(ciTime(r.azureCutoff))].filter(Boolean).join(" \u00b7 ") +
      " \u00b7 last checked " + esc(ciTime(r.renderedAt)) + "</p></div>" +
      '<div class="page-actions">' + button + "</div></div>";
}

function healthRepoPage(group, ci) {
  const repo = esc(ci.repository || "");
  const footer = '<section class="ci-section"><div class="ci-head" id="ci-head" data-ci-repo="' + repo + '">' +
    ciFooterHtml(ci.repository) + "</div></section>";
  const alerts = '<div class="ci-alerts" id="ci-alerts">' + ciAlertsHtml(ci.repository) + "</div>";
  // Before the first report there are no lane tables, so the Generate button leads the page.
  const top = ci.full ? alerts + (ci.report ? ciLaneTable(ci.lanes, ci.report) : footer) : "";
  // Latest source cards keep diagnostics and actions available alongside rolling history.
  const latestItems = group.items;
  const orderedLatest = ci.repository === "microsoft/aspire"
    ? [...latestItems].sort(compareCiLaneProviders) : latestItems;
  const latestRuns = latestItems.length
    ? '<section class="ci-section"><h3>Latest source runs</h3><div class="health-grid ci-latest">' +
      orderedLatest.map((item) => healthCard(item, 0, 1, {
        groupId: group.id,
        groupName: group.name,
        grouped: group.items.length > 1,
        showHandle: false,
      })).join("") + "</div></section>"
    : "";
  return '<div class="ci-page">' + top + latestRuns +
    (ci.full && ci.report ? footer : "") + "</div>";
}

// Opening from an overview row that names a lane opens only that lane's card and scrolls to it.
// Other open cards would reload above it after the scroll and push it out of view as they grow.
function openHealthPage(id, lane) {
  healthPage = id || null;
  if (lane) {
    ciOpenLanes.clear();
    ciOpenLanes.add(lane);
  }
  render();
  const toggle = lane ? document.querySelector('[data-ci-lane="' + lane + '"]') : null;
  const row = toggle && toggle.closest ? toggle.closest("tr") || toggle : toggle;
  if (row && row.scrollIntoView) {
    row.scrollIntoView({ block: "start" });
    return;
  }
  const viewport = document.querySelector(".viewport");
  if (viewport) viewport.scrollTop = 0;
}

function ciGenerationRunning() {
  const repos = (pendingCiReport || ciReport)?.repositories || {};
  return Object.values(repos).some((repo) => repo.generation && repo.generation.running);
}

function scheduleCiPoll() {
  if (ciPollTimer) { clearTimeout(ciPollTimer); ciPollTimer = null; }
  if (!ciReportVisible()) return;
  if (ciGenerationRunning()) {
    ciPollTimer = setTimeout(async () => {
      await loadCiReport();
      await refreshCiReports(true);
    }, 5000);
  } else if (prefs?.healthRefresh === "automatic") {
    ciPollTimer = setTimeout(async () => {
      await loadCiReport();
      await refreshCiReports(true);
    }, CI_REFRESH_MIN_AGE_MS);
  }
}

function updateCiAge() {
  for (const [id, compact] of [["ci-fresh", false], ["ci-age", true]]) {
    const element = document.getElementById(id);
    if (element) {
      const html = ciFreshnessHtml(compact);
      if (element.innerHTML !== html) element.innerHTML = html;
    }
  }
}

// While the snapshot revisions are unchanged, keep the expanded chart and disclosure intact.
function applyCiReport(data) {
  pendingCiReport = null;
  const before = ciAudits(ciReport);
  const failures = (value) => Object.entries(value?.repositories || {}).map(([name, repo]) =>
    name + "=" + (!repo.generation?.running && !repo.generation?.last?.ok ? repo.generation?.last?.code || "" : "")).join(" ");
  const failuresBefore = failures(ciReport);
  ciReport = data;
  ciReportError = null;
  if (!ciReportVisible()) return;
  const after = ciAudits(data);
  const head = document.getElementById("ci-head");
  const alerts = document.getElementById("ci-alerts");
  updateCiAge();
  if (head && before === after && failuresBefore === failures(data)) {
    const repository = head.getAttribute("data-ci-repo");
    head.innerHTML = ciFooterHtml(repository);
    if (alerts) alerts.innerHTML = ciAlertsHtml(repository);
    wireCiGenerate();
  } else {
    render();
  }
}

function receiveCiReport(data, explicit) {
  if (!Object.keys(data.repositories || {}).length) {
    explicitCiGenerations.clear();
    applyCiReport(data);
    return;
  }
  for (const [audit, repository] of explicitCiGenerations) {
    const generation = data.repositories?.[repository]?.generation;
    const collectionFinished = generation?.lastCollection?.audit === audit;
    const checked = generation?.last?.audit === audit;
    if (collectionFinished || checked) {
      explicit = true;
    }
    if (collectionFinished || generation?.audit !== audit && generation?.collectionAudit !== audit) {
      explicitCiGenerations.delete(audit);
    }
  }
  if (!explicit && ciReport && !autoApplyEnabled() && ciAudits(ciReport) !== ciAudits(data)) {
    pendingCiReport = data;
    updateRefreshControls();
    return;
  }
  applyCiReport(data);
}

function loadCiReport() {
  if (!ciReportVisible()) return;
  if (ciReportLoading) return ciReportLoading;
  const acknowledgment = ciGenerationAcknowledgment;
  ciReportLoading = (async () => {
    try {
      const data = await readJson(await fetch("api/ci-report"));
      if (acknowledgment === ciGenerationAcknowledgment) receiveCiReport(data, false);
    } catch (e) {
      if (acknowledgment !== ciGenerationAcknowledgment) return;
      ciReportError = String((e && e.message) || e);
      if (ciReportVisible()) render();
    }
  })().finally(() => {
    ciReportLoading = null;
    scheduleCiPoll();
  });
  return ciReportLoading;
}

async function generateCiReport(repository, toolbarRefresh = false, automatic = false) {
  if (!ciReportVisible()) return;
  if (ciGenerateStarting) {
    if (toolbarRefresh) queuedToolbarRepository = repository;
    return;
  }
  ciGenerateStarting = true;
  try {
    const data = await postJSON("api/ci-report/generate", { repository, toolbarRefresh, ...(automatic ? { automatic } : {}) });
    ciGenerateStarting = false;
    ciGenerationAcknowledgment++;
    const generation = data.repositories?.[repository]?.generation;
    if (!automatic && generation?.running && generation.audit) {
      explicitCiGenerations.set(generation.audit, repository);
    }
    receiveCiReport(data, !automatic);
  } catch (e) {
    ciGenerateStarting = false;
    ciReportError = String((e && e.message) || e);
    if (ciReportVisible()) render();
  } finally {
    scheduleCiPoll();
    const queued = queuedToolbarRepository;
    queuedToolbarRepository = null;
    if (queued && !toolbarRefresh) await generateCiReport(queued, true);
  }
}

// Ask the server to refresh full reports that are not already running or recent.
// The server uses the current account preferences to skip unwatched repositories.
async function refreshCiReports(automatic = false) {
  if (!ciReportVisible() || (automatic && prefs?.healthRefresh !== "automatic")) return;
  if (!automatic && pendingCiReport) applyCiReport(pendingCiReport);
  if (!ciReport || !automatic && !Object.keys(ciReport.repositories || {}).length) await loadCiReport();
  let started = false;
  for (const [repository, data] of Object.entries((pendingCiReport || ciReport)?.repositories || {})) {
    if (automatic && (repository !== "microsoft/aspire" || prefs?.healthRefresh !== "automatic")) continue;
    const gen = data.generation || {};
    if (automatic && (gen.checking ?? gen.running)) continue;
    const finished = gen.last && (gen.last.ok || automatic) ? gen.last.finishedAt
      : gen.last ? null : data.report?.renderedAt;
    if (automatic && finished && Date.now() - new Date(finished).getTime() < CI_REFRESH_MIN_AGE_MS) continue;
    await generateCiReport(repository, !automatic, automatic);
    started = true;
  }
  if (!started) scheduleCiPoll();
}

function wireCiGenerate() {
  const gen = document.getElementById("ci-generate-btn");
  if (gen) gen.addEventListener("click", () => generateCiReport(gen.getAttribute("data-ci-repo")));
}

function wireCiHealth() {
  wireCiGenerate();
  document.querySelectorAll("[data-health-page]").forEach((button) =>
    button.addEventListener("click", () => openHealthPage(button.dataset.healthPage, button.dataset.healthLane)));
  // The whole row toggles its lane; the button inside keeps keyboard access, and its
  // click bubbles here. A drag that selects text is not a click on the row.
  document.querySelectorAll(".ci-lane-row").forEach((row) => row.addEventListener("click", (event) => {
    if (event.target && event.target.closest && event.target.closest("a")) return;
    const selection = window.getSelection && window.getSelection();
    if (selection && !selection.isCollapsed && row.contains(selection.anchorNode)) return;
    const button = row.querySelector("[data-ci-lane]");
    if (button) toggleCiLane(button);
  }));
}

function queueView() {
  if (state.mode === "health") return healthView();
  const active = state.activeAccounts || [];
  const anyEnt = active.some((a) => a.enterprise);
  const whoLabel = active.length > 1
    ? esc(state.viewer) + ' <span class="who-more">+' + (active.length - 1) + " more</span>"
    : esc(state.viewer);
  const who = active.length
    ? avatarStack(active, 44) + '<span class="who-name">' + whoLabel + "</span>" +
        (anyEnt ? '<span class="ent-badge" title="GitHub Enterprise account active">' + ICONS.building + "Enterprise</span>" : "")
    : '<span class="who-name">' + esc(state.viewer) + "</span>";
  const isReviewBoard = state.mode === "review" && state.attention;
  const lanesHtml = isReviewBoard
    ? reviewBoardHtml()
    : (state.lanes.length
        ? state.lanes.map(laneHtml).join("")
        : state.loading
          ? '<div class="state" role="status"><h2>Checking watched repositories\u2026</h2><p>Results appear as sources finish.</p></div>'
          : '<div class="state"><div class="ico">' + ICONS.check + "</div><h2>All clear</h2><p>No items in " + esc(state.mode) + " mode for your watched repositories.</p></div>");
  const draftsHidden = !state.showDrafts && state.counts && state.counts.drafts
    ? ' <span class="meta-draft">\u00b7 ' + state.counts.drafts + " draft" + (state.counts.drafts === 1 ? "" : "s") + " hidden</span>"
    : "";
  return '<div class="subbar">' +
      '<span class="who">' + who + "</span>" +
      '<span class="meta">' + state.counts.prs + " open PRs across " + state.repos.length + " repos, updated " + timeAgo(state.fetchedAt) + draftsHidden +
        (state.loading ? " \u00b7 checking more repositories\u2026" : "") + "</span>" +
      statsHtml() +
    "</div>" +
    (state.errors && state.errors.length ? '<div class="errbar">' + esc(state.errors.join(" \u00b7 ")) + "</div>" : "") +
    '<div class="lanes">' + lanesHtml + "</div>";
}

function statsHtml() {
  const c = state.counts;
  // In review mode the header mirrors the attention board so the numbers agree.
  if (state.mode === "review" && state.attention) {
    const att = state.attention;
    const bucket = (label) => {
      const b = (att.buckets || []).find((x) => x.label === label);
      return b ? b.items.length : 0;
    };
    return '<div class="stats">' +
      '<span class="stat"><span class="dot bg-danger"></span><b>' + att.focusTotal + "</b> in PR queue</span>" +
      '<span class="stat"><span class="dot bg-success"></span><b>' + bucket("Ready to merge") + "</b> ready</span>" +
      '<span class="stat"><span class="dot bg-warning"></span><b>' + bucket("CI failing") + "</b> CI failing</span>" +
      '<span class="stat"><span class="dot bg-accent"></span><b>' + (att.community ? att.community.length : 0) + "</b> community</span>" +
    "</div>";
  }
  return '<div class="stats">' +
    '<span class="stat"><span class="dot bg-danger"></span><b>' + c.needsReview + "</b> needs review</span>" +
    '<span class="stat"><span class="dot bg-success"></span><b>' + c.readyToMerge + "</b> ready</span>" +
    '<span class="stat"><span class="dot bg-warning"></span><b>' + c.ciFailing + "</b> CI failing</span>" +
  "</div>";
}

function toggle(id, title, desc, checked) {
  return '<div class="toggle-row"><span><span class="tl" id="' + id + '-label">' + esc(title) + "</span>" +
    (desc ? '<span class="td">' + esc(desc) + "</span>" : "") + "</span>" +
    '<label class="switch"><input type="checkbox" id="' + id + '" aria-labelledby="' + id + '-label" ' + (checked ? "checked" : "") + ' /><span class="slider"></span></label></div>';
}

function filtersView() {
  const mode = state.mode;
  const modeName = { review: "Review", issues: "Issues", ship: "Ship", health: "Health" }[mode] || "Review";
  const cur = (m) => (mode === m ? " current" : "");
  const drafts = state.counts && state.counts.drafts;
  const draftLine = state.showDrafts
    ? "Draft PRs are <b>shown</b> right now."
    : "Draft PRs are <b>hidden</b> right now" + (drafts ? " (" + drafts + " hidden)" : "") + ".";
  return '<div class="page">' +
    '<div class="page-head"><h2>What\u2019s filtered</h2><p>This queue is curated, not a raw list. Here is exactly what each mode surfaces, holds back, or routes elsewhere, so a missing PR or issue is never a mystery. You are viewing <b>' + esc(modeName) + '</b> mode.</p></div>' +

    '<div class="section' + cur("review") + '"><h3>' + ICONS.eye + " Review</h3>" +
      '<div class="policy">' +
        '<div class="policy-row">' + ICONS.merge + "<span>A PR reaches the <b>shared review queue</b> only once <b>checks are green</b> and <b>all feedback is resolved</b>. Unfinished work stays in the author\u2019s <b>Your PRs</b> lane.</span></div>" +
        '<div class="policy-row">' + ICONS.pr + "<span><b>Drafts, merge conflicts, and needs-author-action</b> PRs are routed out of the shared lists, so reviewers only see PRs that are genuinely ready.</span></div>" +
        '<div class="policy-row">' + ICONS.xcircle + "<span><b>CI-failing</b> PRs are held out of PR queue. A failure driven only by informational <b>aspire-1p checks</b> (proof of presence) is not counted as red.</span></div>" +
        '<div class="policy-row">' + ICONS.usersSm + "<span>PRs you authored <b>as yourself or via Copilot</b> both count as yours, so delegated work still lands in your lanes and developer totals.</span></div>" +
      "</div>" +
    "</div>" +

    '<div class="section' + cur("issues") + '"><h3>' + ICONS.tag + " Issues</h3>" +
      '<div class="policy">' +
        '<div class="policy-row">' + ICONS.alertSm + "<span><b>Focus buckets</b> surface the issues that matter first: regressions, CTI team items ([aspiree2e]), afscrome finds, and your own issues.</span></div>" +
        '<div class="policy-row">' + ICONS.dot2 + "<span>Everything else lands in <b>Needs triage</b> (unlabeled and unassigned) or <b>Recently active</b>, so no open issue silently drops off.</span></div>" +
      "</div>" +
    "</div>" +

    '<div class="section' + cur("ship") + '"><h3>' + ICONS.merge + " Ship</h3>" +
      '<div class="policy">' +
        '<div class="policy-row">' + ICONS.clock + "<span>Groups open work for the active milestone (<b>" + esc(prefs.release || state.release || "\u2014") + "</b>) so the release view stays focused on what is landing now.</span></div>" +
      "</div>" +
    "</div>" +

    '<div class="section' + cur("health") + '"><h3>' + ICONS.pulse + " Health</h3>" +
      '<div class="policy">' +
        '<div class="policy-row">' + ICONS.pulse + "<span>Checks the <b>default branch</b> of each watched GitHub repository and every Azure DevOps pipeline explicitly configured in Settings.</span></div>" +
        '<div class="policy-row">' + ICONS.alertSm + "<span>Likely causes appear only when provider evidence supports them. Repository inactivity by itself does <b>not</b> make a source unhealthy.</span></div>" +
      "</div>" +
    "</div>" +

    '<div class="section"><h3>Drafts</h3>' +
      '<p class="hint">' + draftLine + " Drafts are prototypes and experiments, not review work. Change this in Settings.</p>" +
      '<div class="row-actions"><button class="btn ghost" id="filters-to-settings">Open settings</button></div>' +
    "</div>" +
  "</div>";
}

function pipelineEditorHtml() {
  const pipelines = Array.isArray(prefs.azurePipelines) ? prefs.azurePipelines : [];
  const rows = pipelines.length
    ? pipelines.map((pipeline) => {
        const name = pipeline.name || (pipeline.definitionId ? "Pipeline " + pipeline.definitionId : "Azure DevOps pipeline");
        const branch = String(pipeline.branch || "refs/heads/main").replace(/^refs\/heads\//, "");
        return '<li class="pipeline-row"><div class="pipeline-main"><span class="pipeline-name">' + esc(name) +
          '</span><span class="pipeline-meta">' + esc(branch + " \u00b7 " + pipeline.url) +
          '</span></div><button class="repo-ico danger pipeline-remove" type="button" data-pipeline-id="' +
          esc(pipeline.id) + '" title="Remove pipeline" aria-label="Remove ' + esc(name) + '">' + ICONS.trash + "</button></li>";
      }).join("")
    : '<li class="repo-empty">No additional Azure DevOps pipelines configured.</li>';
  return '<div class="section" id="pipeline-settings"><h3>' + ICONS.pulse + " Azure DevOps pipelines</h3>" +
    '<p class="hint">A matching Azure Repo delivery pipeline is auto-discovered from your <b>az</b> CLI default project. Paste a pipeline or build URL to monitor additional definitions. Existing <b>az</b> or <b>AZURE_DEVOPS_EXT_PAT</b> authentication is reused; credentials are never stored.</p>' +
    '<div class="pipeline-add"><input id="pipeline-url-input" type="text" value="' + esc(pipelineUrlDraft) +
    '" placeholder="https://dev.azure.com/org/project/_build?definitionId=123" aria-label="Azure DevOps pipeline URL" />' +
    '<input id="pipeline-branch-input" class="pipeline-branch" type="text" value="' + esc(pipelineBranchDraft) +
    '" placeholder="Branch (default: main)" aria-label="Pipeline branch override" />' +
    '<button class="repo-add-btn" id="pipeline-add-btn" type="button" title="Add pipeline" aria-label="Add pipeline"' +
    (pipelineSaving ? ' disabled aria-busy="true"' : "") + ">" + (pipelineSaving ? ICONS.refresh : ICONS.plus) +
    '</button></div><div class="pipeline-err" role="alert">' + esc(pipelineError) +
    '</div><ul class="pipeline-list">' + rows + "</ul></div>";
}

function settingsView() {
  const n = prefs.notifications;
  return '<div class="page">' +
    '<div class="page-head"><h2>Settings</h2><p>Tune the shared review queue, delivery health, the ship milestone, and when the canvas speaks up. Watched repositories are configured per account in the Accounts tab.</p></div>' +
    '<div class="section"><h3>Review queue</h3>' +
      '<p class="hint">The shared <b>PR queue</b> is team-managed, not individually sorted. Eligible PRs labeled <b>review-urgent</b>, <b>urgent-review</b>, or <b>fixes-ci</b> come first (equal priority, case-insensitive); each group keeps first-readiness order, oldest first. Only the first <b>10</b> are shown as cards, even when more than 10 are urgent. Removing the label restores first-readiness order. Later in queue starts collapsed and lets you look up the remaining positions; prioritize the first 10 for review.</p>' +
      '<div class="policy">' +
        '<div class="policy-row">' + ICONS.eye + '<span>A PR only enters the shared queue once <b>checks are green</b> and <b>all review feedback is resolved</b>. Unfinished work stays in the author\u2019s <b>Your PRs</b> lane.</span></div>' +
        '<div class="policy-row">' + ICONS.pr + '<span>Draft PRs are hidden by default. They are prototypes and experiments, not review work.</span></div>' +
      "</div>" +
      toggle("s-drafts", "Show draft PRs", "Include drafts in lanes and counts", !!prefs.showDrafts) +
    "</div>" +
    '<div class="section"><h3>Agentic actions</h3>' +
      toggle("s-detached", "Create detached sessions", "Apply to all actions that open a new session", prefs.detachedSessions === true) +
      '<p class="hint">Off by default: new sessions are children of this canvas session. When enabled, sessions appear at the sidebar top level and do not report back here. PRs are checked out using gh instead of the dedicated PR opener, so automatic PR/issue association is not guaranteed. Actions that run here are unchanged. This preference is saved on this machine across canvas sessions.</p>' +
    "</div>" +
    '<div class="section"><h3>Ship milestone</h3>' +
      '<p class="hint">Used by Ship mode to group work for the active release.</p>' +
      '<div class="field"><input type="text" id="release-input" value="' + esc(prefs.release || "") + '" placeholder="13.5" /></div></div>' +
    '<div class="section"><h3>Health</h3>' +
      '<div class="field"><label for="s-health-refresh">Refresh Health</label><select id="s-health-refresh">' +
      [["automatic", "Automatic"], ["manual", "Manual refresh only"], ["off", "Off"]].map(([value, label]) =>
        '<option value="' + value + '"' + ((prefs.healthRefresh || "automatic") === value ? " selected" : "") + '>' +
        label + "</option>").join("") +
      '</select></div><p class="hint">Manual shows cached data until you use the toolbar Refresh button. Off skips all Health checks.</p></div>' +
    (prefs.healthRefresh === "off" ? "" : pipelineEditorHtml()) +
    '<div class="section" id="notif-settings"><h3>Notifications</h3>' +
      '<p class="hint">Live in-session alerts surface in the bell. Choose what counts.</p>' +
      toggle("n-review", "Review requested", "Someone asked you to review a PR", n.reviewRequested) +
      toggle("n-ready", "Your PR is ready to merge", "Approved with passing checks", n.readyToMerge) +
      toggle("n-changes", "Changes requested on your PR", "A reviewer wants edits", n.changesRequested) +
      toggle("n-ci", "CI failing on your PR", "A required check is red", n.ciFailing) +
    "</div>" +
    '<div class="row-actions">' +
      '<button class="btn ghost" id="cancel-settings">Cancel <kbd>Esc</kbd></button>' +
      '<button class="btn" id="save-settings">Save changes <kbd>\u21B5</kbd></button></div>' +
  "</div>";
}

function srcRow(s) {
  const t = (ACCT_STATUS[s.status] || ACCT_STATUS.failed);
  const meta = [];
  if (s.status !== "failed") meta.push("<span>" + s.accessible + "/" + s.total + " repos</span>");
  if (s.scopes && s.scopes.includes("read:org")) meta.push('<span class="scopes">read:org</span>');
  if (s.reason) meta.push("<span>" + esc(s.reason) + "</span>");
  return '<div class="src-row">' +
    '<span class="dot bg-' + t.tone + '"></span>' +
    '<span class="sname">' + esc(srcLabel(s.source)) +
      (s.enterprise ? '<span class="schip ent">' + esc(s.host || "Enterprise") + "</span>" : "") +
      (s.chosen ? '<span class="schip">IN USE</span>' : "") + "</span>" +
    '<span class="smeta"><span class="t-' + t.tone + '">' + esc(t.label) + "</span>" + meta.join("") + "</span>" +
  "</div>";
}

function repoEditorHtml(a) {
  const id = a.id;
  const count = (draftReposByAcct[id] || a.repos || []).length;
  return '<div class="acct-repos">' +
    '<div class="acct-repos-head"><span>Watched repositories</span><span class="rcount" data-rcount="' + esc(id) + '">' + count + "</span></div>" +
    '<p class="acct-repos-hint">Add a repo as <code>owner/repo</code>, then press Enter or the plus. Changes save to this account immediately.</p>' +
    '<div class="repo-add">' +
      '<input class="repo-add-input" data-addinput="' + esc(id) + '" type="text" spellcheck="false" autocomplete="off" autocapitalize="off" placeholder="owner/repo" />' +
      '<button class="repo-add-btn" data-add="' + esc(id) + '" title="Add repository" aria-label="Add repository">' + ICONS.plus + "</button>" +
    "</div>" +
    '<div class="repo-err" data-err="' + esc(id) + '"></div>' +
    '<ul class="repo-list" data-list="' + esc(id) + '">' + repoRowsHtml(id) + "</ul>" +
  "</div>";
}

function accountCard(a, asPicker) {
  const tone = acctTone(a);
  const st = (ACCT_STATUS[a.status] || ACCT_STATUS.failed);
  const usable = a.status !== "failed";
  // Seed this account's repo draft from the server copy unless mid-edit.
  if (editingByAcct[a.id] == null || editingByAcct[a.id] < 0) draftReposByAcct[a.id] = (a.repos || []).slice();
  if (editingByAcct[a.id] == null) editingByAcct[a.id] = -1;
  const open = expanded.has(a.id) || asPicker;
  const kinds = a.sourceKinds || [...new Set((a.sources || []).map((s) => s.source))];
  const badgeHtml = kinds.map((k) => '<span class="src-badge">' + esc(srcLabel(k)) + "</span>").join("");
  const multi = (a.sources || []).length > 1;
  const entBadge = a.enterprise
    ? '<span class="ent-badge" title="' + esc(a.host || "GitHub Enterprise") + '">' + ICONS.building + "Enterprise</span>"
    : "";
  const meta = [];
  if (usable) meta.push("<span>" + a.accessible + "/" + a.total + " repos</span>");
  if (a.hasReadOrg) meta.push('<span class="scopes">read:org</span>');
  if (a.reason) meta.push("<span>" + esc(a.reason) + "</span>");
  const detail = (a.sources || []).map(srcRow).join("");
  const sw = '<label class="switch" title="' + (a.active ? "Active \u00b7 click to disable" : "Enable this account") + '">' +
    '<input type="checkbox" data-active="' + esc(a.id) + '"' + (a.active ? " checked" : "") + (usable ? "" : " disabled") +
    ' aria-label="Toggle ' + esc(a.login) + '" /><span class="slider"></span></label>';
  return '<div class="acct-card ' + (a.active ? "active " : "") + (open ? "open" : "") + '" data-card="' + esc(a.id) + '">' +
    '<div class="acct-head">' +
      '<button class="acct-main" data-expand="' + esc(a.id) + '">' +
        acctAvatar(a, 72) +
        '<span class="acct-id">' +
          '<span class="acct-name">' + esc(a.login) + entBadge + badgeHtml +
            (multi ? '<span class="count">found in ' + (a.sources || []).length + " places</span>" : "") + "</span>" +
          '<span class="acct-meta"><span class="acct-status"><span class="dot bg-' + tone + '"></span><span class="t-' + tone + '">' + esc(st.label) + "</span></span>" + meta.join("") + "</span>" +
        "</span>" +
      "</button>" +
      '<div class="acct-right">' + sw +
        '<button class="caret" data-expand="' + esc(a.id) + '" title="Configure" aria-label="Configure account">' + ICONS.chev + "</button>" +
      "</div>" +
    "</div>" +
    '<div class="acct-detail"><div class="inner">' +
      repoEditorHtml(a) +
      (detail ? '<div class="src-list">' + detail + "</div>" : "") +
    "</div></div>" +
  "</div>";
}

function accountsView() {
  const accts = (state && state.accounts) || [];
  const activeCount = accts.filter((a) => a.active).length;
  const rows = accts.length
    ? '<div class="acct-list">' + accts.map((a) => accountCard(a, false)).join("") + "</div>"
    : state.githubDiscoveryError
      ? '<p class="acct-intro">' + esc(state.githubDiscoveryError) + "</p>"
      : '<p class="acct-intro">No GitHub credentials detected. Run <code>gh auth login</code> and rescan.</p>';
  return '<div class="page">' +
    '<div class="page-head" style="display:flex;align-items:flex-end;gap:10px">' +
      '<div><h2>GitHub accounts</h2><p>Enable any number of accounts. Their results interleave across all tabs, and each account watches its own repositories.</p></div>' +
      '<div class="page-actions"><button class="rescan-btn ' + (rescanning ? "spin" : "") + '" id="rescan-btn">' + ICONS.refresh + "Rescan</button></div>" +
    "</div>" +
    (accts.length ? '<p class="acct-intro">' + activeCount + " of " + accts.length + " account" + (accts.length === 1 ? "" : "s") + " active.</p>" : "") +
    rows +
  "</div>";
}

function notificationsView() {
  const items = state.notifications || [];
  const dismissed = state.dismissedCount || 0;
  let body;
  if (!items.length) {
    body = '<div class="state"><div class="ico">' + ICONS.bellBig + "</div><h2>You're all caught up</h2>" +
      "<p>Nothing needs your attention right now. Adjust what counts as a notification in Settings.</p>" +
      '<div class="state-cta"><button class="btn ghost" id="to-settings">Open settings</button>' +
      (dismissed ? '<button class="btn ghost" id="restore-notifs">Restore ' + dismissed + " dismissed</button>" : "") + "</div></div>";
  } else {
    body = '<div class="notif-list">' + items.map((n) =>
      '<div class="notif-card" data-id="' + esc(n.id) + '">' +
        '<span class="ndot bg-' + (n.tone || "muted") + '"></span>' +
        '<a class="nbody" href="' + esc(n.url) + '" target="_blank" rel="noreferrer">' +
          '<span class="ntitle">' + esc(n.title) + "</span>" +
          '<span class="ndetail">' + esc(n.detail) + ' \u00b7 <span class="repo">' + esc(shortRepo(n.repository)) + " #" + n.number + "</span></span>" +
        "</a>" +
        '<button class="dismiss" data-dismiss="' + esc(n.id) + '" title="Dismiss" aria-label="Dismiss">' + ICONS.x + "</button>" +
      "</div>"
    ).join("") + "</div>";
  }
  return '<div class="page">' +
    '<div class="page-head" style="display:flex;align-items:flex-end;gap:10px">' +
      '<div><h2>Notifications</h2><p>' + (items.length ? items.length + " active" : "Up to date") +
        (dismissed ? ", " + dismissed + " dismissed" : "") + ".</p></div>" +
      '<div class="page-actions">' +
        (items.length ? '<button class="rescan-btn" id="dismiss-all">Clear all</button>' : "") +
        (dismissed && items.length ? '<button class="rescan-btn" id="restore-notifs2">Restore</button>' : "") +
      "</div>" +
    "</div>" + body +
    '<div class="notif-foot"><button class="linklike" id="notif-config" type="button">' + ICONS.gear + ' Configure which notifications count</button></div>' +
  "</div>";
}

function authPicker() {
  const accts = state.accounts || [];
  const picker = accts.length
    ? '<div class="acct-list" style="text-align:left;margin-top:18px">' + accts.map((a) => accountCard(a, true)).join("") + "</div>"
    : state.githubDiscoveryError
      ? '<button class="rescan-btn" id="rescan-btn" type="button">' + ICONS.refresh + "Rescan</button>"
      : '<span class="cmd">gh auth login</span>';
  return '<div class="page" style="max-width:560px">' +
    '<div class="state" style="padding-top:32px"><div class="ico">' + ICONS.users + "</div>" +
    "<h2>" + (state.githubDiscoveryError ? "GitHub credentials unavailable" : "Enable a GitHub account") + "</h2><p>" + esc(state.message) + "</p></div>" +
    picker +
  "</div>";
}

/* ---- render ---- */

function loadErrorBannerHtml(showError) {
  const message = showError && loadError ? loadError : "";
  return '<div class="errbar loaderr" id="load-errbar" role="alert"' + (message ? "" : " hidden") +
    '><span id="load-errbar-message">' + esc(message) + '</span>' +
    '<button class="errbar-x" id="load-errbar-dismiss" type="button" title="Dismiss" aria-label="Dismiss">' + ICONS.x + "</button></div>";
}

function updateLoadErrorBanner() {
  document.getElementById("load-errbar-message").textContent = loadError || "";
  document.getElementById("load-errbar").hidden = !loadError;
}

function wireLoadErrorBanner() {
  document.getElementById("load-errbar-dismiss").addEventListener("click", function () {
    loadError = null;
    updateLoadErrorBanner();
  });
}

function updateCiReportVisibility() {
  const reportVisible = ciReportVisible();
  const mode = prefs?.healthRefresh;
  if (reportVisible === ciReportWasVisible && mode === previousCiRefreshMode) return;
  ciReportWasVisible = reportVisible;
  previousCiRefreshMode = mode;
  if (ciPollTimer) {
    clearTimeout(ciPollTimer);
    ciPollTimer = null;
  }
  if (ciAgeTimer !== null) {
    clearInterval(ciAgeTimer);
    ciAgeTimer = null;
  }
  if (reportVisible) {
    ciAgeTimer = setInterval(updateCiAge, 1000);
    ciPollTimer = setTimeout(async function openCiReport() {
      await loadCiReport();
      if (prefs?.healthRefresh === "automatic" && !ciGenerationRunning()) await refreshCiReports(true);
    }, 0);
  }
}

function render(forward) {
  updateCiReportVisibility();
  hideAgentActionTooltip();
  // Drop any split-button menu we portaled to <body> before rebuilding the subtree, so an
  // open menu never survives a re-render as a detached orphan carrying stale click handlers.
  document.querySelectorAll("body > .cb-menu").forEach((m) => m.remove());
  if (!state && !(view === "settings" && prefs)) {
    const settings = view === "settings";
    const errorMessage = settings ? settingsPrefsError : loadError;
    const loading = settings
      ? '<div class="state" role="status"><h2>Loading settings</h2></div>'
      : '<div class="state" role="status"><h2>Loading ' +
        esc(({ review: "Review", issues: "Issues", ship: "Ship", health: "Health" })[requestedMode || "review"]) +
        '</h2><p>Checking watched repositories. You can switch tabs while this loads.</p></div>';
    const error = '<div class="state"><div class="ico">' + ICONS.alert + '</div><h2>Could not load</h2><p>' + esc(errorMessage) +
      '</p><div class="state-cta"><button class="btn" id="retry-btn">Try again</button></div></div>';
    app.innerHTML = topbarHtml() + loadErrorBannerHtml(false) + (errorMessage ? error : loading);
    wire();
    wireLoadErrorBanner();
    const rt = document.getElementById("retry-btn");
    if (rt) rt.addEventListener("click", settings ? () => { loadSettingsPrefs(); render(); } : load);
    updateRefreshControls();
    return;
  }
  app.removeAttribute("aria-busy");

  let inner;
  if (view === "settings") inner = settingsView();
  else if (view === "queue" && requestedMode && requestedMode !== state.mode) {
    const label = { review: "Review", issues: "Issues", ship: "Ship", health: "Health" }[requestedMode];
    inner = '<div class="state" role="status"><h2>Loading ' + esc(label) +
      '</h2><p>Checking watched repositories. You can switch tabs or open Settings while this loads.</p></div>';
  }
  else if (!state.authenticated && view === "queue" && state.mode !== "health") inner = authPicker();
  else if (view === "filters") inner = filtersView();
  else if (view === "accounts") inner = accountsView();
  else if (view === "notifications") inner = notificationsView();
  else inner = queueView();

  const dir = forward === false ? "back" : forward === true ? "forward" : "";
  // A refresh/rescan that fails after the dashboard already loaded sets loadError
  // but keeps the last-good state. Surface it as a dismissible banner instead of
  // discarding the loaded UI (the full-screen "Could not load" state above only
  // applies to the very first load, when there is no state to preserve).
  const banner = loadErrorBannerHtml(true);
  const motionClass = healthOrderSaving ? " no-motion" : "";
  app.innerHTML = topbarHtml() + banner + '<div class="viewport"><div class="view ' + dir + motionClass + '">' + inner + "</div></div>";
  wireLoadErrorBanner();
  wire();
  updateRefreshControls();
  applyLayout();
}

/* ---- masonry: fill the left column first, top-to-bottom ----
   CSS multi-column balances column heights, which puts a single tall card on
   the left and the rest on the right. For a prioritized queue we want the
   opposite: read straight down the first column, then the next. We rebuild each
   .grid into real flex columns and distribute cards in queue order, only
   reflowing when the responsive column count actually changes. */
var __gridRO = null;

function ensureGridObserver() {
  if (__gridRO || typeof ResizeObserver === "undefined") return;
  __gridRO = new ResizeObserver(function (entries) {
    for (var i = 0; i < entries.length; i++) layoutGrid(entries[i].target);
  });
}

function layoutGrids() {
  ensureGridObserver();
  if (__gridRO) __gridRO.disconnect();
  var grids = document.querySelectorAll(".grid");
  // Read every width before rearranging cards to avoid a forced layout after each grid.
  var widths = Array.from(grids, (grid) => grid.clientWidth);
  for (var i = 0; i < grids.length; i++) {
    layoutGrid(grids[i], widths[i]);
    if (__gridRO) __gridRO.observe(grids[i]);
  }
}

function layoutGrid(grid, width) {
  var cards = grid.__cards;
  if (!cards) {
    cards = [];
    var kids = grid.children;
    for (var i = 0; i < kids.length; i++) {
      if (kids[i].classList && kids[i].classList.contains("card")) cards.push(kids[i]);
    }
    if (!cards.length) return; // skeletons or non-card grids: leave alone
    grid.__cards = cards;
  }
  var w = width === undefined ? grid.clientWidth : width;
  if (!w) return; // not visible yet; the observer fires again when it is
  var COLW = 280, GAP = 12;
  // Row mode must also bypass masonry's DOM redistribution, not just its CSS columns.
  var cols = prefs?.layout === "rows" ? 1 : Math.max(1, Math.floor((w + GAP) / (COLW + GAP)));
  if (cols > cards.length) cols = cards.length || 1;
  if (grid.__cols === cols) return; // responsive column count unchanged
  grid.__cols = cols;

  while (grid.firstChild) grid.removeChild(grid.firstChild);
  if (cols <= 1) {
    grid.classList.remove("mcol");
    for (var j = 0; j < cards.length; j++) grid.appendChild(cards[j]);
    return;
  }
  grid.classList.add("mcol");
  var n = cards.length, base = Math.floor(n / cols), extra = n % cols, idx = 0;
  for (var c = 0; c < cols; c++) {
    var col = document.createElement("div");
    col.className = "mcol-col";
    var cnt = base + (c < extra ? 1 : 0);
    for (var k = 0; k < cnt; k++) col.appendChild(cards[idx++]);
    grid.appendChild(col);
  }
}

/* ---- watched-repository editor ---- */

var REPO_RE = /^[A-Za-z0-9][A-Za-z0-9_.-]*\/[A-Za-z0-9][A-Za-z0-9_.-]*$/;

function normRepo(v) {
  return String(v || "").trim()
    .replace(/^https?:\/\/github\.com\//i, "")
    .replace(/\.git$/i, "")
    .replace(/\/+$/, "");
}

function repoErr(id, msg) {
  var el = document.querySelector('.repo-err[data-err="' + cssEsc(id) + '"]');
  if (!el) return;
  if (!msg) { el.textContent = ""; el.classList.remove("show"); return; }
  el.textContent = msg; el.classList.add("show");
}

function shake(el) {
  if (!el) return;
  el.classList.remove("shake");
  void el.offsetWidth;
  el.classList.add("shake");
}

function repoRowsHtml(id) {
  var repos = draftReposByAcct[id] || [];
  var editing = editingByAcct[id];
  if (!repos.length) {
    return '<li class="repo-empty">No repositories yet. Add one above to start watching it.</li>';
  }
  return repos.map(function (r, i) {
    if (i === editing) {
      return '<li class="repo-row editing" data-acct="' + esc(id) + '" data-i="' + i + '">' +
        '<input class="repo-edit-input" data-editinput="' + esc(id) + '" type="text" spellcheck="false" autocomplete="off" value="' + esc(r) + '" />' +
        '<span class="repo-acts">' +
          '<button class="repo-ico ok" data-save-edit="' + i + '" data-acct="' + esc(id) + '" title="Save" aria-label="Save">' + ICONS.check + "</button>" +
          '<button class="repo-ico" data-cancel-edit="' + i + '" data-acct="' + esc(id) + '" title="Cancel" aria-label="Cancel">' + ICONS.x + "</button>" +
        "</span></li>";
    }
    return '<li class="repo-row" data-acct="' + esc(id) + '" data-i="' + i + '">' +
      '<span class="repo-name">' + esc(r) + "</span>" +
      '<span class="repo-acts">' +
        '<button class="repo-ico" data-edit="' + i + '" data-acct="' + esc(id) + '" title="Edit" aria-label="Edit">' + ICONS.pencil + "</button>" +
        '<button class="repo-ico danger" data-del="' + i + '" data-acct="' + esc(id) + '" title="Remove" aria-label="Remove">' + ICONS.trash + "</button>" +
      "</span></li>";
  }).join("");
}

function updateRepoCount(id) {
  var c = document.querySelector('.rcount[data-rcount="' + cssEsc(id) + '"]');
  if (c) c.textContent = (draftReposByAcct[id] || []).length;
}

function accountRepos(id) {
  const accts = (state && state.accounts) || [];
  const a = accts.find(function (acct) { return acct.id === id; });
  return (a && a.repos) || [];
}

function renderRepoList(id, flagLast) {
  var ul = document.querySelector('.repo-list[data-list="' + cssEsc(id) + '"]');
  if (!ul) return;
  ul.innerHTML = repoRowsHtml(id);
  updateRepoCount(id);
  if (flagLast) {
    var rows = ul.querySelectorAll(".repo-row");
    var last = rows[rows.length - 1];
    if (last) { last.classList.add("added"); last.addEventListener("animationend", function () { last.classList.remove("added"); }, { once: true }); }
  }
  wireRepoRows(id);
}

function addRepoFromInput(id) {
  var inp = document.querySelector('.repo-add-input[data-addinput="' + cssEsc(id) + '"]');
  if (!inp) return;
  var v = normRepo(inp.value);
  if (!v) { return; }
  if (!REPO_RE.test(v)) { repoErr(id, "Use the owner/repo format, like microsoft/aspire."); shake(inp); return; }
  var list = draftReposByAcct[id] || (draftReposByAcct[id] = []);
  if (list.some(function (r) { return r.toLowerCase() === v.toLowerCase(); })) {
    repoErr(id, v + " is already in the list."); shake(inp); return;
  }
  var before = list.slice();
  list.push(v);
  inp.value = "";
  repoErr(id, "");
  renderRepoList(id, true);
  persistAccountRepos(id, before);
  inp.focus();
}

function commitEdit(id, i) {
  var inp = document.querySelector('.repo-edit-input[data-editinput="' + cssEsc(id) + '"]');
  if (!inp) return;
  var v = normRepo(inp.value);
  var list = draftReposByAcct[id] || [];
  if (!REPO_RE.test(v)) { repoErr(id, "Use the owner/repo format, like microsoft/aspire."); shake(inp); return; }
  if (list.some(function (r, j) { return j !== i && r.toLowerCase() === v.toLowerCase(); })) {
    repoErr(id, v + " is already in the list."); shake(inp); return;
  }
  var before = list.slice();
  list[i] = v; editingByAcct[id] = -1; repoErr(id, "");
  renderRepoList(id);
  persistAccountRepos(id, before);
}

function deleteRepo(id, i, row) {
  var before = (draftReposByAcct[id] || []).slice();
  // The row-removal animation is our cue to actually splice, but a missed
  // animationend (reduced motion, a backgrounded tab, an interrupted animation)
  // would strand the row. We keep a fallback timer as a backstop, so both the
  // animationend handler and the timer can fire. A once-only guard makes the splice
  // run exactly once: without it the second call would splice a now-shifted index
  // and silently drop the wrong repository.
  var ran = false;
  var fallback = null;
  var done = function () {
    if (ran) return;
    ran = true;
    if (fallback) clearTimeout(fallback);
    (draftReposByAcct[id] || []).splice(i, 1);
    if (editingByAcct[id] === i) editingByAcct[id] = -1;
    renderRepoList(id);
    persistAccountRepos(id, before);
  };
  if (row) { row.classList.add("removing"); row.addEventListener("animationend", done, { once: true }); fallback = setTimeout(done, 240); }
  else done();
}

function wireRepoRows(id) {
  var ul = document.querySelector('.repo-list[data-list="' + cssEsc(id) + '"]');
  if (!ul) return;
  ul.querySelectorAll("[data-edit]").forEach(function (b) {
    b.addEventListener("click", function () {
      editingByAcct[id] = parseInt(b.dataset.edit, 10); repoErr(id, ""); renderRepoList(id);
      var ei = document.querySelector('.repo-edit-input[data-editinput="' + cssEsc(id) + '"]'); if (ei) { ei.focus(); ei.select(); }
    });
  });
  ul.querySelectorAll("[data-del]").forEach(function (b) {
    var fired = false;
    b.addEventListener("click", function () { if (fired) return; fired = true; deleteRepo(id, parseInt(b.dataset.del, 10), b.closest(".repo-row")); });
  });
  ul.querySelectorAll("[data-save-edit]").forEach(function (b) {
    b.addEventListener("click", function () { commitEdit(id, parseInt(b.dataset.saveEdit, 10)); });
  });
  ul.querySelectorAll("[data-cancel-edit]").forEach(function (b) {
    b.addEventListener("click", function () { editingByAcct[id] = -1; repoErr(id, ""); renderRepoList(id); });
  });
  var ei = ul.querySelector(".repo-edit-input");
  if (ei) ei.addEventListener("keydown", function (e) {
    if (e.key === "Enter") { e.preventDefault(); commitEdit(id, editingByAcct[id]); }
    else if (e.key === "Escape") { e.preventDefault(); editingByAcct[id] = -1; repoErr(id, ""); renderRepoList(id); }
  });
}

function wireRepoEditor(id) {
  var addBtn = document.querySelector('.repo-add-btn[data-add="' + cssEsc(id) + '"]');
  if (addBtn) addBtn.addEventListener("click", function () { addRepoFromInput(id); });
  var inp = document.querySelector('.repo-add-input[data-addinput="' + cssEsc(id) + '"]');
  if (inp) inp.addEventListener("keydown", function (e) {
    if (e.key === "Enter") { e.preventDefault(); addRepoFromInput(id); }
    else { repoErr(id, ""); }
  });
  wireRepoRows(id);
}

function isSettingsSaveShortcut(event) {
  if (event.key !== "Enter" || event.isComposing) return false;
  const target = event.target || {};
  const tagName = String(target.tagName || "").toUpperCase();
  if (tagName === "TEXTAREA" || tagName === "BUTTON" || tagName === "A" || tagName === "SELECT" || target.isContentEditable) return false;
  if (typeof target.closest === "function" && target.closest('[role="button"]')) return false;
  return target.id !== "pipeline-url-input" && target.id !== "pipeline-branch-input";
}

function wire() {
  document.querySelectorAll(".tab").forEach((b) => b.addEventListener("click", () => setMode(b.dataset.mode)));
  wireCiHealth();
  const layout = document.getElementById("layout-select"); if (layout) layout.addEventListener("change", () => setLayout(layout.value));
  const rb = document.getElementById("refresh-btn"); if (rb) rb.addEventListener("click", () => {
    if (ciReportVisible()) refreshCiReports();
    refresh();
  });
  const applyUpdate = document.getElementById("apply-update-btn"); if (applyUpdate) applyUpdate.addEventListener("click", applyAvailableUpdate);
  const autoApply = document.getElementById("auto-apply-btn"); if (autoApply) autoApply.addEventListener("click", toggleAutoApply);
  document.querySelectorAll(".linked-pr").forEach((link) =>
    link.addEventListener("click", (e) => {
      e.preventDefault();
      e.stopPropagation();
      openLinkedPr(link);
    }));
  const back = document.getElementById("back-btn"); if (back) back.addEventListener("click", () => goView("queue", false));
  const bell = document.getElementById("bell-btn"); if (bell) bell.addEventListener("click", () => goView(view === "notifications" ? "queue" : "notifications"));
  const gear = document.getElementById("gear-btn"); if (gear) gear.addEventListener("click", () => goView(view === "settings" ? "queue" : "settings"));
  const filt = document.getElementById("filters-btn"); if (filt) filt.addEventListener("click", () => goView(view === "filters" ? "queue" : "filters"));
  const acct = document.getElementById("acct-btn"); if (acct) acct.addEventListener("click", () => goView(view === "accounts" ? "queue" : "accounts"));

  const save = document.getElementById("save-settings"); if (save) save.addEventListener("click", saveSettings);
  const cancel = document.getElementById("cancel-settings"); if (cancel) cancel.addEventListener("click", () => goView("queue", false));
  const fToSettings = document.getElementById("filters-to-settings"); if (fToSettings) fToSettings.addEventListener("click", () => goView("settings"));
  const pipelineUrl = document.getElementById("pipeline-url-input");
  const pipelineBranch = document.getElementById("pipeline-branch-input");
  const pipelineAdd = document.getElementById("pipeline-add-btn");
  if (pipelineUrl) {
    pipelineUrl.addEventListener("input", (e) => { pipelineUrlDraft = e.target.value; pipelineError = ""; });
    pipelineUrl.addEventListener("keydown", (e) => {
      if (e.key === "Enter") { e.preventDefault(); e.stopPropagation(); addAzurePipeline(); }
    });
  }
  if (pipelineBranch) {
    pipelineBranch.addEventListener("input", (e) => { pipelineBranchDraft = e.target.value; pipelineError = ""; });
    pipelineBranch.addEventListener("keydown", (e) => {
      if (e.key === "Enter") { e.preventDefault(); e.stopPropagation(); addAzurePipeline(); }
    });
  }
  if (pipelineAdd) pipelineAdd.addEventListener("click", addAzurePipeline);
  document.querySelectorAll(".pipeline-remove").forEach((button) => {
    button.addEventListener("click", () => removeAzurePipeline(button.dataset.pipelineId));
  });

  // The Esc/Enter hints on the settings buttons are real shortcuts, like the app's
  // Cancel/Continue. Bound once so re-renders don't stack handlers. Esc also backs
  // out of the filters info page, which has no Enter action of its own.
  if (!keysBound) {
    keysBound = true;
    document.addEventListener("keydown", function (e) {
      if (view === "filters" && e.key === "Escape") { e.preventDefault(); goView("queue", false); return; }
      if (view !== "settings") return;
      if (e.key === "Escape") { e.preventDefault(); goView("queue", false); }
      else if (isSettingsSaveShortcut(e)) { e.preventDefault(); saveSettings(); }
    });
  }

  const rescan = document.getElementById("rescan-btn"); if (rescan) rescan.addEventListener("click", rescanAccounts);

  wireAccounts();
  wireHealthOrdering();

  document.querySelectorAll(".lane-head").forEach((b) =>
    b.addEventListener("click", () => {
      const id = b.dataset.laneToggle;
      const sec = b.closest(".lane");
      if (!sec) return;
      const nowCollapsed = !sec.classList.contains("collapsed");
      sec.classList.toggle("collapsed", nowCollapsed);
      b.setAttribute("aria-expanded", nowCollapsed ? "false" : "true");
      if (nowCollapsed) collapsedLanes.add(id);
      else {
        collapsedLanes.delete(id);
        if (sec.dataset?.deferred === "true") renderExpandedControl("data-lane-toggle", id);
      }
    }));

  // Generic collapsible sections (primary queues + secondary reference groups).
  document.querySelectorAll("[data-collapse]").forEach((b) =>
    b.addEventListener("click", () => {
      const id = b.dataset.collapse;
      const sec = b.closest(".collapsible");
      if (!sec) return;
      const nowCollapsed = !sec.classList.contains("collapsed");
      sec.classList.toggle("collapsed", nowCollapsed);
      b.setAttribute("aria-expanded", nowCollapsed ? "false" : "true");
      const body = sec.querySelector(".collapse-body");
      if (body) body.inert = nowCollapsed;
      if (nowCollapsed) collapsedLanes.add(id);
      else {
        collapsedLanes.delete(id);
        if (sec.dataset?.deferred === "true") renderExpandedControl("data-collapse", id);
      }
    }));

  document.querySelectorAll(".dismiss").forEach((b) =>
    b.addEventListener("click", (e) => { e.preventDefault(); e.stopPropagation(); dismissNotif(b.dataset.dismiss, b.closest(".notif-card")); }));

  // Card action split buttons live in a sibling row of the card link, so stop the click
  // from bubbling to any surrounding handler and never navigate. The main button runs the
  // action at its own data-target: "new-session" for a github.com PR, or "current-session"
  // for a GHES/EMU PR that can't open a sub-session (see cardActionBtn). The caret, present
  // only on github.com cards, toggles a menu to pick new vs current session.
  document.querySelectorAll(".cb-split").forEach((split) => {
    const main = split.querySelector(".cb-main");
    const caret = split.querySelector(".cb-caret");
    const menu = split.querySelector(".cb-menu");
    if (main) main.addEventListener("click", (e) => {
      e.preventDefault(); e.stopPropagation();
      closeCbMenus();
      onCardAction(split, main.dataset.target || "new-session");
    });
    if (caret && menu) caret.addEventListener("click", (e) => {
      e.preventDefault(); e.stopPropagation();
      const wasOpen = !menu.hidden;
      closeCbMenus();
      if (!wasOpen) openCbMenu(split, caret, menu);
    });
    // Menu keyboard model (ARIA menu-button pattern): the items use roving tabindex (-1) and are
    // driven from here. Arrow keys move between choices, Home/End jump to the ends. Escape closes
    // the menu and returns focus to the caret. Tab must NOT be trapped: it closes the menu and
    // re-anchors focus on the in-flow caret (so focus never lands in the portaled-away <body>),
    // but does not preventDefault, so the browser's native Tab then advances focus to the next
    // element per the pattern. Enter/Space activate natively (buttons).
    if (caret && menu) menu.addEventListener("keydown", (e) => {
      const items = Array.prototype.slice.call(menu.querySelectorAll(".cb-menu-item"));
      if (!items.length) return;
      const i = items.indexOf(document.activeElement);
      if (e.key === "ArrowDown") { e.preventDefault(); items[(i + 1 + items.length) % items.length].focus(); }
      else if (e.key === "ArrowUp") { e.preventDefault(); items[(i - 1 + items.length) % items.length].focus(); }
      else if (e.key === "Home") { e.preventDefault(); items[0].focus(); }
      else if (e.key === "End") { e.preventDefault(); items[items.length - 1].focus(); }
      else if (e.key === "Escape") { e.preventDefault(); closeCbMenus(); caret.focus(); }
      else if (e.key === "Tab") { closeCbMenus(); caret.focus(); }
    });
    split.querySelectorAll(".cb-menu-item").forEach((mi) =>
      mi.addEventListener("click", (e) => {
        e.preventDefault(); e.stopPropagation();
        closeCbMenus();
        onCardAction(split, mi.dataset.target);
      }));
  });
  // Dismiss any open action menu on an outside click or Escape. Bound once so re-renders
  // don't stack handlers; the caret/main/menu handlers stopPropagation, so this only
  // fires for clicks elsewhere.
  if (!cbMenuBound) {
    cbMenuBound = true;
    document.addEventListener("click", () => closeCbMenus());
    document.addEventListener("keydown", (e) => { if (e.key === "Escape") closeCbMenus(); });
    // A fixed menu doesn't track the caret once the page scrolls or the window resizes,
    // so dismiss rather than let it drift away from its button. Capture-phase scroll on
    // the document catches scrolling inside any nested container, not just the window.
    document.addEventListener("scroll", () => closeCbMenus(), true);
    if (typeof window !== "undefined" && window.addEventListener) {
      window.addEventListener("resize", () => closeCbMenus());
    }
  }
  const da = document.getElementById("dismiss-all"); if (da) da.addEventListener("click", dismissAll);
  const r1 = document.getElementById("restore-notifs"); if (r1) r1.addEventListener("click", restoreNotifs);
  const r2 = document.getElementById("restore-notifs2"); if (r2) r2.addEventListener("click", restoreNotifs);
  const ts = document.getElementById("to-settings"); if (ts) ts.addEventListener("click", () => goView("settings"));
  const brandHome = document.getElementById("brand-home"); if (brandHome) brandHome.addEventListener("click", () => goView("queue", false));
  const notifCfg = document.getElementById("notif-config");
  if (notifCfg) notifCfg.addEventListener("click", () => {
    goView("settings");
    requestAnimationFrame(() => {
      const sec = document.getElementById("notif-settings");
      if (sec) sec.scrollIntoView({ behavior: "smooth", block: "start" });
    });
  });
}

function renderExpandedControl(attribute, id) {
  const scroller = document.scrollingElement;
  const top = scroller?.scrollTop;
  render();
  if (scroller && typeof top === "number") scroller.scrollTop = top;
  document.querySelector("[" + attribute + '="' + cssEsc(id) + '"]')?.focus?.({ preventScroll: true });
}

function wireAccounts() {
  // Active toggles interleave/withdraw an account's results across every tab.
  document.querySelectorAll("input[data-active]").forEach((inp) =>
    inp.addEventListener("change", () => { if (!inp.disabled) toggleAccountActive(inp.dataset.active, inp.checked); }));

  // Expand/collapse the account detail (repo editor + credential sources).
  document.querySelectorAll("[data-expand]").forEach((b) =>
    b.addEventListener("click", (e) => {
      e.stopPropagation();
      const id = b.dataset.expand;
      const card = document.querySelector('.acct-card[data-card="' + cssEsc(id) + '"]');
      if (!card) return;
      if (expanded.has(id)) { expanded.delete(id); card.classList.remove("open"); }
      else { expanded.add(id); card.classList.add("open"); }
    }));

  // Per-account watched-repository editors.
  document.querySelectorAll(".acct-card").forEach((card) => {
    const id = card.dataset.card;
    if (id) wireRepoEditor(id);
  });
}

// Live updates over Server-Sent Events. Progress drives the deterministic top bar. State events
// contain complete dashboards and apply atomically; when auto-apply is disabled, update-available
// changes only the toolbar until the user chooses to swap to the completed snapshot.
try {
  const es = new EventSource("events");
  es.addEventListener("progress", (e) => {
    try { const p = JSON.parse(e.data); setProgress(p.done, p.total); } catch {}
  });
  es.addEventListener("state", (e) => {
    try { applyPushedState(JSON.parse(e.data)); } catch {}
  });
  es.addEventListener("update-available", (e) => {
    try { onUpdateAvailable(JSON.parse(e.data)); } catch {}
  });
  es.addEventListener("preferences", (e) => {
    try { onPreferences(JSON.parse(e.data)); } catch {}
  });
  es.addEventListener("snapshot", (e) => {
    try { onSnapshot(JSON.parse(e.data)); } catch {}
  });
  es.addEventListener("poll-schedule", (e) => {
    try { onPollSchedule(JSON.parse(e.data)); } catch {}
  });
} catch {}

wireAgentActionTooltips();
render();
load();
`;
