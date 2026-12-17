// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

import assert from "node:assert/strict";
import { test } from "node:test";
import {
    flowArrowClearance,
    flowLaneOffset,
    getDirectFlowLine,
    getFlowKey,
    getFlowPillWidth,
    getFlowPulseDuration,
    getFlowRouteId,
    getGradientFraction,
    getRoundedSquareDistance,
    placeFlowLabels
} from "../../../src/Aspire.Dashboard/wwwroot/js/app-resourcegraph-flow.js";

test("an edge is identified by its direction, and so is its route", () => {
    assert.notEqual(getFlowKey("a", "b"), getFlowKey("b", "a"));
    assert.notEqual(getFlowKey("a-b", "c"), getFlowKey("a", "b-c"));
    assert.notEqual(getFlowRouteId("a", "b"), getFlowKey("a", "b"));
    // The IDs of links are the names of the resources joined with a dash.
    assert.ok(!getFlowRouteId("a", "b").includes("a-b"));
});

test("busier edges move faster, within bounds that keep the movement readable", () => {
    const durations = [0, 0.5, 1, 10, 60, 600, 100000].map(getFlowPulseDuration);

    for (let i = 1; i < durations.length; i++) {
        assert.ok(durations[i] <= durations[i - 1], `${durations[i]} follows ${durations[i - 1]}`);
    }
    assert.equal(durations[0], 3.2);
    assert.equal(durations.at(-1), 0.8);
    // Small changes in traffic keep the same duration, so the animation doesn't restart on every refresh.
    assert.equal(getFlowPulseDuration(60), getFlowPulseDuration(61));
});

test("edges without usable traffic move as slowly as the quietest edge", () => {
    for (const callsPerMinute of [undefined, null, NaN, -5, Infinity]) {
        assert.equal(getFlowPulseDuration(callsPerMinute), 3.2);
    }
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

test("with an arrow, a direct line stops where the arrow starts, and the arrow ends in front of the target", () => {
    const line = getDirectFlowLine({ x: 0, y: 0 }, { x: 400, y: 0 }, 56, 56, 0, 40, 10);

    // The tip is the radius of the target and the clearance in front of its center, and the line ends an arrow before it.
    const tip = 400 - 56 - flowArrowClearance;
    assert.deepEqual(line.arrow, { x: tip, y: 0, angle: 0 });
    assert.equal(line.path, `M0,0L${tip - 10},0`);
    // The label is in the middle of what the resources and the arrow leave visible.
    assert.deepEqual(line.middle, { x: 56 + (400 - 56 - 56 - 10) / 2, y: 0 });
    assert.deepEqual(line.candidates[0], line.middle);
});

test("a label takes the middle of its edge when it is free, and slides along the edge when it isn't", () => {
    const candidates = [{ x: 0, y: 0 }, { x: -60, y: 0 }, { x: 60, y: 0 }];
    const placed = placeFlowLabels([
        { key: "a", width: 40, height: 18, candidates },
        { key: "b", width: 40, height: 18, candidates }
    ], []);

    assert.deepEqual(placed.get("a"), { x: 0, y: 0 });
    assert.deepEqual(placed.get("b"), { x: -60, y: 0 });
});

test("a label keeps clear of resources and their names", () => {
    const candidates = [{ x: 0, y: 0 }, { x: 100, y: 0 }, { x: 200, y: 0 }];
    const placed = placeFlowLabels([{ key: "a", width: 40, height: 18, candidates }], [
        { left: -56, right: 56, top: -56, bottom: 56 },
        { left: 80, right: 120, top: -10, bottom: 10 }
    ]);

    assert.deepEqual(placed.get("a"), { x: 200, y: 0 });
});

test("a label that can't be clear of everything takes the place it overlaps least", () => {
    const placed = placeFlowLabels([{ key: "a", width: 40, height: 18, candidates: [{ x: 0, y: 0 }, { x: 40, y: 0 }] }], [
        { left: -56, right: 56, top: -56, bottom: 56 }
    ]);

    assert.deepEqual(placed.get("a"), { x: 40, y: 0 });
});
test("a line leaves a resource through a side or, at an angle, through a round corner", () => {
    // Straight out of a side, the border is half the size away, also at a shallow angle.
    assert.equal(getRoundedSquareDistance(1, 0, 56, 25), 56);
    assert.equal(getRoundedSquareDistance(0, -1, 56, 25), 56);
    assert.ok(Math.abs(getRoundedSquareDistance(0.96, 0.28, 56, 25) - 56 / 0.96) < 1e-9);
    // Diagonally, the line meets the circle of the corner: 31·√2 to its center and then its radius.
    assert.ok(Math.abs(getRoundedSquareDistance(Math.SQRT1_2, Math.SQRT1_2, 56, 25) - (31 * Math.SQRT2 + 25)) < 1e-9);
    // Without round corners, a diagonal reaches the corner itself.
    assert.ok(Math.abs(getRoundedSquareDistance(-Math.SQRT1_2, Math.SQRT1_2, 56, 0) - 56 * Math.SQRT2) < 1e-9);
});

test("the gradient position of a point is how far along the gradient it is, within the gradient", () => {
    const start = { x: 0, y: 0 };
    const end = { x: 200, y: 0 };

    assert.equal(getGradientFraction({ x: 50, y: 30 }, start, end), 0.25);
    assert.equal(getGradientFraction({ x: -40, y: 0 }, start, end), 0);
    assert.equal(getGradientFraction({ x: 260, y: 0 }, start, end), 1);
    assert.equal(getGradientFraction({ x: 5, y: 5 }, start, start), 0.5);
});