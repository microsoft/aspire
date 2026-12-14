// Layered ("hierarchical") layout for the resource graph.
//
// A resource references the resources it depends on, so the graph is a directed graph. This module arranges it in
// layers that follow those references, which is the arrangement dependency and service maps use to show what calls what:
//
//   1. Break cycles by reversing the edges that close them.
//   2. Put every resource in a layer, so that references point from the layer on the left to the one on the right.
//   3. Split edges that span several layers into chains of invisible routing vertices, so they can bend around the
//      resources between their ends instead of running through them.
//   4. Order the vertices of each layer to reduce edge crossings.
//   5. Place the layers from left to right and the vertices of each layer from top to bottom. The vertical
//      coordinates minimize the distance between connected vertices while keeping the footprints apart.
//   6. Stack the components that aren't connected to each other, and put the resources without any relationship in a
//      grid below them.
//
// assignRoutePorts then moves the ends of the edges that meet at a resource apart, assignRouteChannels gives the routes
// that cross the same gap between layers their own lanes, and buildRoutePath draws a route with right angles, so that
// the arrow at its end sits on a straight line.
//
// It has no DOM or D3 dependency so that it can be tested with node:test.

// The radius of the rounded corners of a route. A corner can only use half of the straight stretches on either side of it,
// so short stretches get tighter corners.
const cornerRadius = 24;
// Points closer in height than this are joined by a straight line instead of a turn.
const flatTolerance = 0.5;
// Points between the ends of a route that are closer in height than this to their neighbor are made level with it.
const stepTolerance = 16;
// Cubic Bézier control points this far along the tangents draw a quarter circle.
// See https://spencermortensen.com/articles/bezier-circle/
const arcControl = 0.5523;

const defaultOptions = {
    // Free space between the footprints of neighboring layers. Edge labels sit in it.
    layerSeparation: 130,
    // Free space between the footprints of neighbors in a layer.
    nodeSeparation: 28,
    // Spacing around routing vertices, which only carry a line.
    edgeSeparation: 18,
    componentSeparation: 90,
    // Distance between the two lines of resources that reference each other.
    pairOffset: 7,
    maxSweeps: 24,
    maxPlacementSweeps: 80
};

const defaultPortOptions = {
    // Distance between the ends of the edges that meet at the same side of a resource.
    portSpacing: 16,
    // How far from the center of a resource the outermost end can be.
    portExtent: 30
};

const defaultFootprint = 60;
const minimumNodeWeight = 1e-6;

/**
 * Arranges nodes in layers that follow the edges.
 *
 * @param {{ id: string, left?: number, right?: number, top?: number, bottom?: number }[]} nodes Each node's footprint is
 * the distance from its center to the sides of the area it occupies, label included.
 * @param {{ id: string, source: string, target: string }[]} edges Directed edges. Edges that refer to unknown nodes and
 * edges from a node to itself are ignored.
 * @param {Partial<typeof defaultOptions>} [options]
 * @returns {{
 *   nodes: Map<string, { x: number, y: number, layer: number }>,
 *   edges: Map<string, { points: { x: number, y: number }[], reversed: boolean }>,
 *   bounds: { minX: number, minY: number, maxX: number, maxY: number },
 *   layerCount: number }}
 * The nodes' centers and the points each edge passes through, from its source to its target. The layer of a node
 * without any edge is -1.
 */
export function computeLayeredLayout(nodes, edges, options) {
    const config = { ...defaultOptions, ...options };

    const nodeById = new Map();
    for (const node of nodes) {
        if (!nodeById.has(node.id)) {
            nodeById.set(node.id, {
                left: node.left ?? defaultFootprint,
                right: node.right ?? defaultFootprint,
                top: node.top ?? defaultFootprint,
                bottom: node.bottom ?? defaultFootprint
            });
        }
    }

    // Several edges between the same ordered pair of nodes share one route.
    const edgeEntries = new Map();
    for (const edge of edges) {
        if (edge.source === edge.target || !nodeById.has(edge.source) || !nodeById.has(edge.target)) {
            continue;
        }
        const key = `${edge.source}\u0000${edge.target}`;
        let entry = edgeEntries.get(key);
        if (!entry) {
            entry = { source: edge.source, target: edge.target, ids: [] };
            edgeEntries.set(key, entry);
        }
        entry.ids.push(edge.id);
    }

    const { components, isolated } = findComponents([...nodeById.keys()], [...edgeEntries.values()]);
    const layouts = components.map(component => layoutComponent(component, nodeById, config));

    const resultNodes = new Map();
    const resultEdges = new Map();

    // Stack the components from top to bottom, each starting at the first layer.
    let offset = 0;
    for (const layout of layouts) {
        for (const [id, position] of layout.nodes) {
            resultNodes.set(id, { x: position.x, y: position.y + offset, layer: position.layer });
        }
        for (const route of layout.routes) {
            const points = route.points.map(point => ({ x: point.x, y: point.y + offset }));
            for (const id of route.entry.ids) {
                resultEdges.set(id, { points, reversed: route.reversed });
            }
        }
        offset += layout.height + config.componentSeparation;
    }

    separateOpposingEdges(resultEdges, edgeEntries, config);

    const connectedBounds = getBounds(resultNodes, nodeById);
    placeIsolated(isolated, nodeById, resultNodes, connectedBounds, config);

    return {
        nodes: resultNodes,
        edges: resultEdges,
        bounds: getBounds(resultNodes, nodeById),
        layerCount: layouts.reduce((count, layout) => Math.max(count, layout.layerCount), 0)
    };
}

