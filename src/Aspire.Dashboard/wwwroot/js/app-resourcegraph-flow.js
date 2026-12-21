// The calls between resources, drawn over the resource graph.
//
// Traces record which resource called which, how long it took and whether it failed. The graph draws that as an edge for
// every pair of resources that talk, with the latency on it. All edges are drawn alike; how busy an edge is shows in how
// fast light moves along it. This module has what can be worked out without the DOM or D3, so that it can be tested
// with node:test: how fast an edge moves, how wide its label is, where its label goes and the line it follows when the
// layered layout has no route for it.

// The label of an edge sits in a pill of this height.
export const flowPillHeight = 18;

// Resources that call each other get an edge each. Their lines run side by side, this far apart, so that their labels
// don't cover each other.
export const flowLaneOffset = 9;

// Every edge is drawn this thick, with an arrow of this size. Edges of different thicknesses look uneven next to each
// other, and the traffic of an edge is in its tooltip and its movement.
export const flowLineWidth = 2.5;
export const flowArrowSize = { length: 10, halfWidth: 5 };

const minimumPillWidth = 34;
const pillCharacterWidth = 6.6;
const pillPadding = 14;
const labelClearance = 12;
// The space kept around a label, so that the labels that don't overlap don't touch either.
const labelMargin = 4;
// How long the light takes to travel one length of its pattern along the quietest and the busiest edges, in seconds.
const slowestPulse = 3.2;
const fastestPulse = 0.8;

// An arrow sits this far in front of the resource it points at.
export const flowArrowClearance = 1;

// Where along the visible part of an edge its label may go, best first.
export const flowLabelFractions = [0.5, 0.4, 0.6, 0.3, 0.7, 0.2, 0.8];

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
 * How long, in seconds, the light that moves along an edge takes to travel one length of its pattern. Busier edges move
 * faster. The calls per minute grow over orders of magnitude, so the speed follows their logarithm. The duration is
 * rounded to a tenth of a second, so that small changes in traffic don't restart the animation.
 *
 * @param {number} callsPerMinute
 */
export function getFlowPulseDuration(callsPerMinute) {
    const rate = Number.isFinite(callsPerMinute) && callsPerMinute > 0 ? callsPerMinute : 0;
    const duration = slowestPulse - Math.log10(1 + rate) * 0.8;
    return Math.round(Math.min(slowestPulse, Math.max(fastestPulse, duration)) * 10) / 10;
}

/**
 * The outline of an arrow whose tip is at the origin and that points along +x. The arrow is moved and turned into place
 * with a transform.
 */
