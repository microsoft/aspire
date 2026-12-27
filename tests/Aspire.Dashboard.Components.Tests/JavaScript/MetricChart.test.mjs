// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import { test } from "node:test";
import { setTimeout as delay } from "node:timers/promises";

const source = await readFile(new URL("../../../src/Aspire.Dashboard/wwwroot/js/app-metrics.js", import.meta.url), "utf8");
// Data URL modules can't resolve relative imports. The test supplies its own Plotly.
const module = source.replace(/^import '\.\/plotly-[^']+';?/m, "");
const { initializeChart } = await import(`data:text/javascript;base64,${Buffer.from(module).toString("base64")}`);

class FakeElement {
    children = [];
    classList = { remove() { }, toggle() { } };
    style = { setProperty() { } };

    get firstChild() { return this.children[0]; }
    get isConnected() { return this.parent?.isConnected ?? false; }
    append(...children) { children.forEach(child => { child.parent = this; }); this.children.push(...children); }
    replaceChildren(...children) { this.children.forEach(child => { child.parent = null; }); this.children = []; this.append(...children); }
    createTBody() { return new FakeElement(); }
    querySelector() { return null; }
    querySelectorAll() { return []; }
    addEventListener() { }
    on() { }
}

function setup(t) {
    const container = new FakeElement();
    Object.defineProperty(container, "isConnected", { value: true, writable: true });
    const observers = [];
    const purged = [];
    const globals = {
        document: { getElementById: () => container, createElement: () => new FakeElement(), documentElement: { dataset: {} } },
        getComputedStyle: () => ({ getPropertyValue: () => "" }),
        Plotly: { register() { }, newPlot: async () => { }, purge: chart => purged.push(chart) },
        ResizeObserver: class {
            constructor(callback) { this.callback = callback; observers.push(this); }
            observe() { }
            disconnect() { this.disconnected = true; }
        }
    };
    for (const [name, value] of Object.entries(globals)) {
        const original = Object.getOwnPropertyDescriptor(globalThis, name);
        Object.defineProperty(globalThis, name, { configurable: true, writable: true, value });
        t.after(() => original ? Object.defineProperty(globalThis, name, original) : delete globalThis[name]);
    }

    return { container, observers, purged, draw: () => initializeChart("chart", [{ x: [], y: [] }], { x: [], y: [] }, "", "", {}) };
}

test("replacing a metric chart purges the old one after its current work finishes", async t => {
    const { container, observers, purged, draw } = setup(t);
    await draw();
    const first = container.firstChild;

    await draw();
    // Plotly throws if a chart is purged while it's being updated.
    assert.deepEqual(purged, []);
    await delay(0);

    assert.equal(purged.length, 1);
    assert.equal(purged[0], first);
    assert.equal(observers[0].disconnected, true);
    assert.equal(container.firstChild.isConnected, true);
});

test("removing a metric chart purges it", async t => {
    const { container, observers, purged, draw } = setup(t);
    await draw();

    observers[0].callback([]);
    await delay(0);
    assert.deepEqual(purged, []);

    container.isConnected = false;
    observers[0].callback([]);
    await delay(0);

    assert.equal(purged.length, 1);
    assert.equal(purged[0], container.firstChild);
    assert.equal(observers[0].disconnected, true);
});

test("removing a metric chart while it's being drawn purges it", async t => {
    const { container, observers, purged, draw } = setup(t);
    const drawing = Promise.withResolvers();
    Plotly.newPlot = () => drawing.promise;
    const initialized = draw();

    container.isConnected = false;
    drawing.resolve();
    await initialized;
    await delay(0);

    assert.equal(purged.length, 1);
    assert.equal(purged[0], container.firstChild);
    assert.equal(observers.length, 0);
});