/**
 * Moves the ends of the edges that meet at the same side of a resource apart, so that each has its own course into and
 * out of the resource instead of all of them sharing the one through its center. Otherwise the lines pile up where they
 * meet a resource, and so do their arrow markers. The ends are ordered by where the rest of their edges are, so that
 * they don't cross. Edges between the same two resources in opposite directions end up side by side, like the lanes of
 * a road.
 *
 * @param {Map<string, { x: number, y: number }>} positions The centers of the resources.
 * @param {{ id: string, source: string, target: string }[]} edges
 * @param {Map<string, { points: { x: number, y: number }[], reversed: boolean }>} routes The routes of the layout.
 * @param {Partial<typeof defaultPortOptions>} [options]
 * @returns {Map<string, { points: { x: number, y: number }[], reversed: boolean }>}
 * The routes with their ends moved. Edges between the same two resources in the same direction still share a route.
 */
export function assignRoutePorts(positions, edges, routes, options) {
    const config = { ...defaultPortOptions, ...options };

    const entryById = new Map();
    const entries = new Map();
    for (const edge of edges) {
        const route = routes.get(edge.id);
        if (!route || route.points.length < 2 || !positions.has(edge.source) || !positions.has(edge.target)) {
            continue;
        }

        const key = `${edge.source}\u0000${edge.target}`;
        let entry = entries.get(key);
        if (!entry) {
            entry = { key, source: edge.source, target: edge.target, points: route.points, startOffset: 0, endOffset: 0 };
            entries.set(key, entry);
        }
        entryById.set(edge.id, entry);
    }

    // An end belongs to the side of the resource that the rest of its edge is on.
    const groups = new Map();
    const addEnd = (resource, side, neighborY, entry, isStart) => {
        const groupKey = `${resource}\u0000${side}`;
        let group = groups.get(groupKey);
        if (!group) {
            group = [];
            groups.set(groupKey, group);
        }
        group.push({ entry, isStart, neighborY });
    };
    for (const entry of entries.values()) {
        const { points } = entry;
        const last = points.length - 1;
        addEnd(entry.source, points[1].x >= points[0].x ? "right" : "left", points[1].y, entry, true);
        addEnd(entry.target, points[last - 1].x <= points[last].x ? "left" : "right", points[last - 1].y, entry, false);
    }

    for (const group of groups.values()) {
        // The key settles edges that run side by side, so that they keep their order at both of their resources.
        group.sort((a, b) => a.neighborY - b.neighborY || compareText(a.entry.key, b.entry.key));
        const spacing = group.length > 1 ? Math.min(config.portSpacing, (2 * config.portExtent) / (group.length - 1)) : 0;
        group.forEach((end, index) => {
            const offset = (index - (group.length - 1) / 2) * spacing;
            if (end.isStart) {
                end.entry.startOffset = offset;
            } else {
                end.entry.endOffset = offset;
            }
        });
    }

    const moved = new Map();
    const result = new Map();
    for (const [id, route] of routes) {
        const entry = entryById.get(id);
        if (!entry) {
            result.set(id, route);
            continue;
        }

        let points = moved.get(entry);
        if (!points) {
            points = entry.points.map(point => ({ x: point.x, y: point.y }));
            points[0].y = positions.get(entry.source).y + entry.startOffset;
            points[points.length - 1].y = positions.get(entry.target).y + entry.endOffset;
            moved.set(entry, points);
        }
        result.set(id, { points, reversed: route.reversed });
    }
    return result;
}

/**
 * Gives every vertical stretch of the routes that cross the same gap between two layers its own lane. Routes are drawn
 * with right angles: they leave a point horizontally, turn to run vertically to the height of the next point and turn
 * again to enter it horizontally. Without lanes, all the routes crossing a gap would run vertically along its middle,
 * on top of each other. Stretches that start higher and go down are further right, and stretches that go up are left
 * of those, which keeps most of them from crossing each other's horizontal stretches. Routes that follow the same
 * points, such as a reference and the calls along it, share a lane.
 *
 * @param {Map<string, { points: { x: number, y: number }[], reversed: boolean }>} routes
 * @param {{ laneSpacing?: number, laneExtent?: number }} [options] The distance between lanes and how far from the middle
 * of a gap the outermost lane can be.
 * @returns {Map<string, { points: { x: number, y: number }[], reversed: boolean, bends: (number | undefined)[] }>}
 * The routes with the x of the vertical stretch between every point and the next. Horizontal segments have none.
 */
