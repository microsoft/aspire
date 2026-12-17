// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

import assert from "node:assert/strict";
import { test } from "node:test";
import {
    assignRouteChannels,
    assignRoutePorts,
    buildRoutePath,
    computeLayeredLayout,
    getRouteLabelPoints,
} from "../../../src/Aspire.Dashboard/wwwroot/js/app-resourcegraph-layout.js";

const footprint = { left: 50, right: 50, top: 50, bottom: 70 };

function createNodes(...ids) {
    return ids.map(id => ({ id, ...footprint }));
}

function createEdges(...pairs) {
    return pairs.map(([source, target]) => ({ id: `${source}-${target}`, source, target }));
}

// A small deterministic generator so that failures can be reproduced.
function createRandom(seed) {
    let state = seed;
    return () => {
        state = (state * 1664525 + 1013904223) % 4294967296;
        return state / 4294967296;
    };
}

function createRandomGraph(seed, nodeCount, edgeCount) {
    const random = createRandom(seed);
    const ids = Array.from({ length: nodeCount }, (_, i) => `n${i}`);
    const edges = [];
    for (let i = 0; i < edgeCount; i++) {
        const source = ids[Math.floor(random() * nodeCount)];
        const target = ids[Math.floor(random() * nodeCount)];
        edges.push({ id: `e${i}`, source, target });
    }
    return { nodes: createNodes(...ids), edges };
}

function countCrossings(layout) {
    // Every route has a point in each layer it crosses, so two segments cross when their order flips between layers.
    const segments = [];
    for (const route of layout.edges.values()) {
        for (let i = 1; i < route.points.length; i++) {
            const a = route.points[i - 1];
            const b = route.points[i];
            segments.push(a.x <= b.x ? { x1: a.x, y1: a.y, x2: b.x, y2: b.y } : { x1: b.x, y1: b.y, x2: a.x, y2: a.y });
        }
    }

    let crossings = 0;
    for (let i = 0; i < segments.length; i++) {
        for (let j = i + 1; j < segments.length; j++) {
            const a = segments[i];
            const b = segments[j];
            if (a.x1 === b.x1 && a.x2 === b.x2 && a.x1 !== a.x2 && (a.y1 - b.y1) * (a.y2 - b.y2) < 0) {
                crossings++;
            }
        }
    }
    return crossings;
}

function assertNoOverlap(layout, nodes) {
    const boxes = nodes.map(node => {
        const position = layout.nodes.get(node.id);
        return {
            id: node.id,
            left: position.x - node.left,
            right: position.x + node.right,
            top: position.y - node.top,
            bottom: position.y + node.bottom
        };
    });
    for (let i = 0; i < boxes.length; i++) {
        for (let j = i + 1; j < boxes.length; j++) {
            const a = boxes[i];
            const b = boxes[j];
            const overlaps = a.left < b.right && b.left < a.right && a.top < b.bottom && b.top < a.bottom;
            assert.ok(!overlaps, `${a.id} and ${b.id} overlap`);
        }
    }
}

test("a chain of references is laid out in consecutive layers from left to right", () => {
    const layout = computeLayeredLayout(createNodes("a", "b", "c"), createEdges(["a", "b"], ["b", "c"]));

    assert.deepEqual(["a", "b", "c"].map(id => layout.nodes.get(id).layer), [0, 1, 2]);
    assert.ok(layout.nodes.get("a").x < layout.nodes.get("b").x);
    assert.ok(layout.nodes.get("b").x < layout.nodes.get("c").x);
    assert.equal(layout.nodes.get("a").y, layout.nodes.get("c").y);
    assert.equal(layout.layerCount, 3);
});

test("a resource referenced by several resources is centered between them and nothing overlaps", () => {
    const nodes = createNodes("web", "api", "worker", "database");
    const layout = computeLayeredLayout(nodes, createEdges(["web", "database"], ["api", "database"], ["worker", "database"]));

    const database = layout.nodes.get("database");
    const callers = ["web", "api", "worker"].map(id => layout.nodes.get(id));
    assert.ok(callers.every(caller => caller.layer === 0));
    assert.equal(database.layer, 1);
    assert.equal(database.y, callers[1].y);
    assertNoOverlap(layout, nodes);
});

