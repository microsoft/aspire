// The calls between resources, drawn over the resource graph.
//
// Traces record which resource called which, how long it took and whether it failed. The graph draws that as an edge for
// every pair of resources that talk, as thick as the traffic is busy, with the latency on it. This module has what can be
// worked out without the DOM or D3, so that it can be tested with node:test: how thick an edge is, how wide its label is
// and the line it follows when the layered layout has no route for it.

// The label of an edge sits in a pill of this height.
export const flowPillHeight = 18;

// Resources that call each other get an edge each. Their lines run side by side, this far apart, so that their labels
// don't cover each other.
export const flowLaneOffset = 9;

const thinnestLine = 1.5;
const thickestLine = 6;
const minimumDotWidth = 2;
const minimumPillWidth = 34;
const pillCharacterWidth = 6.6;
const pillPadding = 14;
const labelClearance = 12;

/**
 * Identifies the edge that goes from one resource to another.
 *
 * @param {string} source
 * @param {string} target
 */
export function getFlowKey(source, target) {
    return `${source}\u0000${target}`;
}

/**
 * The ID that the layered layout knows an edge by. It can't collide with the ID of a link, which has a dash.
 *
 * @param {string} source
 * @param {string} target
 */
export function getFlowRouteId(source, target) {
    return `flow\u0000${getFlowKey(source, target)}`;
}

/**
 * How thick to draw an edge. The calls per minute grow over orders of magnitude, so the thickness follows their logarithm,
 * from a hairline for a trickle to a bold line for a busy edge.
 *
 * @param {number} callsPerMinute
 */
export function getFlowLineWidth(callsPerMinute) {
    const rate = Number.isFinite(callsPerMinute) && callsPerMinute > 0 ? callsPerMinute : 0;
    return Math.min(thickestLine, thinnestLine + Math.log10(1 + rate) * 2.2);
}

/**
 * How thick to draw the dots that run along a busy edge. They are narrower than the edge, so that they read as traffic
 * moving inside the line rather than as gaps in it.
 *
 * @param {number} callsPerMinute
 */
export function getFlowDotWidth(callsPerMinute) {
    return Math.max(minimumDotWidth, getFlowLineWidth(callsPerMinute) * 0.45);
}

/**
 * The width of the pill that holds a label. Labels are short and mostly digits, so their length stands in for measuring them.
 *
 * @param {string} label
 */
export function getFlowPillWidth(label) {
    return Math.max(minimumPillWidth, (label?.length ?? 0) * pillCharacterWidth + pillPadding);
}

/**
 * The straight line an edge follows from the center of one resource to the center of the other. Resources cover the ends
 * of it, so the label goes halfway along what is left. The line is moved to the right of its direction of travel, like the
 * lanes of a road, when the resources call each other.
 *
 * @param {{ x: number, y: number }} source
 * @param {{ x: number, y: number }} target
 * @param {number} sourceRadius How far the source covers the line from its center.
 * @param {number} targetRadius How far the target covers the line from its center.
 * @param {number} laneOffset
 * @param {number} labelWidth
 * @returns {{ path: string, middle: { x: number, y: number }, canLabel: boolean }}
 * The path, the point the label is centered on, and whether the label has the room to be shown.
 */
export function getDirectFlowLine(source, target, sourceRadius, targetRadius, laneOffset, labelWidth) {
    const dx = target.x - source.x;
    const dy = target.y - source.y;
    const length = Math.hypot(dx, dy);
    if (!Number.isFinite(length) || length === 0) {
        return { path: "", middle: { x: source.x, y: source.y }, canLabel: false };
    }

    const unitX = dx / length;
    const unitY = dy / length;
    // Screen coordinates grow downward, so the right of a line that points right is down.
    const offsetX = -unitY * laneOffset;
    const offsetY = unitX * laneOffset;

    const visibleLength = length - sourceRadius - targetRadius;
    const distanceToMiddle = sourceRadius + visibleLength / 2;
    return {
        path: `M${roundCoordinate(source.x + offsetX)},${roundCoordinate(source.y + offsetY)}` +
            `L${roundCoordinate(target.x + offsetX)},${roundCoordinate(target.y + offsetY)}`,
        middle: {
            x: source.x + unitX * distanceToMiddle + offsetX,
            y: source.y + unitY * distanceToMiddle + offsetY
        },
        canLabel: visibleLength >= labelWidth + labelClearance
    };
}

function roundCoordinate(value) {
    return Math.round(value * 100) / 100;
}