export function assignRouteChannels(routes, options) {
    const laneSpacing = options?.laneSpacing ?? 10;
    const laneExtent = options?.laneExtent ?? 40;

    const gaps = new Map();
    const bendsById = new Map();
    const straightened = new Map();
    for (const [id, route] of routes) {
        let points = straightened.get(route.points);
        if (!points) {
            points = straightenRoute(route.points);
            straightened.set(route.points, points);
        }
        const bends = new Array(Math.max(0, points.length - 1)).fill(undefined);
        bendsById.set(id, { points, bends });
        for (let i = 1; i < points.length; i++) {
            const from = points[i - 1];
            const to = points[i];
            if (Math.abs(to.y - from.y) < flatTolerance) {
                continue;
            }

            // Lanes are about where lines are drawn, not which way they go, so every stretch is ordered left to right.
            const [left, right] = from.x <= to.x ? [from, to] : [to, from];
            const gapKey = `${round(left.x)}|${round(right.x)}`;
            let gap = gaps.get(gapKey);
            if (!gap) {
                gap = { middle: (left.x + right.x) / 2, segments: new Map() };
                gaps.set(gapKey, gap);
            }
            const segmentKey = `${round(left.y)}|${round(right.y)}`;
            let segment = gap.segments.get(segmentKey);
            if (!segment) {
                segment = { left, right, users: [] };
                gap.segments.set(segmentKey, segment);
            }
            segment.users.push({ bends, index: i - 1 });
        }
    }

    for (const gap of gaps.values()) {
        const segments = [...gap.segments.values()];
        const ups = segments.filter(segment => segment.right.y < segment.left.y).sort((a, b) => a.left.y - b.left.y || a.right.y - b.right.y);
        const downs = segments.filter(segment => segment.right.y > segment.left.y).sort((a, b) => b.left.y - a.left.y || b.right.y - a.right.y);
        const lanes = [...ups, ...downs];
        const spacing = lanes.length > 1 ? Math.min(laneSpacing, (2 * laneExtent) / (lanes.length - 1)) : 0;
        lanes.forEach((segment, index) => {
            const x = gap.middle + (index - (lanes.length - 1) / 2) * spacing;
            for (const { bends, index: segmentIndex } of segment.users) {
                bends[segmentIndex] = x;
            }
        });
    }

    const result = new Map();
    for (const [id, route] of routes) {
        const { points, bends } = bendsById.get(id);
        result.set(id, { ...route, points, bends });
    }
    return result;
}

// A route has a point in every layer it crosses. The points between its ends only carry the line, and the ends of a
// route are moved apart where they meet a resource, so a long route can step up and down by a few pixels from layer to
// layer. Drawn with right angles, every one of those steps would be a small zigzag. Points that are nearly level with
// their neighbor are made level with it instead. The ends stay where they are.
function straightenRoute(points) {
    const result = points.map(point => ({ x: point.x, y: point.y }));
    const last = result.length - 1;
    for (let i = 1; i < last; i++) {
        if (Math.abs(result[i].y - result[i - 1].y) < stepTolerance) {
            result[i].y = result[i - 1].y;
        }
    }
    for (let i = last - 1; i >= 1; i--) {
        if (Math.abs(result[i].y - result[i + 1].y) < stepTolerance) {
            result[i].y = result[i + 1].y;
        }
    }
    return result;
}

/**
 * How a route ends at a resource, which is a circle or a square with round corners.
 *
 * An arrow marker sits a fixed distance in front of the end of its path, which is the radius of the resource for the
 * arrow to land on its border. That only works if the path is straight there, so the path runs straight for the last
 * stretch. A route that draws its own arrow instead gives an `inset`: its path ends that far in front of the border,
 * where the arrow starts.
 *
 * @typedef {{ center: { x: number, y: number }, radius: number, cornerRadius?: number, run: number, inset?: number }} RouteArrival
 * `center` and `radius` are those of the resource: the radius of a circle, or half the size of a square, whose corners
 * are rounded with `cornerRadius`. `run` is how far the end of the route is straight, which must cover the radius and the
 * length of the arrow, or only the arrow with an inset.
 */

/**
 * Builds the SVG path of an edge. The path is drawn with right angles with rounded corners: it leaves every point
 * horizontally, runs vertically at the bend of its segment, and enters the next point horizontally. That is also how
 * arrows end up pointing straight into the resource they reference.
 *
 * @param {{ x: number, y: number }[]} points
 * @param {RouteArrival} [arrival] Gives the path a straight end that fits an arrow.
 * @param {(number | undefined)[]} [bends] The x of the vertical stretch of every segment, from assignRouteChannels. A
 * segment without one turns halfway between its points.
 */
export function buildRoutePath(points, arrival, bends) {
    const corners = getRouteCorners(points, arrival, bends);
    if (corners.length === 0) {
        return '';
    }

    let path = `M${round(corners[0].x)},${round(corners[0].y)}`;
    for (let i = 1; i < corners.length - 1; i++) {
        const previous = corners[i - 1];
        const corner = corners[i];
        const next = corners[i + 1];
        const before = Math.hypot(corner.x - previous.x, corner.y - previous.y);
        const after = Math.hypot(next.x - corner.x, next.y - corner.y);
        // Each corner can use up to half of the stretches on either side of it, so that neighboring corners never overlap.
        const radius = Math.min(cornerRadius, before / 2, after / 2);
        if (radius <= 0) {
            path += `L${round(corner.x)},${round(corner.y)}`;
            continue;
        }
        const start = { x: corner.x - (corner.x - previous.x) / before * radius, y: corner.y - (corner.y - previous.y) / before * radius };
        const end = { x: corner.x + (next.x - corner.x) / after * radius, y: corner.y + (next.y - corner.y) / after * radius };
        // Round the corner with a quarter circle: its control points are on the two stretches, the same fraction of
        // the radius from where the curve starts and ends.
        const control1 = { x: start.x + (corner.x - start.x) * arcControl, y: start.y + (corner.y - start.y) * arcControl };
        const control2 = { x: end.x + (corner.x - end.x) * arcControl, y: end.y + (corner.y - end.y) * arcControl };
        path += `L${round(start.x)},${round(start.y)}` +
            `C${round(control1.x)},${round(control1.y)} ${round(control2.x)},${round(control2.y)} ${round(end.x)},${round(end.y)}`;
    }
    if (corners.length > 1) {
        const last = corners[corners.length - 1];
        path += `L${round(last.x)},${round(last.y)}`;
    }
    return path;
}

