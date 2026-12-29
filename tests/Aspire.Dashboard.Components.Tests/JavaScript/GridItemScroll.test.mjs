// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import { test } from "node:test";
import { runInNewContext } from "node:vm";

const source = await readFile(new URL("../../../src/Aspire.Dashboard/wwwroot/js/app-scroll.js", import.meta.url), "utf8");

const rowHeight = 40;
const headerHeight = 40;
const clientHeight = 400;
const containerTop = 100;
const maxScrollTop = itemCount => headerHeight + itemCount * rowHeight - clientHeight;

// Simulates a virtualized grid that renders the rows around the scroll position on the frame after a scroll.
function createGrid({ itemCount, scrollTop }) {
    const listeners = new Map();
    let renderedScrollTop = scrollTop;
    let position = scrollTop;
    // Mirrors Virtualize's end anchor. Each render returns to the bottom until a scroll event is handled
    // away from it. The event after Virtualize's own positioning is skipped, and all events are skipped
    // while the last rows are loading.
    const anchor = { following: false, ignoreNextScroll: false, loading: false };
    const positions = [];
    const classes = new Set();
    const rows = { rendered: true };
    const container = {
        classList: {
            contains: name => classes.has(name),
            remove: name => classes.delete(name),
            toggle: (name, force) => force ? classes.add(name) : classes.delete(name),
        },
        isConnected: true, clientTop: 0, clientHeight, scrollHeight: maxScrollTop(itemCount) + clientHeight,
        get scrollTop() { return position; },
        set scrollTop(value) { position = Math.min(Math.max(value, 0), maxScrollTop(itemCount)); },
        addEventListener: (type, listener) => listeners.set(type, listener),
        dispatchEvent() {
            if (anchor.loading) {
                return;
            }
            if (anchor.ignoreNextScroll) {
                anchor.ignoreNextScroll = false;
                return;
            }
            anchor.following = position === maxScrollTop(itemCount);
        },
        getBoundingClientRect: () => ({ top: containerTop }),
        querySelector: selector => selector === "thead th"
            ? { getBoundingClientRect: () => ({ bottom: containerTop + headerHeight }) }
            : selector.startsWith("tbody")
                ? container.querySelectorAll()[0] ?? null
                : { getAttribute: () => String(itemCount + 1) },
        querySelectorAll() {
            if (!rows.rendered) {
                return [];
            }
            const first = Math.max(Math.floor(renderedScrollTop / rowHeight) - 2, 0);
            const last = Math.min(first + 14, anchor.loading ? itemCount - 1 : itemCount);
            return Array.from({ length: last - first }, (_, i) => ({
                getAttribute: () => String(first + i + 2),
                querySelector: () => ({
                    getBoundingClientRect: () => ({
                        top: containerTop + headerHeight + (first + i) * rowHeight - position,
                        height: rowHeight,
                    }),
                }),
            }));
        },
    };

    const frames = [];
    const window = {};
    runInNewContext(source, {
        window, AbortController, Event,
        document: { getElementById: () => container },
        HTMLElement: class { },
        customElements: { define() { } },
        requestAnimationFrame: callback => frames.push(callback),
    });

    let now = 0;
    return {
        container, anchor, positions, rows,
        areRowsHidden: () => classes.has("positioning-grid-item"),
        scrollToItem: index => window.scrollToGridItem("grid", index),
        raise: type => listeners.get(type)(),
        runFrames(count) {
            for (let i = 0; i < count; i++) {
                now += 16;
                frames.splice(0).forEach(callback => callback(now));
                if (anchor.following || anchor.loading) {
                    position = maxScrollTop(itemCount);
                    anchor.ignoreNextScroll = true;
                }
                renderedScrollTop = position;
                positions.push(position);
            }
        },
        isPending: () => frames.length > 0,
        isVisible(index) {
            const top = headerHeight + index * rowHeight - position;
            return top >= headerHeight && top + rowHeight <= clientHeight;
        },
    };
}

for (const index of [0, 500, 999]) {
    test(`scrolls to item ${index} and restores its position after the grid returns to the bottom`, () => {
        const grid = createGrid({ itemCount: 1000, scrollTop: maxScrollTop(1000) - 5000 });
        grid.scrollToItem(index);
        grid.runFrames(5);
        assert.equal(grid.isVisible(index), true);

        grid.container.scrollTop = maxScrollTop(1000);
        grid.runFrames(60);

        assert.equal(grid.isVisible(index), true);
        assert.equal(grid.isPending(), false);
    });
}