test("an edge that skips a layer is routed through the empty space of that layer", () => {
    const nodes = createNodes("a", "b", "c");
    const layout = computeLayeredLayout(nodes, createEdges(["a", "b"], ["b", "c"], ["a", "c"]));

    const route = layout.edges.get("a-c");
    assert.equal(route.points.length, 3);
    assert.deepEqual(route.points[0], { x: layout.nodes.get("a").x, y: layout.nodes.get("a").y });
    assert.deepEqual(route.points[2], { x: layout.nodes.get("c").x, y: layout.nodes.get("c").y });

    const middle = route.points[1];
    const b = layout.nodes.get("b");
    assert.equal(middle.x, b.x);
    assert.ok(Math.abs(middle.y - b.y) >= footprint.top + 1 || Math.abs(middle.y - b.y) >= footprint.bottom + 1,
        "the route should pass beside b, not through it");
});

test("a cycle still gets a layout and the edge that closes it keeps its direction", () => {
    const layout = computeLayeredLayout(createNodes("a", "b", "c"), createEdges(["a", "b"], ["b", "c"], ["c", "a"]));

    assert.equal(layout.nodes.size, 3);
    const closing = layout.edges.get("c-a");
    assert.equal(closing.reversed, true);
    assert.deepEqual(closing.points[0], { x: layout.nodes.get("c").x, y: layout.nodes.get("c").y });
    assert.deepEqual(closing.points.at(-1), { x: layout.nodes.get("a").x, y: layout.nodes.get("a").y });
    assert.equal(layout.edges.get("a-b").reversed, false);
});

test("resources that reference each other get two parallel edges", () => {
    const layout = computeLayeredLayout(createNodes("a", "b"), createEdges(["a", "b"], ["b", "a"]), { pairOffset: 8 });

    const forward = layout.edges.get("a-b");
    const backward = layout.edges.get("b-a");
    const a = layout.nodes.get("a");
    assert.equal(forward.points[0].y, a.y + 8);
    assert.equal(backward.points.at(-1).y, a.y - 8);
    assert.equal(forward.points[0].x, a.x);
});

test("edges to unknown resources, self references and duplicates are ignored", () => {
    const edges = [
        { id: "self", source: "a", target: "a" },
        { id: "missing", source: "a", target: "z" },
        { id: "first", source: "a", target: "b" },
        { id: "duplicate", source: "a", target: "b" }
    ];
    const layout = computeLayeredLayout(createNodes("a", "b"), edges);

    assert.equal(layout.edges.has("self"), false);
    assert.equal(layout.edges.has("missing"), false);
    assert.deepEqual(layout.edges.get("first"), layout.edges.get("duplicate"));
});

test("resources without relationships are arranged in a grid below the connected resources", () => {
    const nodes = createNodes("a", "b", "x1", "x2", "x3", "x4", "x5");
    const layout = computeLayeredLayout(nodes, createEdges(["a", "b"]));

    const connectedBottom = Math.max(layout.nodes.get("a").y, layout.nodes.get("b").y) + footprint.bottom;
    const isolated = ["x1", "x2", "x3", "x4", "x5"].map(id => layout.nodes.get(id));
    assert.ok(isolated.every(position => position.layer === -1));
    assert.ok(isolated.every(position => position.y - footprint.top > connectedBottom));
    assert.ok(new Set(isolated.map(position => position.y)).size > 1, "they should wrap into rows");
    assertNoOverlap(layout, nodes);
});

test("a graph without relationships is a grid", () => {
    const nodes = createNodes(...Array.from({ length: 9 }, (_, i) => `n${i}`));
    const layout = computeLayeredLayout(nodes, []);

    assert.equal(layout.layerCount, 0);
    assert.ok(new Set([...layout.nodes.values()].map(position => position.x)).size > 1);
    assert.ok(new Set([...layout.nodes.values()].map(position => position.y)).size > 1);
    assertNoOverlap(layout, nodes);
});