/**
 * Gets the places along a route where its label can go, best first. They are spread along the part of the route that
 * isn't under its resources, starting with the middle. The places on horizontal stretches come first: a label on a
 * vertical stretch would cover the lanes beside it.
 *
 * @param {{ x: number, y: number }[]} points
 * @param {RouteArrival} arrival The arrival the route is drawn with.
 * @param {(number | undefined)[] | undefined} bends The bends the route is drawn with.
 * @param {number} start How much of the start of the route the resource it leaves covers.
 * @param {number[]} fractions Where along the visible part of the route, from 0 to 1, best first.
 * @returns {{ x: number, y: number }[]}
 */
export function getRouteLabelPoints(points, arrival, bends, start, fractions) {
    const corners = getRouteCorners(points, arrival, bends);
    const stretches = [];
    let total = 0;
    for (let i = 1; i < corners.length; i++) {
        const length = Math.hypot(corners[i].x - corners[i - 1].x, corners[i].y - corners[i - 1].y);
        stretches.push({ from: corners[i - 1], to: corners[i], offset: total, length });
        total += length;
    }
    if (stretches.length === 0) {
        return [];
    }

    const visibleStart = Math.min(start, total);
    const candidates = fractions.map((fraction, order) => {
        const distance = visibleStart + (total - visibleStart) * fraction;
        const stretch = stretches.find(candidate => distance <= candidate.offset + candidate.length) ?? stretches[stretches.length - 1];
        const t = stretch.length === 0 ? 0 : (distance - stretch.offset) / stretch.length;
        return {
            point: { x: stretch.from.x + (stretch.to.x - stretch.from.x) * t, y: stretch.from.y + (stretch.to.y - stretch.from.y) * t },
            horizontal: Math.abs(stretch.to.y - stretch.from.y) < flatTolerance,
            order
        };
    });
    candidates.sort((a, b) => Number(b.horizontal) - Number(a.horizontal) || a.order - b.order);
    return candidates.map(candidate => candidate.point);
}

/**
 * Where the tip of an arrow goes that a route draws itself, at the end of a path built with an `inset` arrival. The path
 * enters the resource horizontally, so the arrow points straight left or right.
 *
 * @param {{ x: number, y: number }[]} points
 * @param {RouteArrival} arrival
 * @param {number} arrowLength
 * @returns {{ x: number, y: number, angle: number } | null}
 */
export function getRouteArrow(points, arrival, arrowLength) {
    if (points.length < 2) {
        return null;
    }

    const from = points[points.length - 2];
    const to = points[points.length - 1];
    const { end } = getArrival(from, to, arrival);
    const direction = to.x < from.x ? -1 : 1;
    return { x: end.x + direction * arrowLength, y: end.y, angle: direction > 0 ? 0 : 180 };
}

// The points a route turns at, from its start to its end, without the rounding of its corners.
function getRouteCorners(points, arrival, bends) {
    if (points.length === 0) {
        return [];
    }

    const corners = [{ x: points[0].x, y: points[0].y }];
    const add = point => {
        const last = corners[corners.length - 1];
        if (Math.abs(point.x - last.x) <= 1e-6 && Math.abs(point.y - last.y) <= 1e-6) {
            return;
        }
        // A point on the line through the last two isn't a corner. Extend the line instead.
        const previous = corners[corners.length - 2];
        if (previous && Math.abs((last.x - previous.x) * (point.y - last.y) - (last.y - previous.y) * (point.x - last.x)) <= 1e-6 &&
            (last.x - previous.x) * (point.x - last.x) + (last.y - previous.y) * (point.y - last.y) > 0) {
            corners[corners.length - 1] = { x: point.x, y: point.y };
            return;
        }
        corners.push({ x: point.x, y: point.y });
    };
    for (let i = 1; i < points.length; i++) {
        const from = points[i - 1];
        let to = points[i];
        let end = null;
        if (arrival && i === points.length - 1) {
            ({ end, entry: to } = getArrival(from, to, arrival));
        }

        if (Math.abs(to.y - from.y) >= flatTolerance) {
            // The bend stays between the two points, and before the straight end that an arrow needs.
            const bend = bends?.[i - 1] ?? (from.x + to.x) / 2;
            const x = Math.min(Math.max(bend, Math.min(from.x, to.x)), Math.max(from.x, to.x));
            add({ x, y: from.y });
            add({ x, y: to.y });
        }
        add(to);
        if (end) {
            add(end);
        }
    }
    return corners;
}

// Where the path of the last segment of a route ends and where it turns straight.
function getArrival(from, to, arrival) {
    const direction = to.x < from.x ? -1 : 1;
    // The path enters horizontally, so away from the center line it can meet the border of the resource sooner than
    // its radius from the center. Move the end back so that the arrow lands on the border.
    const shift = arrival.radius - getHorizontalBorderDistance(arrival, to.y - arrival.center.y);
    let end = { x: to.x + direction * shift, y: to.y };
    if (arrival.inset !== undefined) {
        // End in front of the border instead of where a marker needs the path to end.
        end = { x: end.x - direction * (arrival.radius + arrival.inset), y: to.y };
    }
    // Leave the first half of the segment to the turn.
    const run = Math.min(arrival.run, Math.max(0, direction * (end.x - from.x)) / 2);
    return { end, entry: { x: end.x - direction * run, y: end.y } };
}