test("doesn't return to the bottom when the grid was following it", () => {
    const grid = createGrid({ itemCount: 1000, scrollTop: maxScrollTop(1000) });
    Object.assign(grid.anchor, { following: true, ignoreNextScroll: true });

    grid.scrollToItem(500);
    grid.runFrames(60);

    assert.equal(grid.isVisible(500), true);
    assert.equal(grid.positions.includes(maxScrollTop(1000)), false);
});

test("waits for the last rows to load before leaving the bottom", () => {
    const grid = createGrid({ itemCount: 1000, scrollTop: maxScrollTop(1000) });
    Object.assign(grid.anchor, { following: true, loading: true });
    let moves = 0;
    const scrollTop = Object.getOwnPropertyDescriptor(grid.container, "scrollTop");
    Object.defineProperty(grid.container, "scrollTop", { get: scrollTop.get, set(value) { moves++; scrollTop.set(value); } });

    grid.scrollToItem(500);
    grid.runFrames(10);
    assert.equal(moves, 0);

    grid.anchor.loading = false;
    grid.runFrames(60);

    assert.equal(grid.isVisible(500), true);
});

test("hides rows of a new grid until the item is in place", () => {
    const grid = createGrid({ itemCount: 1000, scrollTop: 0 });
    Object.assign(grid.anchor, { following: true, loading: true });
    grid.rows.rendered = false;

    grid.scrollToItem(500);
    assert.equal(grid.areRowsHidden(), true);

    grid.rows.rendered = true;
    grid.runFrames(5);
    assert.equal(grid.areRowsHidden(), true);

    // The second call replaces the first while its rows are still hidden.
    grid.scrollToItem(400);
    assert.equal(grid.areRowsHidden(), true);

    grid.anchor.loading = false;
    for (let i = 0; i < 60; i++) {
        grid.runFrames(1);
        assert.equal(grid.areRowsHidden() || grid.isVisible(400), true);
    }
    assert.equal(grid.areRowsHidden(), false);
});

test("cancels the previous scroll when the item isn't in the grid", () => {
    const grid = createGrid({ itemCount: 1000, scrollTop: 0 });
    grid.rows.rendered = false;
    grid.scrollToItem(500);

    grid.scrollToItem(null);
    grid.rows.rendered = true;
    grid.runFrames(5);

    assert.equal(grid.areRowsHidden(), false);
    assert.equal(grid.container.scrollTop, 0);
});

test("doesn't hide rows that are already shown", () => {
    const grid = createGrid({ itemCount: 1000, scrollTop: 0 });

    grid.scrollToItem(500);

    assert.equal(grid.areRowsHidden(), false);
});

test("shows rows when the item can't be positioned", () => {
    const grid = createGrid({ itemCount: 1000, scrollTop: 0 });
    grid.anchor.loading = true;
    grid.rows.rendered = false;
    grid.scrollToItem(500);
    grid.rows.rendered = true;

    grid.runFrames(100);

    assert.equal(grid.isPending(), true);
    assert.equal(grid.areRowsHidden(), false);
});

test("doesn't move the grid when the item is already visible", () => {
    const grid = createGrid({ itemCount: 1000, scrollTop: 4000 });
    assert.equal(grid.isVisible(100), true);

    grid.scrollToItem(100);
    grid.runFrames(60);

    assert.equal(grid.container.scrollTop, 4000);
});

test("stops positioning the item when the user scrolls", () => {
    const grid = createGrid({ itemCount: 1000, scrollTop: 0 });
    grid.scrollToItem(500);
    grid.runFrames(5);

    grid.raise("wheel");
    grid.container.scrollTop = 200;
    grid.runFrames(5);

    assert.equal(grid.container.scrollTop, 200);
});

test("stops looking for an item that never renders", () => {
    const grid = createGrid({ itemCount: 0, scrollTop: 0 });
    grid.scrollToItem(500);
    grid.runFrames(400);

    assert.equal(grid.isPending(), false);
});