test("separate components are stacked and don't overlap", () => {
    const nodes = createNodes("a", "b", "c", "d", "e");
    const layout = computeLayeredLayout(nodes, createEdges(["a", "b"], ["b", "c"], ["d", "e"]));

    assertNoOverlap(layout, nodes);
    assert.equal(layout.nodes.get("d").layer, 0);
    assert.ok(layout.nodes.get("d").y > layout.nodes.get("a").y);
});

test("an empty graph has empty bounds", () => {
    const layout = computeLayeredLayout([], []);

    assert.equal(layout.nodes.size, 0);
    assert.deepEqual(layout.bounds, { minX: 0, minY: 0, maxX: 0, maxY: 0 });
});

test("layouts of random graphs keep resources apart, follow the layers and are repeatable", () => {
    for (let seed = 1; seed <= 40; seed++) {
        const { nodes, edges } = createRandomGraph(seed, 4 + (seed % 14), 3 + (seed % 22));
        const layout = computeLayeredLayout(nodes, edges);

        assert.equal(layout.nodes.size, nodes.length, `seed ${seed}`);
        assertNoOverlap(layout, nodes);
        for (const edge of edges) {
            if (edge.source === edge.target) {
                continue;
            }
            const route = layout.edges.get(edge.id);
            const source = layout.nodes.get(edge.source);
            const target = layout.nodes.get(edge.target);
            assert.ok(route.points.length >= 2, `seed ${seed}, ${edge.id}`);
            if (!route.reversed) {
                assert.ok(source.x < target.x, `seed ${seed}, ${edge.id} should point forward`);
            }
        }
        for (const position of layout.nodes.values()) {
            assert.ok(Number.isFinite(position.x) && Number.isFinite(position.y), `seed ${seed}`);
        }

        assert.deepEqual(computeLayeredLayout(nodes, edges), layout, `seed ${seed} should be deterministic`);
    }
});

test("reordering each layer reduces the edge crossings of random graphs", () => {
    let improved = 0;
    for (let seed = 1; seed <= 40; seed++) {
        const { nodes, edges } = createRandomGraph(seed, 12, 16);
        const unordered = countCrossings(computeLayeredLayout(nodes, edges, { maxSweeps: 0 }));
        const ordered = countCrossings(computeLayeredLayout(nodes, edges));

        assert.ok(ordered <= unordered, `seed ${seed}: ${ordered} crossings after ordering, ${unordered} before`);
        if (ordered < unordered) {
            improved++;
        }
    }
    assert.ok(improved > 0, "ordering should help for at least some graphs");
});

test("a tree is laid out without crossings", () => {
    const nodes = createNodes("root", "a", "b", "a1", "a2", "b1", "b2", "b3");
    const edges = createEdges(["root", "a"], ["root", "b"], ["a", "a1"], ["a", "a2"], ["b", "b1"], ["b", "b2"], ["b", "b3"]);

    assert.equal(countCrossings(computeLayeredLayout(nodes, edges)), 0);
});

test("route paths turn at right angles with round corners, and leave and enter horizontally", () => {
    assert.equal(buildRoutePath([{ x: 0, y: 0 }, { x: 100, y: 60 }]), "M0,0L26,0C39.26,0 50,10.74 50,24L50,36C50,49.26 60.74,60 74,60L100,60");
    // A level segment continues the line it follows instead of adding a corner.
    assert.equal(buildRoutePath([{ x: 0, y: 0 }, { x: 100, y: 60 }, { x: 200, y: 60 }]), "M0,0L26,0C39.26,0 50,10.74 50,24L50,36C50,49.26 60.74,60 74,60L200,60");
    assert.equal(buildRoutePath([]), "");
});

test("a route turns at the bend of its lane, but never beyond its points", () => {
    assert.equal(buildRoutePath([{ x: 0, y: 0 }, { x: 100, y: 60 }], undefined, [30]), "M0,0L15,0C23.28,0 30,6.72 30,15L30,36C30,49.26 40.74,60 54,60L100,60");
    assert.equal(buildRoutePath([{ x: 0, y: 0 }, { x: 100, y: 60 }], undefined, [500]), "M0,0L76,0C89.26,0 100,10.74 100,24L100,60");
});