// How far from the center of a resource a horizontal line at the offset meets its border. A resource is a circle, or a
// square with round corners when the arrival has a corner radius.
function getHorizontalBorderDistance(arrival, offset) {
    const { radius, cornerRadius } = arrival;
    if (cornerRadius === undefined) {
        return Math.sqrt(Math.max(0, radius * radius - offset * offset));
    }

    // Along the straight part of a side, the border is the half size away. In a corner, it is on the corner's circle.
    const straight = radius - cornerRadius;
    const intoCorner = Math.abs(offset) - straight;
    return intoCorner <= 0 ? radius : straight + Math.sqrt(Math.max(0, cornerRadius * cornerRadius - intoCorner * intoCorner));
}

function compareText(a, b) {
    return a < b ? -1 : a > b ? 1 : 0;
}

function round(value) {
    return Math.round(value * 100) / 100;
}

function findComponents(ids, entries) {
    const parent = new Map(ids.map(id => [id, id]));
    const find = id => {
        let root = id;
        while (parent.get(root) !== root) {
            root = parent.get(root);
        }
        // Compress the path so later lookups stay short.
        while (parent.get(id) !== root) {
            const next = parent.get(id);
            parent.set(id, root);
            id = next;
        }
        return root;
    };
    const connected = new Set();
    for (const entry of entries) {
        connected.add(entry.source);
        connected.add(entry.target);
        const a = find(entry.source);
        const b = find(entry.target);
        if (a !== b) {
            parent.set(b, a);
        }
    }

    const byRoot = new Map();
    const isolated = [];
    for (const id of ids) {
        if (!connected.has(id)) {
            isolated.push(id);
            continue;
        }
        const root = find(id);
        if (!byRoot.has(root)) {
            byRoot.set(root, { ids: [], entries: [] });
        }
        byRoot.get(root).ids.push(id);
    }
    for (const entry of entries) {
        byRoot.get(find(entry.source)).entries.push(entry);
    }

    // Show the largest component first. Array.prototype.sort is stable, so equal sizes keep the input order.
    const components = [...byRoot.values()].sort((a, b) => b.ids.length - a.ids.length);
    return { components, isolated };
}

function layoutComponent(component, nodeById, config) {
    const ids = component.ids;
    const count = ids.length;
    const indexById = new Map(ids.map((id, index) => [id, index]));
    const entries = component.entries;
    const sources = entries.map(entry => indexById.get(entry.source));
    const targets = entries.map(entry => indexById.get(entry.target));

    // Cycles would make layers impossible, so edges that close one point the other way for layering. They keep their
    // original direction when they are drawn.
    const reversed = findBackEdges(count, sources, targets);
    const dagIndexByKey = new Map();
    const dagFrom = [];
    const dagTo = [];
    const entryDag = [];
    entries.forEach((_, i) => {
        const from = reversed.has(i) ? targets[i] : sources[i];
        const to = reversed.has(i) ? sources[i] : targets[i];
        const key = from * count + to;
        let dag = dagIndexByKey.get(key);
        if (dag === undefined) {
            dag = dagFrom.length;
            dagIndexByKey.set(key, dag);
            dagFrom.push(from);
            dagTo.push(to);
        }
        entryDag.push(dag);
    });

    const layerOfNode = assignLayers(count, dagFrom, dagTo);
    const layered = buildLayeredGraph(count, layerOfNode, dagFrom, dagTo);
    const extents = ids.map(id => nodeById.get(id));

    const layers = orderVertices(layered, config.maxSweeps);
    const verticalPositions = placeVertically(layers, layered, extents, config);

    // Layers sit as close as their widest footprint allows, plus the separation that leaves room for labels.
    const layerPositions = [];
    let cursor = 0;
    for (const layer of layers) {
        let before = 0;
        let after = 0;
        for (const vertex of layer) {
            if (vertex < count) {
                before = Math.max(before, extents[vertex].left);
                after = Math.max(after, extents[vertex].right);
            }
        }
        cursor += before;
        layerPositions.push(cursor);
        cursor += after + config.layerSeparation;
    }

    let top = Infinity;
    let bottom = -Infinity;
    for (let vertex = 0; vertex < layered.vertexCount; vertex++) {
        top = Math.min(top, verticalPositions[vertex] - (vertex < count ? extents[vertex].top : 0));
        bottom = Math.max(bottom, verticalPositions[vertex] + (vertex < count ? extents[vertex].bottom : 0));
    }

    const getPoint = vertex => ({ x: layerPositions[layered.layerOf[vertex]], y: verticalPositions[vertex] - top });
    const nodes = new Map();
    ids.forEach((id, index) => {
        nodes.set(id, { layer: layered.layerOf[index], ...getPoint(index) });
    });

    const routes = entries.map((entry, i) => {
        const points = layered.chains[entryDag[i]].map(getPoint);
        // The chain follows the layering, which is against the edge when it was reversed to break a cycle.
        if (reversed.has(i)) {
            points.reverse();
        }
        return { entry, points, reversed: reversed.has(i) };
    });

    return { nodes, routes, layerCount: layers.length, height: bottom - top };
}