export function getFlowArrowPath() {
    return `M0,0L${-flowArrowSize.length},${-flowArrowSize.halfWidth}L${-flowArrowSize.length},${flowArrowSize.halfWidth}Z`;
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
 * The straight line an edge follows from the center of one resource to the other. Resources cover the ends of it, so the
 * label goes halfway along what is left. The line is moved to the right of its direction of travel, like the lanes of a
 * road, when the resources call each other. With an arrow, the line stops where the arrow starts, so that it doesn't
 * show around the arrow or past its tip.
 *
 * @param {{ x: number, y: number }} source
 * @param {{ x: number, y: number }} target
 * @param {number} sourceRadius How far the source covers the line from its center.
 * @param {number} targetRadius How far the target covers the line from its center.
 * @param {number} laneOffset
 * @param {number} labelWidth
 * @param {number} [arrowLength] The length of the arrow at the end of the line. Without one, the line ends at the center
 * of the target.
 * @returns {{ path: string, middle: { x: number, y: number }, candidates: { x: number, y: number }[], canLabel: boolean, arrow: { x: number, y: number, angle: number } | null }}
 * The path, the point the label is centered on, the places the label could go instead (the middle first), whether the
 * label has the room to be shown, and where the tip of the arrow is and which way it points, in degrees.
 */
export function getDirectFlowLine(source, target, sourceRadius, targetRadius, laneOffset, labelWidth, arrowLength = 0) {
    const dx = target.x - source.x;
    const dy = target.y - source.y;
    const length = Math.hypot(dx, dy);
    if (!Number.isFinite(length) || length === 0) {
        const middle = { x: source.x, y: source.y };
        return { path: "", middle, candidates: [middle], canLabel: false, arrow: null };
    }

    const unitX = dx / length;
    const unitY = dy / length;
    // Screen coordinates grow downward, so the right of a line that points right is down.
    const offsetX = -unitY * laneOffset;
    const offsetY = unitX * laneOffset;
    const getPoint = distance => ({ x: source.x + unitX * distance + offsetX, y: source.y + unitY * distance + offsetY });

    const tipDistance = length - targetRadius - flowArrowClearance;
    const end = arrowLength > 0 ? tipDistance - arrowLength : length;
    const visibleLength = length - sourceRadius - targetRadius - arrowLength;
    const middle = getPoint(sourceRadius + visibleLength / 2);
    const tip = getPoint(tipDistance);
    return {
        path: `M${roundCoordinate(source.x + offsetX)},${roundCoordinate(source.y + offsetY)}` +
            `L${roundCoordinate(source.x + unitX * end + offsetX)},${roundCoordinate(source.y + unitY * end + offsetY)}`,
        middle,
        candidates: flowLabelFractions.map(fraction => getPoint(sourceRadius + visibleLength * fraction)),
        canLabel: visibleLength >= labelWidth + labelClearance,
        arrow: { x: tip.x, y: tip.y, angle: Math.atan2(dy, dx) * 180 / Math.PI }
    };
}

/**
 * How far from the center of a resource a line in the direction meets its border. Resources are squares with round
 * corners: a line that leaves through a side meets it half the size away along the main axis, and one that leaves
 * through a corner meets the circle of that corner.
 *
 * @param {number} unitX The direction, as a unit vector.
 * @param {number} unitY
 * @param {number} halfSize Half the size of the square.
 * @param {number} cornerRadius
 */
export function getRoundedSquareDistance(unitX, unitY, halfSize, cornerRadius) {
    const x = Math.abs(unitX);
    const y = Math.abs(unitY);
    const toSide = halfSize / Math.max(x, y, Number.EPSILON);
    const straight = halfSize - cornerRadius;
    if (Math.min(x, y) * toSide <= straight) {
        return toSide;
    }

    // The line t * (x, y) meets the circle of radius cornerRadius around (straight, straight) where
    // t² - 2t(x + y)·straight + 2·straight² - cornerRadius² = 0. The far root is where it leaves the square.
    const along = (x + y) * straight;
    return along + Math.sqrt(Math.max(0, along * along - 2 * straight * straight + cornerRadius * cornerRadius));
}

/**
 * How far along the gradient of an edge a point is, from 0 at its start to 1 at its end. The border of an edge's label
 * takes the color the edge has there, so that the label is plainly the one of the line it sits on.
 *
 * @param {{ x: number, y: number }} point
 * @param {{ x: number, y: number }} start
 * @param {{ x: number, y: number }} end
 */
export function getGradientFraction(point, start, end) {
    const dx = end.x - start.x;
    const dy = end.y - start.y;
    const lengthSquared = dx * dx + dy * dy;
    if (!(lengthSquared > 0)) {
        return 0.5;
    }
    return Math.min(1, Math.max(0, ((point.x - start.x) * dx + (point.y - start.y) * dy) / lengthSquared));
}

/**
 * Chooses where the labels of the edges go, so that they don't cover each other or the resources. Each label has places
 * along its edge where it could go, best first. It takes the first of them that is clear, or the one that it overlaps
 * the least when none is. The labels are placed in the order they are given, so the same input always gets the same
 * placement and labels don't jump between refreshes.
 *
 * @param {{ key: string, width: number, height: number, candidates: { x: number, y: number }[] }[]} labels
 * @param {{ left: number, right: number, top: number, bottom: number }[]} obstacles
 * What labels should keep clear of: the resources and their names.
 * @returns {Map<string, { x: number, y: number }>} The center of every label that has a candidate.
 */
export function placeFlowLabels(labels, obstacles) {
    const placed = [];
    const result = new Map();
    for (const label of labels) {
        let best = null;
        let bestOverlap = Infinity;
        for (const candidate of label.candidates) {
            const box = {
                left: candidate.x - label.width / 2 - labelMargin,
                right: candidate.x + label.width / 2 + labelMargin,
                top: candidate.y - label.height / 2 - labelMargin,
                bottom: candidate.y + label.height / 2 + labelMargin
            };
            let overlap = 0;
            for (const other of placed) {
                overlap += getBoxOverlap(box, other);
            }
            for (const obstacle of obstacles) {
                overlap += getBoxOverlap(box, obstacle);
            }
            if (overlap < bestOverlap) {
                best = { candidate, box };
                bestOverlap = overlap;
                if (overlap === 0) {
                    break;
                }
            }
        }
        if (best) {
            placed.push(best.box);
            result.set(label.key, best.candidate);
        }
    }
    return result;
}

function getBoxOverlap(a, b) {
    const width = Math.min(a.right, b.right) - Math.max(a.left, b.left);
    const height = Math.min(a.bottom, b.bottom) - Math.max(a.top, b.top);
    return width > 0 && height > 0 ? width * height : 0;
}

function roundCoordinate(value) {
    return Math.round(value * 100) / 100;
}