test("the places for the label of a route are along it, horizontal stretches first", () => {
    const points = [{ x: 0, y: 0 }, { x: 100, y: 60 }];

    // The route is 50 across, 60 down and 50 across. Halfway is on the vertical stretch, a fifth of the way isn't.
    assert.deepEqual(getRouteLabelPoints(points, undefined, undefined, 0, [0.5, 0.2]), [{ x: 32, y: 0 }, { x: 50, y: 30 }]);
    // The start of the route is under the resource it leaves.
    assert.deepEqual(getRouteLabelPoints(points, undefined, undefined, 20, [0]), [{ x: 20, y: 0 }]);
    assert.deepEqual(getRouteLabelPoints([], undefined, undefined, 0, [0.5]), []);
});

test("routes that cross the same gap get their own lanes, and routes along the same points share one", () => {
    const down = { points: [{ x: 0, y: 0 }, { x: 100, y: 100 }], reversed: false };
    const lower = { points: [{ x: 0, y: 20 }, { x: 100, y: 120 }], reversed: false };
    const along = { points: [{ x: 0, y: 0 }, { x: 100, y: 100 }], reversed: false };
    const level = { points: [{ x: 0, y: 200 }, { x: 100, y: 200 }], reversed: false };

    const routes = assignRouteChannels(new Map([["down", down], ["lower", lower], ["along", along], ["level", level]]));

    // The route that starts lower turns first, so that neither crosses the other.
    assert.deepEqual(routes.get("lower").bends, [45]);
    assert.deepEqual(routes.get("down").bends, [55]);
    assert.deepEqual(routes.get("along").bends, [55]);
    assert.deepEqual(routes.get("level").bends, [undefined]);
});

test("a long route that steps by a few pixels from layer to layer is straightened, but keeps its ends", () => {
    const route = { points: [{ x: 0, y: 0 }, { x: 100, y: 6 }, { x: 200, y: -3 }, { x: 300, y: 0 }], reversed: false };

    const straightened = assignRouteChannels(new Map([["a", route]])).get("a");

    assert.deepEqual(straightened.points.map(point => point.y), [0, 0, 0, 0]);
    assert.deepEqual(straightened.bends, [undefined, undefined, undefined]);
    // A step at the end of a route can't be straightened away. It is made once, instead of at every layer.
    const stepped = assignRouteChannels(new Map([["b", { points: [{ x: 0, y: 0 }, { x: 100, y: 3 }, { x: 200, y: 5 }], reversed: false }]])).get("b");
    assert.deepEqual(stepped.points.map(point => point.y), [0, 5, 5]);
});
function arrangeWithPorts(nodes, edges, options) {
    const layout = computeLayeredLayout(nodes, edges, options);
    return { layout, routes: assignRoutePorts(layout.nodes, edges, layout.edges) };
}

test("edges that leave a resource leave it apart, in the order of where they go", () => {
    const edges = createEdges(["hub", "a"], ["hub", "b"], ["hub", "c"]);
    const { layout, routes } = arrangeWithPorts(createNodes("hub", "a", "b", "c"), edges);

    const hub = layout.nodes.get("hub");
    const leaving = edges
        .map(edge => ({ targetY: layout.nodes.get(edge.target).y, offset: routes.get(edge.id).points[0].y - hub.y }))
        .sort((a, b) => a.targetY - b.targetY);
    assert.deepEqual(leaving.map(end => end.offset), [-16, 0, 16]);
});

test("edges that reach a resource arrive apart, in the order of where they come from", () => {
    const edges = createEdges(["a", "hub"], ["b", "hub"], ["c", "hub"], ["d", "hub"]);
    const { layout, routes } = arrangeWithPorts(createNodes("hub", "a", "b", "c", "d"), edges);

    const hub = layout.nodes.get("hub");
    const arriving = edges
        .map(edge => ({ sourceY: layout.nodes.get(edge.source).y, offset: routes.get(edge.id).points.at(-1).y - hub.y }))
        .sort((a, b) => a.sourceY - b.sourceY);
    assert.deepEqual(arriving.map(end => end.offset), [-24, -8, 8, 24]);
});