// Depth-first search finds the edges that point back to a vertex that is still being visited. Starting from the
// resources nothing references keeps them where they naturally belong: at the start of the layering.
function findBackEdges(count, sources, targets) {
    const outgoing = Array.from({ length: count }, () => []);
    const incomingCount = new Array(count).fill(0);
    for (let i = 0; i < sources.length; i++) {
        outgoing[sources[i]].push(i);
        incomingCount[targets[i]]++;
    }

    const roots = [];
    for (let vertex = 0; vertex < count; vertex++) {
        if (incomingCount[vertex] === 0) {
            roots.push(vertex);
        }
    }
    for (let vertex = 0; vertex < count; vertex++) {
        if (incomingCount[vertex] > 0) {
            roots.push(vertex);
        }
    }

    const state = new Array(count).fill(0); // 0 = not visited, 1 = being visited, 2 = done
    const back = new Set();
    for (const root of roots) {
        if (state[root] !== 0) {
            continue;
        }
        state[root] = 1;
        const stack = [{ vertex: root, next: 0 }];
        while (stack.length > 0) {
            const frame = stack[stack.length - 1];
            const edges = outgoing[frame.vertex];
            if (frame.next >= edges.length) {
                state[frame.vertex] = 2;
                stack.pop();
                continue;
            }
            const edge = edges[frame.next++];
            const target = targets[edge];
            if (state[target] === 1) {
                back.add(edge);
            } else if (state[target] === 0) {
                state[target] = 1;
                stack.push({ vertex: target, next: 0 });
            }
        }
    }
    return back;
}

// Longest-path layering: a vertex is one layer after the deepest vertex that points to it.
function assignLayers(count, from, to) {
    const successors = Array.from({ length: count }, () => []);
    const predecessors = Array.from({ length: count }, () => []);
    const remaining = new Array(count).fill(0);
    for (let i = 0; i < from.length; i++) {
        successors[from[i]].push(to[i]);
        predecessors[to[i]].push(from[i]);
        remaining[to[i]]++;
    }

    const layer = new Array(count).fill(0);
    const order = [];
    for (let vertex = 0; vertex < count; vertex++) {
        if (remaining[vertex] === 0) {
            order.push(vertex);
        }
    }
    for (let head = 0; head < order.length; head++) {
        const vertex = order[head];
        for (const next of successors[vertex]) {
            layer[next] = Math.max(layer[next], layer[vertex] + 1);
            if (--remaining[next] === 0) {
                order.push(next);
            }
        }
    }

    // A vertex nothing points to would otherwise stay in the first layer and stretch its edges across the graph.
    // Moving it next to what it references keeps those edges short.
    for (const vertex of order) {
        if (predecessors[vertex].length === 0 && successors[vertex].length > 0) {
            layer[vertex] = Math.min(...successors[vertex].map(next => layer[next])) - 1;
        }
    }

    const first = Math.min(...layer);
    return layer.map(value => value - first);
}

// Real nodes keep their index as vertex id. Every layer an edge crosses adds a routing vertex after them.
function buildLayeredGraph(count, layerOfNode, from, to) {
    const layerOf = layerOfNode.slice();
    const chains = [];
    for (let i = 0; i < from.length; i++) {
        const chain = [from[i]];
        for (let layer = layerOfNode[from[i]] + 1; layer < layerOfNode[to[i]]; layer++) {
            layerOf.push(layer);
            chain.push(layerOf.length - 1);
        }
        chain.push(to[i]);
        chains.push(chain);
    }

    const vertexCount = layerOf.length;
    const up = Array.from({ length: vertexCount }, () => []);
    const down = Array.from({ length: vertexCount }, () => []);
    for (const chain of chains) {
        for (let i = 1; i < chain.length; i++) {
            down[chain[i - 1]].push(chain[i]);
            up[chain[i]].push(chain[i - 1]);
        }
    }

    let layerCount = 0;
    for (const layer of layerOf) {
        layerCount = Math.max(layerCount, layer + 1);
    }
    return { count, vertexCount, layerCount, layerOf, chains, up, down };
}

function orderVertices(graph, maxSweeps) {
    const { vertexCount, layerCount, layerOf, up, down } = graph;

    // Depth-first from the vertices nothing points to keeps chains of references next to each other.
    let layers = Array.from({ length: layerCount }, () => []);
    const visited = new Array(vertexCount).fill(false);
    const starts = [];
    for (let vertex = 0; vertex < vertexCount; vertex++) {
        if (up[vertex].length === 0) {
            starts.push(vertex);
        }
    }
    starts.sort((a, b) => layerOf[a] - layerOf[b] || a - b);
    for (const start of starts) {
        const stack = [start];
        while (stack.length > 0) {
            const vertex = stack.pop();
            if (visited[vertex]) {
                continue;
            }
            visited[vertex] = true;
            layers[layerOf[vertex]].push(vertex);
            for (let i = down[vertex].length - 1; i >= 0; i--) {
                if (!visited[down[vertex][i]]) {
                    stack.push(down[vertex][i]);
                }
            }
        }
    }

    const positions = new Array(vertexCount);
    const updatePositions = layer => layer.forEach((vertex, index) => { positions[vertex] = index; });
    layers.forEach(updatePositions);

    let best = layers.map(layer => layer.slice());
    let bestCrossings = countCrossings(layers, down, positions);
    for (let sweep = 0; sweep < maxSweeps && bestCrossings > 0; sweep++) {
        if (sweep % 2 === 0) {
            for (let layer = 1; layer < layerCount; layer++) {
                sortByBarycenter(layers[layer], up, positions);
            }
        } else {
            for (let layer = layerCount - 2; layer >= 0; layer--) {
                sortByBarycenter(layers[layer], down, positions);
            }
        }
        for (const layer of layers) {
            transpose(layer, up, down, positions);
        }

        const crossings = countCrossings(layers, down, positions);
        if (crossings < bestCrossings) {
            bestCrossings = crossings;
            best = layers.map(layer => layer.slice());
        }
    }

    layers = best;
    layers.forEach(updatePositions);
    return layers;
}

