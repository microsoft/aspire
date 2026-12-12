// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

import assert from "node:assert/strict";
import { test } from "node:test";
import {
    flowLaneOffset,
    getDirectFlowLine,
    getFlowDotWidth,
    getFlowKey,
    getFlowLineWidth,
    getFlowPillWidth,
    getFlowRouteId
} from "../../../src/Aspire.Dashboard/wwwroot/js/app-resourcegraph-flow.js";

test("an edge is identified by its direction, and so is its route", () => {
    assert.notEqual(getFlowKey("a", "b"), getFlowKey("b", "a"));
    assert.notEqual(getFlowKey("a-b", "c"), getFlowKey("a", "b-c"));
    assert.notEqual(getFlowRouteId("a", "b"), getFlowKey("a", "b"));
    // The IDs of links are the names of the resources joined with a dash.
    assert.ok(!getFlowRouteId("a", "b").includes("a-b"));
});

test("busier edges are thicker, within bounds that keep them drawable", () => {
    const widths = [0, 0.5, 1, 10, 60, 600, 100000].map(getFlowLineWidth);

    for (let i = 1; i < widths.length; i++) {
        assert.ok(widths[i] >= widths[i - 1], `${widths[i]} follows ${widths[i - 1]}`);
    }
    assert.equal(widths[0], 1.5);
    assert.equal(widths.at(-1), 6);
    // Ten times the traffic doesn't take ten times the room.
    assert.ok(getFlowLineWidth(100) - getFlowLineWidth(10) < 3);
});

test("edges without usable traffic are drawn as thin as the quietest edge", () => {
    for (const callsPerMinute of [undefined, null, NaN, -5, Infinity]) {
        assert.equal(getFlowLineWidth(callsPerMinute), 1.5);
    }
});

test("the dots that run along a busy edge are narrower than the edge, and a quiet edge still gets visible dots", () => {
    // Narrower dots read as traffic inside the line. Dots as wide as the line would read as gaps in it.
    for (const callsPerMinute of [10, 60, 1000]) {
        assert.ok(getFlowDotWidth(callsPerMinute) < getFlowLineWidth(callsPerMinute));
    }
    assert.equal(getFlowDotWidth(0), 2);
    assert.ok(getFlowDotWidth(1000) > getFlowDotWidth(1));
});

test("a latency label gets a pill as wide as its text, but not narrower than a minimum", () => {
    assert.equal(getFlowPillWidth("1ms"), 34);
    assert.ok(getFlowPillWidth("1.23s") > getFlowPillWidth("42ms"));
    assert.ok(getFlowPillWidth("1h 20m") > getFlowPillWidth("1.23s"));
    assert.equal(getFlowPillWidth(""), 34);
    assert.equal(getFlowPillWidth(undefined), 34);
});

test("a direct line goes from the center of one resource to the other, with its label halfway between the two", () => {
    const line = getDirectFlowLine({ x: 0, y: 0 }, { x: 400, y: 0 }, 56, 56, 0, 40);

    assert.equal(line.path, "M0,0L400,0");
    assert.deepEqual(line.middle, { x: 200, y: 0 });
    assert.equal(line.canLabel, true);
});

test("the label of a direct line is in the middle of what the resources leave visible", () => {
    // A selected resource covers more of the line than the other.
    const line = getDirectFlowLine({ x: 0, y: 0 }, { x: 300, y: 400 }, 56, 67, 0, 40);

    // The line is 500 long, 56 are covered at the start and 67 at the end, which leaves 377. The middle of it is
    // 244.5 from the start, along (0.6, 0.8).
    assert.equal(line.path, "M0,0L300,400");
    assert.ok(Math.abs(line.middle.x - 146.7) < 0.001);
    assert.ok(Math.abs(line.middle.y - 195.6) < 0.001);
});

test("there is no room for a label between resources that are too close", () => {
    const tooClose = getDirectFlowLine({ x: 0, y: 0 }, { x: 150, y: 0 }, 56, 56, 0, 40);
    const justEnough = getDirectFlowLine({ x: 0, y: 0 }, { x: 164, y: 0 }, 56, 56, 0, 40);

    // 38 of the line are visible against 40 for the label and some clearance.
    assert.equal(tooClose.canLabel, false);
    assert.equal(justEnough.canLabel, true);
    // The line itself is still drawn.
    assert.equal(tooClose.path, "M0,0L150,0");
});

test("a lane is to the right of the way the line goes", () => {
    const rightward = getDirectFlowLine({ x: 0, y: 0 }, { x: 400, y: 0 }, 56, 56, flowLaneOffset, 40);
    const leftward = getDirectFlowLine({ x: 400, y: 0 }, { x: 0, y: 0 }, 56, 56, flowLaneOffset, 40);
    const downward = getDirectFlowLine({ x: 0, y: 0 }, { x: 0, y: 400 }, 56, 56, flowLaneOffset, 40);

    // Screen coordinates grow downward. Going right, the right is down.
    assert.equal(rightward.path, `M0,${flowLaneOffset}L400,${flowLaneOffset}`);
    assert.equal(leftward.path, `M400,${-flowLaneOffset}L0,${-flowLaneOffset}`);
    assert.equal(downward.path, `M${-flowLaneOffset},0L${-flowLaneOffset},400`);
    // The label moves with its line, so that the two labels of a pair don't overlap.
    assert.deepEqual(rightward.middle, { x: 200, y: flowLaneOffset });
    assert.deepEqual(leftward.middle, { x: 200, y: -flowLaneOffset });
});

test("resources in the same place have no line to draw", () => {
    const line = getDirectFlowLine({ x: 10, y: 20 }, { x: 10, y: 20 }, 56, 56, flowLaneOffset, 40);
    const unplaced = getDirectFlowLine({ x: NaN, y: NaN }, { x: 10, y: 20 }, 56, 56, 0, 40);

    for (const result of [line, unplaced]) {
        assert.equal(result.path, "");
        assert.equal(result.canLabel, false);
    }
});