test("a lone edge keeps the middle of its resources and a crowd of edges stays within the extent", () => {
    const single = arrangeWithPorts(createNodes("a", "b"), createEdges(["a", "b"]));
    const a = single.layout.nodes.get("a");
    const b = single.layout.nodes.get("b");
    assert.deepEqual(single.routes.get("a-b").points, [{ x: a.x, y: a.y }, { x: b.x, y: b.y }]);

    const targets = Array.from({ length: 21 }, (_, i) => `t${i}`);
    const edges = createEdges(...targets.map(target => ["hub", target]));
    const { layout, routes } = arrangeWithPorts(createNodes("hub", ...targets), edges);
    const hub = layout.nodes.get("hub");
    const offsets = edges.map(edge => routes.get(edge.id).points[0].y - hub.y);
    assert.ok(offsets.every(offset => Math.abs(offset) <= 30 + 1e-9));
    assert.equal(new Set(offsets).size, offsets.length);

    const roomy = assignRoutePorts(layout.nodes, edges, layout.edges, { portSpacing: 4, portExtent: 100 });
    assert.deepEqual(
        edges.map(edge => roomy.get(edge.id).points[0].y - hub.y).sort((x, y) => x - y).slice(0, 2),
        [-40, -36]);
});

test("edges between resources that reference each other run side by side and keep their order at both ends", () => {
    for (const pairOffset of [0, 8]) {
        const edges = createEdges(["a", "b"], ["b", "a"]);
        const { layout, routes } = arrangeWithPorts(createNodes("a", "b"), edges, { pairOffset });
        const a = layout.nodes.get("a");
        const b = layout.nodes.get("b");
        const forward = routes.get("a-b").points;
        const backward = routes.get("b-a").points;

        const gapAtA = (forward[0].y - a.y) - (backward.at(-1).y - a.y);
        const gapAtB = (forward.at(-1).y - b.y) - (backward[0].y - b.y);
        assert.equal(Math.abs(gapAtA), 16, `pairOffset ${pairOffset}`);
        assert.equal(gapAtB, gapAtA, `pairOffset ${pairOffset}`);
    }
});

test("ports only move the ends of a route and share the route of edges between the same resources", () => {
    const edges = [
        ...createEdges(["a", "b"], ["b", "c"], ["a", "c"], ["a", "d"]),
        { id: "duplicate", source: "a", target: "c" },
        { id: "self", source: "a", target: "a" },
        { id: "missing", source: "a", target: "z" }
    ];
    const { layout, routes } = arrangeWithPorts(createNodes("a", "b", "c", "d"), edges);

    const original = layout.edges.get("a-c").points;
    const moved = routes.get("a-c").points;
    assert.equal(original.length, 3);
    assert.deepEqual(moved.map(point => point.x), original.map(point => point.x));
    assert.deepEqual(moved[1], original[1]);
    // The three edges that leave a spread out, and so do the two that reach c.
    assert.ok(["a-b", "a-d"].every(id => routes.get(id).points[0].y !== layout.edges.get(id).points[0].y));
    assert.ok(["a-c", "b-c"].every(id => routes.get(id).points.at(-1).y !== layout.edges.get(id).points.at(-1).y));
    assert.equal(routes.get("duplicate").points, moved);
    assert.equal(routes.get("a-c").reversed, layout.edges.get("a-c").reversed);
    assert.equal(routes.size, layout.edges.size);
    assert.equal(routes.has("self"), false);

    // Routes that aren't of the edges are left as they are.
    const extra = new Map(layout.edges).set("extra", { points: [{ x: 0, y: 0 }, { x: 10, y: 10 }], reversed: false });
    assert.equal(assignRoutePorts(layout.nodes, edges, extra).get("extra"), extra.get("extra"));
});