function sortByBarycenter(layer, neighbors, positions) {
    const keyed = layer.map((vertex, index) => {
        const adjacent = neighbors[vertex];
        let barycenter = index;
        if (adjacent.length > 0) {
            let sum = 0;
            for (const other of adjacent) {
                sum += positions[other];
            }
            barycenter = sum / adjacent.length;
        }
        return { vertex, barycenter, index };
    });
    keyed.sort((a, b) => a.barycenter - b.barycenter || a.index - b.index);
    keyed.forEach(({ vertex }, index) => {
        layer[index] = vertex;
        positions[vertex] = index;
    });
}

// Swapping two neighbors only changes the crossings between the edges of those two vertices.
function transpose(layer, up, down, positions) {
    let improved = true;
    for (let pass = 0; improved && pass < 8; pass++) {
        improved = false;
        for (let i = 0; i + 1 < layer.length; i++) {
            const a = layer[i];
            const b = layer[i + 1];
            if (countPairCrossings(b, a, up, down, positions) < countPairCrossings(a, b, up, down, positions)) {
                layer[i] = b;
                layer[i + 1] = a;
                positions[b] = i;
                positions[a] = i + 1;
                improved = true;
            }
        }
    }
}

// The crossings between the edges of two vertices when the first is placed before the second.
function countPairCrossings(first, second, up, down, positions) {
    let crossings = 0;
    for (const a of up[first]) {
        for (const b of up[second]) {
            if (positions[a] > positions[b]) {
                crossings++;
            }
        }
    }
    for (const a of down[first]) {
        for (const b of down[second]) {
            if (positions[a] > positions[b]) {
                crossings++;
            }
        }
    }
    return crossings;
}

// Edges between two layers cross when their ends are in opposite order. Counting inversions with a Fenwick tree keeps
// this fast enough to run after every sweep.
function countCrossings(layers, down, positions) {
    let crossings = 0;
    for (let layer = 0; layer + 1 < layers.length; layer++) {
        const pairs = [];
        for (const vertex of layers[layer]) {
            for (const next of down[vertex]) {
                pairs.push([positions[vertex], positions[next]]);
            }
        }
        pairs.sort((a, b) => a[0] - b[0] || a[1] - b[1]);

        const size = layers[layer + 1].length;
        const tree = new Array(size + 1).fill(0);
        let inserted = 0;
        for (const [, lower] of pairs) {
            let notAfter = 0;
            for (let i = lower + 1; i > 0; i -= i & -i) {
                notAfter += tree[i];
            }
            crossings += inserted - notAfter;
            for (let i = lower + 1; i <= size; i += i & -i) {
                tree[i]++;
            }
            inserted++;
        }
    }
    return crossings;
}

// Places the vertices of every layer from top to bottom. Minimizing the squared distance between connected vertices
// keeps edges short and straight, and long edges straighter than short ones. The layers are solved one at a time with
// the others fixed. Within a layer the spacing is a chain of "at least this far apart" constraints, which isotonic
// regression solves exactly.
function placeVertically(layers, graph, extents, config) {
    const { count, vertexCount, up, down } = graph;
    const isRouting = vertex => vertex >= count;
    const before = vertex => isRouting(vertex) ? 0 : extents[vertex].top;
    const after = vertex => isRouting(vertex) ? 0 : extents[vertex].bottom;
    const weight = (a, b) => {
        const routing = (isRouting(a) ? 1 : 0) + (isRouting(b) ? 1 : 0);
        return routing === 2 ? 8 : routing === 1 ? 2 : 1;
    };

    const layerOffsets = layers.map(layer => {
        const offsets = [];
        let cursor = 0;
        for (let i = 0; i < layer.length; i++) {
            if (i > 0) {
                const separation = isRouting(layer[i - 1]) || isRouting(layer[i]) ? config.edgeSeparation : config.nodeSeparation;
                cursor += after(layer[i - 1]) + separation + before(layer[i]);
            } else {
                cursor += before(layer[i]);
            }
            offsets.push(cursor);
        }
        return offsets;
    });

    const positions = new Array(vertexCount).fill(0);
    layers.forEach((layer, layerIndex) => layer.forEach((vertex, i) => { positions[vertex] = layerOffsets[layerIndex][i]; }));

    const solve = layerIndex => {
        const layer = layers[layerIndex];
        const offsets = layerOffsets[layerIndex];
        const targets = [];
        const weights = [];
        for (let i = 0; i < layer.length; i++) {
            const vertex = layer[i];
            let total = 0;
            let sum = 0;
            for (const other of up[vertex]) {
                total += weight(vertex, other);
                sum += weight(vertex, other) * positions[other];
            }
            for (const other of down[vertex]) {
                total += weight(vertex, other);
                sum += weight(vertex, other) * positions[other];
            }
            // Without neighbors in other layers nothing pulls the vertex, so it stays where it is.
            targets.push((total === 0 ? positions[vertex] : sum / total) - offsets[i]);
            weights.push(total === 0 ? minimumNodeWeight : total);
        }

        const solved = isotonicRegression(targets, weights);
        let moved = 0;
        for (let i = 0; i < layer.length; i++) {
            const position = solved[i] + offsets[i];
            moved = Math.max(moved, Math.abs(position - positions[layer[i]]));
            positions[layer[i]] = position;
        }
        return moved;
    };

    for (let sweep = 0; sweep < config.maxPlacementSweeps; sweep++) {
        let moved = 0;
        if (sweep % 2 === 0) {
            for (let layer = 0; layer < layers.length; layer++) {
                moved = Math.max(moved, solve(layer));
            }
        } else {
            for (let layer = layers.length - 1; layer >= 0; layer--) {
                moved = Math.max(moved, solve(layer));
            }
        }
        if (moved < 0.05) {
            break;
        }
    }

    return positions;
}

// Pool adjacent violators: the closest non-decreasing sequence to the values, weighted by how much each one matters.
function isotonicRegression(values, weights) {
    const blocks = [];
    for (let i = 0; i < values.length; i++) {
        blocks.push({ weight: weights[i], mean: values[i], size: 1 });
        while (blocks.length > 1 && blocks[blocks.length - 2].mean > blocks[blocks.length - 1].mean) {
            const second = blocks.pop();
            const first = blocks.pop();
            const weight = first.weight + second.weight;
            blocks.push({
                weight,
                mean: (first.mean * first.weight + second.mean * second.weight) / weight,
                size: first.size + second.size
            });
        }
    }

    const result = [];
    for (const block of blocks) {
        for (let i = 0; i < block.size; i++) {
            result.push(block.mean);
        }
    }
    return result;
}

// Two resources that reference each other share the same route, so draw the two edges side by side. Each is offset to
// the right of its direction of travel, like the lanes of a road. Screen coordinates grow downward, so that is +y when an
// edge follows the layers and -y when it runs back against them.
function separateOpposingEdges(resultEdges, edgeEntries, config) {
    if (config.pairOffset === 0) {
        return;
    }

    for (const entry of edgeEntries.values()) {
        if (!edgeEntries.has(`${entry.target}\u0000${entry.source}`)) {
            continue;
        }
        const route = resultEdges.get(entry.ids[0]);
        if (!route) {
            continue;
        }

        const offset = (route.reversed ? -1 : 1) * config.pairOffset;
        const points = route.points.map(point => ({ x: point.x, y: point.y + offset }));
        for (const id of entry.ids) {
            resultEdges.set(id, { points, reversed: route.reversed });
        }
    }
}

// Resources with no relationships don't take part in the layering. A compact grid below the connected components keeps
// them from stretching the graph.
function placeIsolated(isolated, nodeById, resultNodes, connectedBounds, config) {
    if (isolated.length === 0) {
        return;
    }

    let cellWidth = 0;
    let cellHeight = 0;
    let maxLeft = 0;
    let maxTop = 0;
    for (const id of isolated) {
        const extents = nodeById.get(id);
        maxLeft = Math.max(maxLeft, extents.left);
        maxTop = Math.max(maxTop, extents.top);
        cellWidth = Math.max(cellWidth, extents.left + extents.right);
        cellHeight = Math.max(cellHeight, extents.top + extents.bottom);
    }
    cellWidth += config.nodeSeparation;
    cellHeight += config.nodeSeparation;

    const hasConnected = connectedBounds.maxX > connectedBounds.minX;
    let columns;
    if (hasConnected) {
        // Fill about the width the connected components already use.
        const fit = Math.floor((connectedBounds.maxX - connectedBounds.minX + config.nodeSeparation) / cellWidth);
        columns = Math.min(isolated.length, Math.max(fit, Math.ceil(Math.sqrt(isolated.length))));
    } else {
        // A landscape arrangement that is close to a typical window.
        columns = Math.min(isolated.length, Math.max(1, Math.ceil(Math.sqrt(isolated.length * 1.6 * cellHeight / cellWidth))));
    }

    const left = hasConnected ? connectedBounds.minX : 0;
    const top = hasConnected ? connectedBounds.maxY + config.componentSeparation : 0;
    isolated.forEach((id, index) => {
        resultNodes.set(id, {
            x: left + (index % columns) * cellWidth + maxLeft,
            y: top + Math.floor(index / columns) * cellHeight + maxTop,
            layer: -1
        });
    });
}

function getBounds(resultNodes, nodeById) {
    let minX = Infinity;
    let minY = Infinity;
    let maxX = -Infinity;
    let maxY = -Infinity;
    for (const [id, position] of resultNodes) {
        const extents = nodeById.get(id);
        minX = Math.min(minX, position.x - extents.left);
        maxX = Math.max(maxX, position.x + extents.right);
        minY = Math.min(minY, position.y - extents.top);
        maxY = Math.max(maxY, position.y + extents.bottom);
    }
    return resultNodes.size === 0 ? { minX: 0, minY: 0, maxX: 0, maxY: 0 } : { minX, minY, maxX, maxY };
}