test("random graphs keep the ends of the edges at a side of a resource apart and in the resource", () => {
    for (let seed = 1; seed <= 40; seed++) {
        const { nodes, edges } = createRandomGraph(seed, 4 + (seed % 14), 3 + (seed % 22));
        const { layout, routes } = arrangeWithPorts(nodes, edges);

        const sides = new Map();
        const addEnd = (resource, side, y) => {
            const key = `${resource} ${side}`;
            sides.set(key, [...(sides.get(key) ?? []), y]);
        };
        const entries = new Set();
        for (const edge of edges) {
            const route = routes.get(edge.id);
            if (!route || entries.has(`${edge.source} ${edge.target}`)) {
                // Self references have no route, and edges between the same resources share one.
                continue;
            }
            entries.add(`${edge.source} ${edge.target}`);

            const points = route.points;
            const first = points[0];
            const last = points.at(-1);
            const source = layout.nodes.get(edge.source);
            const target = layout.nodes.get(edge.target);
            assert.equal(first.x, source.x, `seed ${seed}, ${edge.id}`);
            assert.equal(last.x, target.x, `seed ${seed}, ${edge.id}`);
            assert.ok(Math.abs(first.y - source.y) <= 30 + 1e-9, `seed ${seed}, ${edge.id}`);
            assert.ok(Math.abs(last.y - target.y) <= 30 + 1e-9, `seed ${seed}, ${edge.id}`);

            addEnd(edge.source, points[1].x >= first.x ? "right" : "left", first.y);
            addEnd(edge.target, points.at(-2).x <= last.x ? "left" : "right", last.y);
        }

        for (const [side, ys] of sides) {
            assert.equal(new Set(ys).size, ys.length, `seed ${seed}: the ends at ${side} should be apart`);
        }
    }
});

test("route paths end with a straight stretch for the arrow of an edge", () => {
    const arrival = center => ({ center, radius: 50, run: 70 });
    const to = { x: 300, y: 100 };

    assert.equal(buildRoutePath([{ x: 0, y: 0 }, to], arrival(to)), "M0,0L91,0C104.26,0 115,10.74 115,24L115,76C115,89.26 125.74,100 139,100L300,100");
    // Away from the middle of a resource the border is reached sooner, so the end moves back for the arrow to reach it.
    assert.equal(buildRoutePath([{ x: 0, y: 0 }, to], arrival({ x: 300, y: 70 })), "M0,0L96,0C109.26,0 120,10.74 120,24L120,76C120,89.26 130.74,100 144,100L310,100");
    // A route that runs back against the layers enters from the other side.
    assert.equal(buildRoutePath([{ x: 300, y: 0 }, { x: 0, y: 100 }], arrival({ x: 0, y: 100 })), "M300,0L209,0C195.74,0 185,10.74 185,24L185,76C185,89.26 174.26,100 161,100L0,100");
    // A route with no room across goes straight down.
    assert.equal(buildRoutePath([{ x: 0, y: 0 }, { x: 0, y: 40 }], arrival({ x: 0, y: 40 })), "M0,0L0,40");
    assert.equal(buildRoutePath([], arrival(to)), "");
});

test("a route ends at the side of a square resource, and at its round corner away from the middle", () => {
    const to = { x: 300, y: 0 };
    const arrival = offset => ({ center: { x: 300, y: -offset }, radius: 50, cornerRadius: 20, run: 10, inset: 0 });

    // Within the straight part of the side, the side is half the size from the middle.
    assert.equal(buildRoutePath([{ x: 0, y: 0 }, to], arrival(30)), "M0,0L250,0");
    // Further out, the corner curves back: 10 into a corner of radius 20 is √300 out from where it starts.
    assert.equal(buildRoutePath([{ x: 0, y: 0 }, to], arrival(40)), `M0,0L${Math.round((300 - 30 - Math.sqrt(300)) * 100) / 100},0`);
});
test("a route that draws its own arrow ends where the arrow starts", () => {
    const to = { x: 300, y: 0 };
    const arrival = { center: to, radius: 50, run: 10, inset: 11 };

    assert.equal(buildRoutePath([{ x: 0, y: 0 }, to], arrival), "M0,0L239,0");
});
