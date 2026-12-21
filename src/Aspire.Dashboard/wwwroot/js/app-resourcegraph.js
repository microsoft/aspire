import './d3.v7.min.js'
import { attachResourceGraphGame } from './app-resourcegraph-game.js'
import { computeLayeredLayout, assignRouteChannels, assignRoutePorts, buildRoutePath, getRouteArrow, getRouteLabelPoints } from './app-resourcegraph-layout.js'
import {
    flowArrowClearance,
    flowArrowSize,
    flowLabelFractions,
    flowLaneOffset,
    flowLineWidth,
    flowPillHeight,
    getDirectFlowLine,
    getFlowArrowPath,
    getFlowKey,
    getFlowPulseDuration,
    getFlowPillWidth,
    getFlowRouteId,
    getGradientFraction,
    getRoundedSquareDistance,
    placeFlowLabels
} from './app-resourcegraph-flow.js'

// Like selection.attr(name, value), but only writes the attributes whose values change. Writing an attribute is
// observable even when its value stays the same, and the dashboard's tooltips close when an attribute of the element they
// point at, or of one of its ancestors, is written. The calls are refreshed every few seconds, usually unchanged, which
// would otherwise close their tooltips moments after they open. Adding a method to selections is how D3 is extended:
// https://d3js.org/d3-selection/selecting#selection
d3.selection.prototype.attrIfChanged = function (name, value) {
    return this.each(function (data, index, elements) {
        const next = typeof value === "function" ? value.call(this, data, index, elements) : value;
        if (next === null || next === undefined) {
            if (this.hasAttribute(name)) {
                this.removeAttribute(name);
            }
        } else if (this.getAttribute(name) !== String(next)) {
            this.setAttribute(name, next);
        }
    });
};

let resourceGraph = null;
const resourceNodeRadius = 53;
// Resources are squares with round corners, like the controls around the graph. resourceNodeRadius is half their size.
const resourceNodeCornerRadius = 22;
const resourceLinkMaskRadius = resourceNodeRadius + 3;
const selectedNodeScale = 1.2;
const selectedResourceLinkMaskRadius = resourceLinkMaskRadius * selectedNodeScale;
const menuCogRadius = 14;
const tagMenuCogYOffset = -5;
const tagMenuCogGap = 4;
const tagMenuBridgeOverlap = 4;
const tagBoundaryBasePadding = 24;
const tagBoundaryPaddingPerLevel = 28;
const tagGroupGap = 24;

// The tallest arrow marker and the gap in front of it. The last stretch of a route is straight for the radius of the
// resource it ends at plus this much, so that the arrow sits on the line.
const arrowRoom = 20;
// The ends of the calls that meet at a resource are further apart than those of links, because the calls are thicker
// and so are their arrows.
const flowPortOptions = { portSpacing: 22, portExtent: 36 };

const forceLayout = 'force';
const hierarchicalLayout = 'hierarchical';
const layoutTransitionDuration = 650;
// A layered layout is wider than a force-directed one, so it can be shrunk further before it stops being readable.
const minimumFitScale = 0.55;
const minimumHierarchicalFitScale = 0.45;

// layout is the arrangement to start with: 'hierarchical' for layers that follow the references, anything else for the
// force-directed arrangement.
export function initializeResourcesGraph(resourcesInterop, registrationId, graphIcons, enableTagSelection, layout) {
    resourceGraph?.dispose();
    const graph = new ResourceGraph(resourcesInterop, graphIcons, enableTagSelection, layout);
    graph.registrationId = registrationId;
    resourceGraph = graph;
    graph.resize();
    graph.watchFlowDetails();
    // Pages that don't offer the Aspire Outage game (the previous dashboard experience) pass no game strings. Don't
    // attach it there: besides the Play button, it would also take the O key from the dashboard's global shortcuts.
    if (graphIcons?.game) {
        attachResourceGraphGame(graph, graphIcons.game);
    }

    const observer = new ResizeObserver(function () {
        if (resourceGraph === graph) {
            graph.resize();
        }
    });

    // Observe the element the graph is drawn in rather than the page layout around it. Its size also changes when
    // the surrounding chrome changes (for example the previous experience's tab header wrapping) and when the graph is
    // shown or hidden.
    const viewport = graph.getViewportElement();
    if (viewport) {
        observer.observe(viewport);
    }
    graph.observers.push(observer);
}

// Navigation can initialize the next graph before the previous owner's asynchronous teardown reaches the browser.
export function disposeResourcesGraph(registrationId) {
    if (resourceGraph && resourceGraph.registrationId === registrationId) {
        resourceGraph.dispose();
        resourceGraph = null;
    }
}

export function updateResourcesGraph(resources) {
    if (resourceGraph) {
        resourceGraph.updateResources(resources);
    }
}

export function setResourcesGraphLayout(layout) {
    if (resourceGraph) {
        resourceGraph.setLayout(layout);
    }
}

// flow is the calls between the resources, summarized from traces: { edges, selectedSource, selectedTarget }. Without a
// flow (null) the graph only shows how the resources reference each other.
export function updateResourcesGraphFlow(flow) {
    if (resourceGraph) {
        resourceGraph.updateFlow(flow);
    }
}

export function updateResourcesGraphSelected(resourceName) {
    if (resourceGraph) {
        resourceGraph.switchTo(resourceName);
    }
}

export function updateResourcesGraphContextMenu(open) {
    if (resourceGraph) {
        resourceGraph.contextMenuChanged(open);
    }
}

class ResourceGraph {
    constructor(resourcesInterop, graphIcons, enableTagSelection, layout) {
        this.resources = [];
        this.resourcesInterop = resourcesInterop;
        this.enableTagSelection = enableTagSelection;
        this.layoutMode = layout === hierarchicalLayout ? hierarchicalLayout : forceLayout;
        // The points the hierarchical layout routes each link through, by link ID.
        this.routes = new Map();
        this.routeBounds = null;
        this.layoutNeedsMeasurement = false;
        this.layoutAnimation = null;
        // The calls between the resources, and what is drawn for them.
        this.flow = null;
        this.flowEdges = [];
        // The pairs of resources that have had calls since the flow was shown. The layered layout makes room for these
        // as well as for the links, and keeps making room when the calls stop, so that it doesn't rearrange itself every
        // time a quiet edge wakes up.
        this.flowPairs = new Map();
        this.flowedLinkKeys = new Set();
        this.flowFocus = new Set();
        // The call whose line or label is under the pointer.
        this.flowHoverKey = null;
        // The last known calls of every pair of resources that called each other in the current window. See
        // retainFlowEdges.
        this.retainedFlowEdges = new Map();
        this.retainedFlowWindow = undefined;

        // Static icon (SVG path + tooltip) shared by every node's context-menu affordance (cog).
        this.menuIcon = graphIcons ? graphIcons.menu : null;
        this.hiddenIcon = graphIcons ? graphIcons.hidden : null;

        // The observers that watch the page for this graph. See dispose.
        this.observers = [];

        this.nodes = [];
        this.links = [];
        this.tagGroups = [];
        this.tagLayouts = [];
        this.tagCollisionGroups = [];
        this.outerTagGroups = [];
        this.hasFitGraph = false;

        this.svg = d3.select('.resource-graph')
            .style('--resource-graph-selected-scale', String(selectedNodeScale));
        this.baseGroup = this.svg.append("g");

        // Enable zoom + pan
        // https://www.d3indepth.com/zoom-and-pan/
        // scaleExtent limits zoom to reasonable values
        this.zoom = d3.zoom().scaleExtent([0.2, 4]).on('zoom', (event) => {
            this.baseGroup.attr('transform', event.transform);
            this.positionFlowDetails();
        });
        this.svg.call(this.zoom).on('dblclick.zoom', null);

        // simulation setup with all forces
        this.linkForce = d3
            .forceLink()
            .id(function (link) { return link.id })
            .strength(1.0)
            .distance(function (link) {
                // adaptive distance: longer for highly connected nodes
                const sourceDegree = link.source.degree || 1;
                const targetDegree = link.target.degree || 1;
                const maxDegree = Math.max(sourceDegree, targetDegree);

                // scale distance with degree: 150 for low degree, up to 250 for high degree
                return Math.min(150 + (maxDegree * 10), 250);
            });

        this.simulation = d3
            .forceSimulation()
            .force('link', this.linkForce)
            .force('charge', d3.forceManyBody().strength(-800))
            .force("collide", d3.forceCollide(node => this.getCollisionRadius(node)).iterations(10))
            .force("x", d3.forceX().strength(0.2))
            .force("y", d3.forceY().strength(0.4))
            .force("center", d3.forceCenter().strength(0.01));

        // Drag start is trigger on mousedown from click.
        // Only change the state of the simulation when the drag event is triggered.
        var dragActive = false;
        var dragged = false;
        this.dragDrop = d3.drag().filter(event => !event.ctrlKey && !event.button && !this.draggingTagGroup).on('start', (event) => {
            dragActive = event.active;
            event.subject.fx = event.subject.x;
            event.subject.fy = event.subject.y;
        }).on('drag', (event) => {
            if (this.isHierarchical) {
                // Nothing pushes the other resources away in a layered layout. The dragged resource just follows the pointer.
                dragged = true;
                this.moveNode(event.subject, event.x, event.y);
                return;
            }
            if (!dragActive) {
                this.simulation.alphaTarget(0.1).restart();
                dragActive = true;
            }
            dragged = true;
            event.subject.fx = event.x;
            event.subject.fy = event.y;
        }).on('end', (event) => {
            if (dragged) {
                if (!this.isHierarchical) {
                    this.simulation.alphaTarget(0);
                }
                dragged = false;
            }
            event.subject.fx = null;
            event.subject.fy = null;
        });

        this.tagGroupDrag = d3.drag()
            // The label's own container moves with the tag. Measure pointer movement in graph coordinates instead.
            .container(() => this.baseGroup.node())
            .subject((event, group) => {
                // Don't let a second pointer move or release nodes already held by another drag.
                if (this.draggingTagGroup || this.nodes.some(node => node.fx != null || node.fy != null)) {
                    return null;
                }
                const { x, y } = event;
                return { x, y, members: group.nodes.map(node => ({ node, dx: node.x - x, dy: node.y - y })) };
            })
            .on("start", ({ subject }) => {
                this.draggingTagGroup = true;
                for (const { node } of subject.members) {
                    node.fx = node.x;
                    node.fy = node.y;
                }
            })
            .on("drag", ({ subject, x, y }) => {
                if (!subject.dragged && x === subject.x && y === subject.y) {
                    return;
                }
                if (!subject.dragged) {
                    subject.dragged = true;
                    this.simulation.alphaTarget(0.1).restart();
                }
                for (const { node, dx, dy } of subject.members) {
                    // Set the position as well as the pin so a quick mouseup before the next tick doesn't lose the move.
                    node.x = node.fx = x + dx;
                    node.y = node.fy = y + dy;
                    node.vx = node.vy = 0;
                }
            })
            .on("end", ({ subject }) => {
                this.draggingTagGroup = false;
                for (const { node } of subject.members) {
                    node.fx = node.fy = null;
                }
                if (subject.dragged) {
                    this.simulation.alphaTarget(0);
                }
            });

        var defs = this.svg.append("defs");
        const highlightedArrowSize = 15;
        this.createArrowMarker(defs, "arrow-normal", 10, resourceLinkMaskRadius, 0);
        this.createArrowMarker(defs, "arrow-highlight", highlightedArrowSize, resourceLinkMaskRadius, 1);
        this.createArrowMarker(defs, "arrow-highlight-expand", highlightedArrowSize, selectedResourceLinkMaskRadius, 1.8);
        // The calls are colored with gradients from the color of the caller to the color of the callee.
        this.flowGradientDefs = defs;
        this.flowGradientIds = new Map();
        this.nextFlowGradientId = 0;

        // Mask only links, including in the transparent gap just outside each node's border.
        this.linkMask = defs.append("mask")
            .attr("id", "resource-links-mask")
            .attr("maskUnits", "userSpaceOnUse")
            .attr("maskContentUnits", "userSpaceOnUse")
            .attr("mask-type", "luminance");
        this.linkMaskBackground = this.linkMask.append("rect").attr("fill", "white");

        // Replay the group fills in graph coordinates to preserve partial overlaps over any node background.
        const nodeTagTint = defs.append("pattern")
            .attr("id", "resource-node-tag-tint")
            .attr("patternUnits", "userSpaceOnUse")
            .attr("x", -resourceNodeRadius)
            .attr("y", -resourceNodeRadius)
            .attr("width", resourceNodeRadius * 2)
            .attr("height", resourceNodeRadius * 2);
        this.nodeBackgroundFills = nodeTagTint.append("g").attr("opacity", 0.5);

        const highlightTileSize = 17.5;
        var highlightedPattern = defs.append("pattern")
            .attr("id", "highlighted-pattern")
            .attr("patternUnits", "userSpaceOnUse")
            .attr("width", highlightTileSize)
            .attr("height", highlightTileSize)
            .attr("patternTransform", "rotate(45)");

        highlightedPattern
            .append("rect")
            .attr("x", "0")
            .attr("y", "0")
            .attr("width", highlightTileSize)
            .attr("height", highlightTileSize)
            .attr("fill", "var(--aspire-page-background)");

        highlightedPattern
            .append("line")
            .attr("x1", "0")
            .attr("y", "0")
            .attr("x2", "0")
            .attr("y2", highlightTileSize)
            .attr("stroke", "var(--resource-graph-secondary-hover-background)")
            .attr("stroke-width", "15");

        this.tagElementsG = this.baseGroup.append("g").attr("class", "resource-tag-groups").attr("pointer-events", "none");
        this.linkElementsG = this.baseGroup.append("g").attr("class", "links")
            .attr("mask", "url(#resource-links-mask)");
        // The layered layout draws its links as routed curves rather than the straight lines of the force-directed layout.
        this.routeElementsG = this.baseGroup.append("g").attr("class", "routes")
            .attr("mask", "url(#resource-links-mask)");
        // The calls paint over the links they follow. They are masked like the links, so they end at the resources.
        this.flowEdgesG = this.baseGroup.append("g").attr("class", "flow-edges")
            .attr("mask", "url(#resource-links-mask)");
        // Labels paint over links, but resource nodes still paint above both.
        this.tagControlsG = this.baseGroup.append("g").attr("class", "resource-tag-labels").attr("pointer-events", "none");
        // The latency of a call is not masked, so it stays in view where a route runs behind a resource.
        this.flowPillsG = this.baseGroup.append("g").attr("class", "flow-pills");
        this.nodeElementsG = this.baseGroup.append("g").attr("class", "nodes");
        // Selection updates can arrive before the first resource snapshot.
        this.linkElements = this.linkElementsG.selectAll(".resource-link");
        this.routeElements = this.routeElementsG.selectAll(".resource-link");
        this.flowEdgeElements = this.flowEdgesG.selectAll(".flow-edge");
        this.flowPillElements = this.flowPillsG.selectAll(".flow-pill");
        this.flowGradientElements = defs.selectAll("linearGradient.flow-gradient");
        this.nodeElements = this.nodeElementsG.selectAll(".resource-group");

        this.applyLayoutModeVisuals();
        this.initializeButtons();
    }

    get isHierarchical() {
        return this.layoutMode === hierarchicalLayout;
    }

    initializeButtons() {
        d3.select('.graph-zoom-in').on("click", () => this.zoomIn());
        d3.select('.graph-zoom-out').on("click", () => this.zoomOut());
        d3.select('.graph-reset').on("click", () => this.resetZoomAndPan());
    }

    resetZoomAndPan() {
        this.fitGraph(true);
    }

    // Returns false when the graph couldn't be measured, e.g. because it is hidden behind another tab. A layout that is
    // still being applied passes the bounds it is heading for, since the drawn graph isn't there yet.
    fitGraph(animate, targetBounds = null, duration = 300) {
        const bounds = targetBounds ?? this.baseGroup.node()?.getBBox();
        const viewport = this.getViewportSize();
        if (!bounds || !viewport || bounds.width <= 0 || bounds.height <= 0) {
            const selection = animate ? this.svg.transition().duration(duration) : this.svg;
            selection.call(this.zoom.transform, d3.zoomIdentity);
            return false;
        }

        const padding = 64;
        const availableWidth = Math.max(viewport.width - (padding * 2), 1);
        const availableHeight = Math.max(viewport.height - (padding * 2), 1);
        const fitScale = Math.min(availableWidth / bounds.width, availableHeight / bounds.height);
        // Avoid both extremes: don't enlarge a small graph, and don't reduce a large graph to an unreadable thumbnail.
        // Larger topologies can still be panned after reset.
        const scale = Math.min(Math.max(fitScale, this.isHierarchical ? minimumHierarchicalFitScale : minimumFitScale), 1);
        const centerX = bounds.x + (bounds.width / 2);
        const centerY = bounds.y + (bounds.height / 2);
        const transform = d3.zoomIdentity
            .translate(-centerX * scale, -centerY * scale)
            .scale(scale);

        const selection = animate ? this.svg.transition().duration(duration) : this.svg;
        selection.call(this.zoom.transform, transform);
        return true;
    }

    zoomIn() {
        this.svg.transition().call(this.zoom.scaleBy, 1.5);
    }

    zoomOut() {
        this.svg.transition().call(this.zoom.scaleBy, 2 / 3);
    }

    createArrowMarker(parent, id, size, targetMaskRadius, tipClearance) {
        const viewBoxSize = 10;
        const halfViewBoxSize = viewBoxSize / 2;
        // refX is in marker coordinates. Convert the desired distance behind the endpoint from graph units.
        const refX = viewBoxSize + (targetMaskRadius + tipClearance) * viewBoxSize / size;
        parent.append("marker")
            .attr("id", id)
            .attr("viewBox", `0 ${-halfViewBoxSize} ${viewBoxSize} ${viewBoxSize}`)
            .attr("refX", refX)
            .attr("refY", 0)
            .attr("markerWidth", size)
            .attr("markerHeight", size)
            .attr("orient", "auto")
            .attr("markerUnits", "userSpaceOnUse")
            .attr("class", id)
            .append("path")
            .attr("d", `M0,${-halfViewBoxSize}L${viewBoxSize},0L0,${halfViewBoxSize}`);
    }

    // The element the SVG is drawn in (.resource-graph-container). Every page that hosts the graph (the overview, the
    // /graph page and the previous experience's resources page) sizes the SVG with CSS to fill it, so its size is the
    // drawing area. A page that left the SVG sized by its viewBox would create a resize feedback loop here. Don't measure an ancestor such as
    // .resources-summary-layout: on the previous experience's page it also contains the tab header, so a viewBox built
    // from it is taller than the graph area and pushes the bottom-anchored graph controls out of view.
    getViewportElement() {
        return this.svg.node()?.parentElement ?? null;
    }

    getViewportSize() {
        const viewport = this.getViewportElement();
        if (!viewport || viewport.clientWidth <= 0 || viewport.clientHeight <= 0) {
            return null;
        }

        return { width: viewport.clientWidth, height: viewport.clientHeight };
    }

    resize() {
        // A hidden graph has no size. Keep the last viewBox until it is shown.
        const viewport = this.getViewportSize();
        if (!viewport) {
            return;
        }

        this.svg.attr("viewBox", [-viewport.width / 2, -viewport.height / 2, viewport.width, viewport.height]);
        if (this.tagGroups.length > 0) {
            this.measureTagControls();
            this.measureNodeBounds();
            this.onTick();
        }

        if (this.isHierarchical && this.layoutNeedsMeasurement && this.nodes.length > 0) {
            // The layers were arranged with estimated node sizes because the graph was hidden. Arrange them again with
            // the measured sizes.
            this.measureNodeBounds();
            this.hasFitGraph = false;
            this.applyHierarchicalLayout(false);
        }

        // Resources can arrive while the graph is hidden. Fit the new layout once it has a size.
        if (!this.hasFitGraph && this.nodes.length > 0) {
            this.hasFitGraph = this.fitGraph(false);
        }

        this.positionFlowDetails();
    }

    switchTo(resourceName) {
        this.selectedNode = this.nodes.find(node => node.id === resourceName);
        this.updateNodeHighlights(null);
    }

    resourceEqual(r1, r2) {
        if (r1.name !== r2.name) {
            return false;
        }
        if (r1.displayName !== r2.displayName) {
            return false;
        }
        if (r1.isHidden !== r2.isHidden) {
            return false;
        }
        if (!this.iconEqual(r1.resourceIcon, r2.resourceIcon)) {
            return false;
        }
        if (r1.referencedNames.length !== r2.referencedNames.length) {
            return false;
        }
        for (var i = 0; i < r1.referencedNames.length; i++) {
            if (r1.referencedNames[i] !== r2.referencedNames[i]) {
                return false;
            }
        }
        if (r1.tags.length !== r2.tags.length ||
            r1.tags.some((tag, index) => tag.name !== r2.tags[index].name || tag.color !== r2.tags[index].color)) {
            return false;
        }

        return true;
    }

    iconEqual(i1, i2) {
        if (i1.path !== i2.path) {
            return false;
        }
        if (i1.color !== i2.color) {
            return false;
        }
        if (i1.tooltip !== i2.tooltip) {
            return false;
        }

        return true;
    }

    resourcesChanged(existingResources, resourcesByName) {
        if (existingResources.length !== resourcesByName.size) {
            return true;
        }

        return existingResources.some(resource => {
            const updated = resourcesByName.get(resource.name);
            return !updated || !this.resourceEqual(resource, updated);
        });
    }

    updateNodes(newResources) {
        const existingNodes = this.nodes || []; // Ensure nodes is initialized
        const updatedNodes = [];
        let hasAddedNodes = false;

        const degreeMap = new Map(newResources.map(resource => [resource.name, 0]));
        for (const resource of newResources) {
            for (const refName of resource.referencedNames) {
                if (degreeMap.has(refName)) {
                    degreeMap.set(resource.name, degreeMap.get(resource.name) + 1);
                    degreeMap.set(refName, degreeMap.get(refName) + 1);
                }
            }
        }

        newResources.forEach(resource => {
            const existingNode = existingNodes.find(node => node.id === resource.name);
            const degree = degreeMap.get(resource.name);

            if (existingNode) {
                // D3 retains the drag subject until mouseup. Replacing it during a resource update interrupts the
                // drag and leaves the replacement pinned because only the original subject's fx/fy are cleared.
                updatedNodes.push(Object.assign(existingNode, {
                    label: resource.displayName,
                    endpointUrl: resource.endpointUrl,
                    endpointText: resource.endpointText,
                    resourceIcon: createIcon(resource.resourceIcon),
                    stateIcon: createIcon(resource.stateIcon),
                    isHidden: resource.isHidden,
                    tags: resource.tags,
                    degree: degree
                }));
            } else {
                hasAddedNodes = true;
                updatedNodes.push({
                    id: resource.name,
                    label: resource.displayName,
                    endpointUrl: resource.endpointUrl,
                    endpointText: resource.endpointText,
                    resourceIcon: createIcon(resource.resourceIcon),
                    stateIcon: createIcon(resource.stateIcon),
                    isHidden: resource.isHidden,
                    tags: resource.tags,
                    degree: degree
                });
            }
        });

        this.nodes = updatedNodes;
        return hasAddedNodes;

        function createIcon(resourceIcon) {
            return {
                path: resourceIcon.path,
                color: resourceIcon.color,
                tooltip: resourceIcon.tooltip
            };
        }
    }

    updateTagGroups() {
        const groups = new Map();
        for (const node of this.nodes) {
            node.tagKeys = new Set(node.tags.map(tag => tag.name.toUpperCase()));
            for (const tag of node.tags) {
                const key = tag.name.toUpperCase();
                if (!groups.has(key)) {
                    groups.set(key, { key, label: tag.name, color: tag.color, nodes: [] });
                }
                const members = groups.get(key).nodes;
                if (!members.includes(node)) {
                    members.push(node);
                }
            }
        }

        this.tagGroups = [...groups.values()].sort((a, b) => a.nodes.length - b.nodes.length || a.key.localeCompare(b.key));
        const layouts = new Map();
        for (let i = 0; i < this.tagGroups.length; i++) {
            const group = this.tagGroups[i];
            // Nested and identical memberships need separate outlines, not coincident paths.
            group.level = 0;
            for (const inner of this.tagGroups.slice(0, i)) {
                if (inner.nodes.every(node => node.tagKeys.has(group.key))) {
                    group.level = Math.max(group.level, inner.level + 1);
                }
            }
            const membership = JSON.stringify(group.nodes.map(node => node.id).sort());
            if (!layouts.has(membership)) {
                layouts.set(membership, { nodes: group.nodes });
            }
            group.anchor = layouts.get(membership);
        }

        // Keep overlapping groups adjacent around the circle. An alphabetical/size-only order can put two tags
        // of the same resource on opposite sides, stretching their boundaries across unrelated resources.
        const remaining = [...layouts.values()].reverse();
        const anchors = [];
        while (remaining.length) {
            let nextIndex = 0;
            let bestOverlap = -1;
            for (let i = 0; i < remaining.length; i++) {
                const overlap = anchors.length
                    ? remaining[i].nodes.filter(node => anchors[anchors.length - 1].nodes.includes(node)).length
                    : remaining[i].nodes.length;
                if (overlap > bestOverlap) {
                    bestOverlap = overlap;
                    nextIndex = i;
                }
            }
            anchors.push(remaining.splice(nextIndex, 1)[0]);
        }
        // Size the ring for the resources it holds, not the number of tags. Nested and overlapping tags
        // reuse the same space, and the hull collision force provides clearance where groups meet.
        const taggedNodeCount = this.nodes.filter(node => node.tagKeys.size !== 0).length;
        const radius = anchors.length <= 1 ? 0 : Math.max(200, 125 * Math.sqrt(taggedNodeCount));
        anchors.forEach((anchor, index) => {
            const angle = index * 2 * Math.PI / anchors.length - Math.PI / 2;
            anchor.x = Math.cos(angle) * radius;
            anchor.y = Math.sin(angle) * radius;
        });

        for (const node of this.nodes) {
            // A shared resource remains a single node. Pull it between its groups and include it in every boundary.
            // Coextensive tags share an anchor so adding an alias doesn't bias the layout.
            const targets = [...new Set(this.tagGroups.filter(group => node.tagKeys.has(group.key)).map(group => group.anchor))];
            node.tagAnchors = targets;
            node.tagX = targets.length ? d3.mean(targets, anchor => anchor.x) : 0;
            node.tagY = targets.length ? d3.mean(targets, anchor => anchor.y) : 0;
        }
        this.tagLayouts = [...new Set(this.tagGroups.map(group => group.anchor))];
        // Aliases share one collision envelope, using the outermost outline and its padding.
        const collisionLayouts = new Set();
        this.tagCollisionGroups = [...this.tagGroups].reverse().filter(group => {
            if (collisionLayouts.has(group.anchor)) {
                return false;
            }
            collisionLayouts.add(group.anchor);
            return true;
        });
        this.outerTagGroups = this.tagCollisionGroups.filter(a => !this.tagCollisionGroups.some(b =>
            a !== b && a.nodes.length < b.nodes.length && a.nodes.every(node => node.tagKeys.has(b.key))));
        // Isolated nodes have no links drawing them back toward the graph when tag hulls push them away.
        const getPositionStrength = node => (node.tagKeys.size || node.degree === 0) ? 0.03 : 0.005;
        this.simulation
            .force("x", d3.forceX(node => node.tagX).strength(groups.size ? getPositionStrength : 0.2))
            .force("y", d3.forceY(node => node.tagY).strength(groups.size ? getPositionStrength : 0.4))
            .force("tagSeparation", groups.size ? this.separateTagGroups : null)
            .force("untaggedRepulsion", groups.size ? this.repelUntaggedNodes : null)
            .force("tagCohesion", groups.size ? this.pullTagGroupsTogether : null);

        const paintOrder = [...this.tagGroups].reverse();
        this.tagElements = this.tagElementsG.selectAll(".resource-tag-boundary")
            .data(paintOrder, group => group.key)
            .join("path")
            .classed("resource-tag-boundary", true)
            .style("--tag-color", group => group.color);
        this.tagControls = this.tagControlsG.selectAll(".resource-tag-controls")
            .data(paintOrder, group => group.key)
            .join(enter => {
                const controls = enter.append("g").attr("class", "resource-tag-controls");
                controls.append("text").attr("class", "resource-tag-label");
                if (this.menuIcon) {
                    // Keep the hover bridge outside the button so it doesn't stretch the focus outline.
                    controls.append("rect")
                        .attr("class", "resource-tag-menu-bridge")
                        .attr("y", tagMenuCogYOffset - menuCogRadius)
                        .attr("width", tagMenuCogGap + tagMenuBridgeOverlap)
                        .attr("height", menuCogRadius * 2)
                        .attr("fill", "transparent");
                    this.appendMenuCog(controls, this.openTagContextMenu)
                        .classed("resource-tag-menu-cog", true);
                }
                return controls;
            });
        const tagLabels = this.tagControls.select("text")
            .text(group => group.label)
            .attr("pointer-events", "all")
            .call(this.tagGroupDrag)
            .on("mousedown touchstart", event => event.stopPropagation());
        this.tagControls
            .on("mouseenter", (event, group) => this.updateNodeHighlights(group.nodes, group.key))
            .on("mouseleave", this.unHoverNode);
        if (this.enableTagSelection) {
            tagLabels.on("click", this.selectTagGroup);
        }
        if (this.menuIcon) {
            const getTagMenuLabel = group => this.menuIcon.tagLabelFormat.split("{0}").join(group.label);
            this.tagControls.select(".resource-tag-menu-cog")
                .attr("aria-label", getTagMenuLabel)
                .attr("data-tooltip", getTagMenuLabel);
        }
        this.measureTagControls();
        if (this.tagGroups.length && document.fonts.status === "loading") {
            document.fonts.ready.then(() => {
                this.measureTagControls();
                this.positionTagControls();
            });
        }
        this.nodeTagElements = this.nodeBackgroundFills.selectAll("path")
            .data(paintOrder, group => group.key)
            .join("path")
            .classed("resource-tag-fill", true)
            .style("--tag-color", group => group.color);
        this.nodeElements.style("--resource-node-tag-tint", node => `url(#resource-node-tag-tint-${node.id})`);
    }

    measureTagControls() {
        const hasMenu = !!this.menuIcon;
        this.tagControls?.each(function (group) {
            const controls = d3.select(this);
            if (hasMenu) {
                const labelWidth = controls.select(".resource-tag-label").node().getComputedTextLength();
                const cogX = labelWidth + tagMenuCogGap + menuCogRadius;
                controls.select(".resource-tag-menu-cog").attr("transform", `translate(${cogX},${tagMenuCogYOffset})`);
                controls.select(".resource-tag-menu-bridge").attr("x", labelWidth);
            }
            const bounds = this.getBBox();
            if (bounds.width > 0 && bounds.height > 0) {
                group.controlBounds = bounds;
            }
        });
    }

    positionTagControls() {
        const placed = [];
        const gap = 8;
        this.tagControls?.attr("transform", group => {
            const [x, y] = group.labelAnchor;
            let labelY = y;
            if (group.controlBounds) {
                const bounds = group.controlBounds;
                const left = x + bounds.x;
                const right = left + bounds.width;
                let top = y + bounds.y;
                let bottom = top + bounds.height;

                // Leave labels on their own outlines unless the overlap covers at least half the smaller span
                // on both axes. Labels on neighboring outlines can graze without obscuring one another.
                const needsStacking = placed.some(other =>
                    Math.min(right, other.right) - Math.max(left, other.left) >= Math.min(bounds.width, other.right - other.left) / 2 &&
                    Math.min(bottom, other.bottom) - Math.max(top, other.top) >= Math.min(bounds.height, other.bottom - other.top) / 2);
                if (needsStacking) {
                    // Check lower controls first so each upward move only needs to consider controls still above it.
                    for (const other of placed) {
                        if (top >= other.bottom + gap) {
                            break;
                        }
                        if (right + gap > other.left && left < other.right + gap && bottom + gap > other.top) {
                            bottom = other.top - gap;
                            top = bottom - bounds.height;
                        }
                    }
                }
                labelY = top - bounds.y;
                const index = placed.findIndex(other => other.bottom < bottom);
                placed.splice(index === -1 ? placed.length : index, 0, { left, right, top, bottom });
            }
            return `translate(${x},${labelY})`;
        });
    }

    getCollisionRadius(node) {
        return Math.min(90 + ((node.degree || 1) * 10), 180);
    }

    pullTagGroupsTogether = alpha => {
        for (const layout of this.tagLayouts) {
            const x = d3.mean(layout.nodes, node => node.x);
            const y = d3.mean(layout.nodes, node => node.y);
            for (const node of layout.nodes) {
                // Shared members target the average of their groups' actual centers, not just fixed anchors.
                const strength = 0.6 * alpha / node.tagAnchors.length;
                node.vx += (x - node.x) * strength;
                node.vy += (y - node.y) * strength;
            }
        }
    };

    separateTagGroups = () => {
        for (let i = 0; i < this.tagCollisionGroups.length; i++) {
            const a = this.tagCollisionGroups[i];
            for (let j = i + 1; j < this.tagCollisionGroups.length; j++) {
                const b = this.tagCollisionGroups[j];
                if (a.nodes.some(node => node.tagKeys.has(b.key))) {
                    continue;
                }
                const hullA = this.getTagHull(a, true);
                const hullB = this.getTagHull(b, true);
                const separation = this.getHullSeparation(hullA, hullB);
                if (!separation) {
                    continue;
                }
                const x = separation.x / separation.distance;
                const y = separation.y / separation.distance;
                const project = point => point[0] * x + point[1] * y;
                const [minA] = d3.extent(hullA, project);
                const [, maxB] = d3.extent(hullB, project);
                // Move only members on the contacting sides. Translating whole groups stretches shared
                // memberships and displaces linked members that weren't involved in the overlap.
                for (const node of a.nodes) {
                    const [min] = d3.extent(this.getPredictedNodeHull(node), project);
                    const push = Math.max(0, maxB + tagGroupGap - min + this.getTagPadding(a)) * 0.25;
                    node.vx += x * push;
                    node.vy += y * push;
                }
                for (const node of b.nodes) {
                    const [, max] = d3.extent(this.getPredictedNodeHull(node), project);
                    const push = Math.max(0, max + this.getTagPadding(b) - minA + tagGroupGap) * 0.25;
                    node.vx -= x * push;
                    node.vy -= y * push;
                }
            }
        }
    };

    repelUntaggedNodes = () => {
        for (const node of this.nodes) {
            if (node.tagKeys.size) {
                continue;
            }
            for (const group of this.outerTagGroups) {
                const separation = this.getHullSeparation(this.getPredictedNodeHull(node), this.getTagHull(group, true));
                if (!separation) {
                    continue;
                }
                const scale = 0.5 / (group.nodes.length + 1);
                node.vx += separation.x * scale * group.nodes.length;
                node.vy += separation.y * scale * group.nodes.length;
                // Let the group react too, so exclusion doesn't simply stretch the resource's links.
                for (const member of group.nodes) {
                    member.vx -= separation.x * scale;
                    member.vy -= separation.y * scale;
                }
            }
        }
    };

    getHullSeparation(a, b) {
        // The separating-axis test finds the shortest translation between convex envelopes, including
        // containment. The gap leaves room for the rendered spline to bow beyond the hull's straight edges.
        let separation = null;
        for (const polygon of [a, b]) {
            for (let i = 0; i < polygon.length; i++) {
                const p = polygon[i];
                const q = polygon[(i + 1) % polygon.length];
                const length = Math.hypot(q[0] - p[0], q[1] - p[1]);
                if (!length) {
                    continue;
                }
                const x = -(q[1] - p[1]) / length;
                const y = (q[0] - p[0]) / length;
                const project = point => point[0] * x + point[1] * y;
                const [minA, maxA] = d3.extent(a, project);
                const [minB, maxB] = d3.extent(b, project);
                const positive = maxB - minA + tagGroupGap;
                const negative = maxA - minB + tagGroupGap;
                if (positive <= 0 || negative <= 0) {
                    return null;
                }
                const distance = Math.min(positive, negative);
                if (!separation || distance < separation.distance) {
                    const direction = positive < negative ? 1 : -1;
                    separation = { x: x * direction * distance, y: y * direction * distance, distance };
                }
            }
        }
        return separation;
    }

    getPredictedNodeHull(node) {
        // Match forceCollide: anticipate motion and adjust velocities without cooling away the constraint.
        // https://d3js.org/d3-force/collide#collide_strength
        const left = node.x + node.vx + node.bounds.x;
        const top = node.y + node.vy + node.bounds.y;
        const right = left + node.bounds.width;
        const bottom = top + node.bounds.height;
        return [[left, top], [right, top], [right, bottom], [left, bottom]];
    }

    getTagPadding(group) {
        return tagBoundaryBasePadding + group.level * tagBoundaryPaddingPerLevel;
    }

    getTagHull(group, anticipateMovement = false) {
        const padding = this.getTagPadding(group);
        const points = [];
        for (const node of group.nodes) {
            const bounds = node.bounds;
            const left = node.x + (anticipateMovement ? node.vx : 0) + bounds.x;
            const top = node.y + (anticipateMovement ? node.vy : 0) + bounds.y;
            const right = left + bounds.width;
            const bottom = top + bounds.height;
            // Sample a padded rectangle, including the resource's measured label. Unlike a hull of node centers,
            // this also encloses a single resource or two collinear resources.
            points.push([left - padding, top], [left, top - padding], [right, top - padding], [right + padding, top],
                [right + padding, bottom], [right, bottom + padding], [left, bottom + padding], [left - padding, bottom]);
        }
        // These are visual envelopes, not partitions: shared membership requires overlap, and a convex hull can
        // also cover unrelated resources between members.
        return d3.polygonHull(points);
    }

    updateResources(newResources) {
        const resourcesByName = new Map(newResources.map(resource => [resource.name, resource]));
        const hasStructureChanged = this.resourcesChanged(this.resources, resourcesByName);
        // Preserve the simulation's node order when the incoming order changes without a structural change.
        this.resources = hasStructureChanged ? newResources : this.resources.map(resource => resourcesByName.get(resource.name));
        const hasAddedNodes = this.updateNodes(this.resources);

        // Update nodes
        this.nodeElements = this.nodeElementsG
            .selectAll(".resource-group")
            .data(this.nodes, n => n.id);

        // Remove excess nodes:
        this.nodeElements
            .exit()
            .transition()
            .attr("opacity", 0)
            .remove();

        // Resource node
        var newNodes = this.nodeElements
            .enter().append("g")
            .attr("class", "resource-group")
            .attr("opacity", 0)
            .attr("resource-name", n => n.id)
            .call(this.dragDrop);

        // Enter/leave keeps hover stable while moving between a node's child shapes.
        var newNodesContainer = newNodes
            .append("g")
            .attr("class", "resource-scale")
            .on('click', this.selectNode)
            .on('contextmenu', this.nodeContextMenu)
            .on('mouseenter', this.hoverNode)
            .on('mouseleave', this.unHoverNode);
        newNodesContainer
            .append("pattern")
            .attr("class", "resource-node-tag-pattern")
            .attr("id", node => `resource-node-tag-tint-${node.id}`)
            .attr("href", "#resource-node-tag-tint");
        for (const className of ["resource-node", "resource-node-tag-tint", "resource-node-border"]) {
            newNodesContainer
                .append("rect")
                .attr("x", -resourceNodeRadius)
                .attr("y", -resourceNodeRadius)
                .attr("width", resourceNodeRadius * 2)
                .attr("height", resourceNodeRadius * 2)
                .attr("rx", resourceNodeCornerRadius)
                .attr("class", className);
        }
        const iconSize = 48;
        const halfIconSize = iconSize / 2;
        const iconLiftForEndpoint = 13;
        var iconTransform = newNodesContainer
            .append("g")
            .attr("transform", n => `translate(${-halfIconSize},${-halfIconSize - (n.endpointText ? iconLiftForEndpoint : 0)})`);
        var iconPath = iconTransform
            .append("path");
        iconPath
            .attr("fill", n => n.resourceIcon.color)
            .attr("d", n => n.resourceIcon.path)
            .attr("data-tooltip", n => n.resourceIcon.tooltip);

        // Icon paths could be mixed size. We need to transform icons to always be displayed at a consistent size.
        iconPath.each(function (d) {
            const path = d3.select(this);
            const node = path.node();
            const bbox = node.getBBox();

            const available = Math.max(1, iconSize - 2);
            const largestDimension = Math.max(bbox.width, bbox.height);
            if (!Number.isFinite(largestDimension) || largestDimension <= 0) {
                path.attr("transform", null);
                return;
            }
            const scale = available / largestDimension;

            const cx = bbox.x + bbox.width / 2;
            const cy = bbox.y + bbox.height / 2;

            // apply scaling & centering inside this group
            path.attr("transform",
                `translate(${halfIconSize},${halfIconSize}) scale(${scale}) translate(${-cx},${-cy})`);
        });

        var endpointGroup = newNodesContainer
            .append("g")
            .attr("transform", "translate(0,28)")
            .attr("class", "resource-endpoint")
            .style("display", n => n.endpointText ? null : "none");
        endpointGroup.append("text");

        // Resource status, on the top-right corner of the resource. The badge is a 16 unit circle scaled by 1.6, so
        // this puts its center at (46.6,-46.6): on the round corner, halfway around it.
        var statusGroup = newNodesContainer
            .append("g")
            .attr("transform", "scale(1.6) translate(21.1,-37.1)");
        statusGroup
            .append("circle")
            .attr("r", 8)
            .attr("cy", 8)
            .attr("cx", 8)
            .attr("class", "resource-status-circle");
        statusGroup
            .append("path")
            .attr("class", "resource-status-path");

        var resourceNameGroup = newNodesContainer
            .append("g")
            .attr("transform", "translate(0,71)")
            .attr("class", "resource-name");
        resourceNameGroup
            .append("rect")
            .attr("class", "resource-name-hitbox");
        resourceNameGroup
            .append("text")
            .text(n => trimText(n.label, 30));
        resourceNameGroup.attr("data-tooltip", n => n.label);

        if (this.hiddenIcon) {
            var hiddenIconGroup = resourceNameGroup
                .append("g")
                .attr("class", "resource-hidden-icon")
                .style("display", n => n.isHidden ? null : "none");
            hiddenIconGroup
                .append("rect")
                .attr("class", "resource-hidden-icon-hitbox")
                .attr("x", -4)
                .attr("width", 20);
            hiddenIconGroup
                .append("path")
                .attr("d", this.hiddenIcon.path);
            hiddenIconGroup
                .append("title")
                .text(this.hiddenIcon.tooltip);
        }

        // Context menu affordance. A cog on the bottom-right corner of the resource, mirroring the status badge on the
        // top-right one. Hidden until the node is hovered (see .resource-menu-cog CSS); it makes the node's interactivity
        // discoverable by opening the same context menu as right-clicking the node.
        this.appendMenuCog(newNodesContainer, this.openResourceContextMenu)
            .attr("id", n => `resource-menu-cog-${n.id}`)
            .attr("transform", "translate(46.6,46.6)");

        newNodes.transition()
            .attr("opacity", 1);

        this.nodeElements = newNodes.merge(this.nodeElements);
        this.nodeElements.classed('resource-group-hidden', n => n.isHidden);

        // Set resource values that change.
        this.nodeElementsG
            .selectAll(".resource-group")
            .select(".resource-name")
            .each(function (n) {
                const nameGroup = d3.select(this);
                const bounds = nameGroup.select("text").node().getBBox();
                const hitboxHeight = Math.max(bounds.height, 16);
                nameGroup.select(".resource-name-hitbox")
                    .attr("x", bounds.x)
                    .attr("y", bounds.y + (bounds.height - hitboxHeight) / 2)
                    .attr("width", bounds.width)
                    .attr("height", hitboxHeight);
                const hiddenIconGroup = nameGroup
                    .select(".resource-hidden-icon")
                    .style("display", n.isHidden ? null : "none");
                if (n.isHidden && !hiddenIconGroup.empty()) {
                    // Join the icon's hitbox to the measured label, including the gap between them.
                    hiddenIconGroup.attr("transform",
                        `translate(${bounds.x + bounds.width + 4},${bounds.y + (bounds.height - 16) / 2})`);
                    hiddenIconGroup.select(".resource-hidden-icon-hitbox")
                        .attr("y", (16 - hitboxHeight) / 2)
                        .attr("height", hitboxHeight);
                }
            });
        this.nodeElementsG
            .selectAll(".resource-group")
            .select(".resource-menu-cog")
            .attr("aria-label", n => this.getResourceMenuLabel(n))
            .attr("data-tooltip", n => this.getResourceMenuLabel(n));
        this.nodeElementsG
            .selectAll(".resource-group")
            .select(".resource-endpoint")
            .style("display", n => n.endpointText ? null : "none")
            .select("text")
            .text(n => trimText(n.endpointText, 15));
        this.nodeElementsG
            .selectAll(".resource-group")
            .select(".resource-endpoint")
            .attr("data-tooltip", n => n.endpointText || "");
        // Nothing is known about the state of a resource that has no state icon, so it has no status badge.
        this.nodeElementsG
            .selectAll(".resource-group")
            .select(".resource-status-circle")
            .style("display", n => n.stateIcon.path ? null : "none")
            .attr("data-tooltip", n => n.stateIcon.tooltip);
        this.nodeElementsG
            .selectAll(".resource-group")
            .select(".resource-status-path")
            .style("display", n => n.stateIcon.path ? null : "none")
            .attr("d", n => n.stateIcon.path)
            .attr("fill", n => n.stateIcon.color)
            .attr("data-tooltip", n => n.stateIcon.tooltip);

        this.measureNodeBounds();

        if (hasStructureChanged) {
            if (!this.isHierarchical && hasAddedNodes && !this.nodes.some(node => node.fx != null || node.fy != null)) {
                // Use D3's fresh starting positions instead of mixing the previous layout with newly placed nodes.
                for (const node of this.nodes) {
                    node.x = node.y = NaN;
                    node.vx = node.vy = 0;
                }
                this.hasFitGraph = false;
            }
            this.updateTagGroups();
            this.updateLinks(resourcesByName);
            this.simulation.stop().nodes(this.nodes).on('tick', this.onTick);
            this.linkForce.links(this.links);
            // The hierarchical layout can redraw synchronously, so remove edges to departed nodes before moving them.
            this.updateFlowElements();

            if (this.isHierarchical) {
                this.applyHierarchicalLayout(true);
            } else {
                // Set alpha (give energy) and simulate the graph before rendering.
                // This prevents the graph from jumping around when loaded or changed.
                this.simulation.alpha(1);
                for (let i = 0; i < 300; i++) {
                    this.simulation.tick();
                }
                this.simulation.restart();
                for (const node of this.nodes) {
                    node.isPlaced = true;
                }
            }
        }

        // Resources that came or went change which calls can be drawn.
        // Redraw measured outlines after a display update without advancing the simulation.
        this.onTick();
        if (hasStructureChanged && !this.hasFitGraph) {
            this.hasFitGraph = this.fitGraph(false);
        }

        function trimText(text, maxLength) {
            if (!text) {
                return "";
            }
            if (text.length > maxLength) {
                return text.slice(0, maxLength) + "\u2026";
            }
            return text;
        }
    }

    // Switches between the force-directed arrangement and the layered one, moving the resources from one to the other.
    setLayout(layout) {
        const mode = layout === hierarchicalLayout ? hierarchicalLayout : forceLayout;
        if (mode === this.layoutMode) {
            return;
        }

        this.cancelLayoutAnimation();
        this.layoutMode = mode;
        this.applyLayoutModeVisuals();
        if (this.nodes.length === 0) {
            // The resources aren't here yet. They are arranged the way the graph is set up when they arrive.
            return;
        }

        if (this.isHierarchical) {
            this.simulation.stop();
            this.applyHierarchicalLayout(true, true);
        } else {
            this.applyForceLayout(true);
        }
    }

    // Shows what belongs to the current layout and hides the rest.
    applyLayoutModeVisuals() {
        const hierarchical = this.isHierarchical;
        this.svg.classed("resource-graph-hierarchical", hierarchical);
        this.linkElementsG.attr("display", hierarchical ? "none" : null);
        this.routeElementsG.attr("display", hierarchical ? null : "none");
        // Layers spread the members of a tag over the whole graph, so their outlines would only cover other resources.
        this.tagElementsG.attr("display", hierarchical ? "none" : null);
        this.tagControlsG.attr("display", hierarchical ? "none" : null);
        this.nodeBackgroundFills.attr("display", hierarchical ? "none" : null);
    }

    hasMeasuredBounds(node) {
        return !!node.bounds && node.bounds.width > 0 && node.bounds.height > 0;
    }

    // The area a resource occupies around its center, label included, as the layered layout needs it.
    getNodeFootprint(node) {
        const measured = this.hasMeasuredBounds(node);
        // A selected resource is drawn larger. Leave room for it in every resource so selecting one doesn't overlap another.
        const padding = resourceNodeRadius * (selectedNodeScale - 1);
        return {
            id: node.id,
            left: (measured ? -node.bounds.x : resourceNodeRadius) + padding,
            right: (measured ? node.bounds.x + node.bounds.width : resourceNodeRadius) + padding,
            top: (measured ? -node.bounds.y : resourceNodeRadius) + padding,
            bottom: (measured ? node.bounds.y + node.bounds.height : resourceNodeRadius + 30) + padding
        };
    }

    getLinkEndId(end) {
        return typeof end === "object" ? end.id : end;
    }

    // The ends of a link are resource IDs until the force layout resolves them to nodes.
    getLinkNode(end) {
        if (typeof end === "object") {
            return end;
        }
        if (this.nodeByIdSource !== this.nodes) {
            this.nodeByIdSource = this.nodes;
            this.nodeById = new Map(this.nodes.map(node => [node.id, node]));
        }
        return this.nodeById.get(end);
    }

    // Arranges the resources in layers that follow the references: resources that reference others on the left, the
    // resources they depend on to the right.
    applyHierarchicalLayout(animate, fit = false) {
        this.cancelLayoutAnimation();

        const edges = this.links.map(link => ({
            id: link.id,
            source: this.getLinkEndId(link.source),
            target: this.getLinkEndId(link.target)
        }));
        // Resources that call each other without referencing each other are arranged like resources that do.
        for (const { source, target } of this.flowPairs.values()) {
            edges.push({ id: getFlowRouteId(source, target), source, target });
        }
        const layout = computeLayeredLayout(this.nodes.map(node => this.getNodeFootprint(node)), edges, { pairOffset: flowLaneOffset });
        // Every edge gets its own course into and out of a resource, and its own lane between layers.
        const layoutRoutes = assignRouteChannels(assignRoutePorts(layout.nodes, edges, layout.edges, this.flowPairs.size > 0 ? flowPortOptions : undefined));
        this.layoutNeedsMeasurement = this.nodes.some(node => !this.hasMeasuredBounds(node));

        // Like the force-directed layout, center the graph on the origin.
        const offsetX = (layout.bounds.minX + layout.bounds.maxX) / 2;
        const offsetY = (layout.bounds.minY + layout.bounds.maxY) / 2;
        const targets = new Map();
        for (const node of this.nodes) {
            const position = layout.nodes.get(node.id);
            targets.set(node.id, { x: position.x - offsetX, y: position.y - offsetY });
        }

        this.routes = new Map();
        let routeBounds = null;
        for (const [id, route] of layoutRoutes) {
            const points = route.points.map(point => ({ x: point.x - offsetX, y: point.y - offsetY }));
            this.routes.set(id, { points, reversed: route.reversed, bends: route.bends.map(bend => bend === undefined ? undefined : bend - offsetX) });
            for (const point of points) {
                routeBounds = routeBounds ?? { minX: point.x, maxX: point.x, minY: point.y, maxY: point.y };
                routeBounds.minX = Math.min(routeBounds.minX, point.x);
                routeBounds.maxX = Math.max(routeBounds.maxX, point.x);
                routeBounds.minY = Math.min(routeBounds.minY, point.y);
                routeBounds.maxY = Math.max(routeBounds.maxY, point.y);
            }
        }
        this.routeBounds = routeBounds;
        for (const link of this.links) {
            // The layout moves the ends of the links that meet at a resource apart. Remember how far, so that they stay
            // apart when a dragged resource gives them a direct course.
            const route = this.routes.get(link.id);
            const source = targets.get(this.getLinkEndId(link.source));
            const target = targets.get(this.getLinkEndId(link.target));
            link.startOffset = route && source ? route.points[0].y - source.y : 0;
            link.endOffset = route && target ? route.points[route.points.length - 1].y - target.y : 0;
        }

        // Resources that were already placed move from where they are. New ones appear in their place.
        const hadLayout = this.nodes.some(node => node.isPlaced);
        for (const node of this.nodes) {
            const target = targets.get(node.id);
            if (!node.isPlaced) {
                node.x = target.x;
                node.y = target.y;
            }
            node.layoutX = target.x;
            node.layoutY = target.y;
            node.isPlaced = true;
        }

        const shouldAnimate = animate && hadLayout;
        if (fit || !this.hasFitGraph) {
            this.hasFitGraph = this.fitGraph(shouldAnimate, {
                x: layout.bounds.minX - offsetX,
                y: layout.bounds.minY - offsetY,
                width: layout.bounds.maxX - layout.bounds.minX,
                height: layout.bounds.maxY - layout.bounds.minY
            }, layoutTransitionDuration);
        }
        this.animateNodes(targets, shouldAnimate);
    }

    // Settles the force-directed layout from scratch, the way it is when first displayed, and moves the resources there.
    applyForceLayout(animate) {
        this.cancelLayoutAnimation();

        const starts = new Map(this.nodes.map(node => [node.id, { x: node.x, y: node.y }]));
        for (const node of this.nodes) {
            node.x = node.y = NaN;
            node.vx = node.vy = 0;
            node.fx = node.fy = null;
        }
        this.simulation.stop().nodes(this.nodes).on('tick', this.onTick);
        this.linkForce.links(this.links);
        this.simulation.alpha(1);
        for (let i = 0; i < 300; i++) {
            this.simulation.tick();
        }
        const targets = new Map(this.nodes.map(node => [node.id, { x: node.x, y: node.y }]));
        for (const node of this.nodes) {
            const start = starts.get(node.id);
            node.x = start.x;
            node.y = start.y;
        }

        this.animateNodes(targets, animate, () => {
            this.simulation.restart();
            this.hasFitGraph = this.fitGraph(true);
        });
    }

    // Moves the resources to their targets, and the edges with them. The routes of the layered layout are only valid
    // between resources that are in place, so until the resources get there, edges take routes of the same shape between
    // where the resources are. They stay in view rather than disappearing for the length of the move.
    animateNodes(targets, animate, completed) {
        const moves = this.nodes.map(node => {
            const target = targets.get(node.id);
            return { node, fromX: node.x, fromY: node.y, toX: target.x, toY: target.y };
        });
        const canAnimate = animate && !prefersReducedMotion() && typeof requestAnimationFrame === "function" &&
            moves.some(move => Number.isFinite(move.fromX) && Number.isFinite(move.fromY) &&
                (move.fromX !== move.toX || move.fromY !== move.toY));

        const finish = () => {
            for (const move of moves) {
                move.node.x = move.toX;
                move.node.y = move.toY;
            }
            this.layoutAnimation = null;
            this.onTick();
            completed?.();
        };

        if (!canAnimate) {
            finish();
            return;
        }

        const startTime = performance.now();
        const step = timestamp => {
            const progress = Math.min(1, (timestamp - startTime) / layoutTransitionDuration);
            if (progress >= 1) {
                finish();
                return;
            }

            const eased = easeInOut(progress);
            for (const move of moves) {
                // Resources that had no position yet appear at their target.
                move.node.x = Number.isFinite(move.fromX) ? move.fromX + (move.toX - move.fromX) * eased : move.toX;
                move.node.y = Number.isFinite(move.fromY) ? move.fromY + (move.toY - move.fromY) * eased : move.toY;
            }
            this.onTick();
            this.layoutAnimation = requestAnimationFrame(step);
        };
        this.layoutAnimation = requestAnimationFrame(step);
    }

    cancelLayoutAnimation() {
        if (this.layoutAnimation !== null) {
            cancelAnimationFrame(this.layoutAnimation);
            this.layoutAnimation = null;
        }
    }

    moveNode(node, x, y) {
        node.x = x;
        node.y = y;
        this.onTick();
    }

    isNodeDisplaced(node) {
        return node.x !== node.layoutX || node.y !== node.layoutY;
    }

    getRoutePath(link) {
        const source = this.getLinkNode(link.source);
        const target = this.getLinkNode(link.target);
        const route = this.routes.get(link.id);
        const arrival = this.getRouteArrival(target);
        if (route && !this.isNodeDisplaced(source) && !this.isNodeDisplaced(target)) {
            return buildRoutePath(route.points, arrival, route.bends);
        }

        // A resource that was dragged away from the layout has no route to follow. Link it directly.
        return buildRoutePath([
            { x: source.x, y: source.y + (link.startOffset ?? 0) },
            { x: target.x, y: target.y + (link.endOffset ?? 0) }
        ], arrival);
    }

    // How a route ends at a resource. The arrow markers are placed relative to the radius that the resource covers.
    getRouteArrival(node) {
        const radius = this.getLinkMaskRadius(node);
        return { center: node, radius, cornerRadius: this.getLinkMaskCornerRadius(node), run: radius + arrowRoom };
    }

    updateRoutes() {
        this.routeElements.attr("d", link => this.getRoutePath(link));
    }

    measureNodeBounds() {
        this.nodeElements.each(function (node) {
            const bounds = this.getBBox();
            // Hidden SVG elements report empty bounds. Keep the last measurement until resize can measure again.
            if (!node.bounds || (bounds.width > 0 && bounds.height > 0)) {
                node.bounds = bounds;
            }
        });
    }

    updateLinks(resourcesByName) {
        this.links = this.resources.flatMap(resource => resource.referencedNames
            .filter(name => resourcesByName.has(name))
            .map(name => ({
                id: JSON.stringify([resource.name, name]),
                target: name,
                source: resource.name,
                strength: 0.7
            })));

        const linkElements = this.linkElementsG.selectAll("line").data(this.links, link => link.id);
        linkElements.exit().transition().attr("opacity", 0).remove();

        const newLinks = linkElements.enter().append("line")
            .attr("opacity", 0)
            .attr("class", "resource-link");
        newLinks.transition().attr("opacity", 1);

        this.linkElements = newLinks.merge(linkElements);

        const routeElements = this.routeElementsG.selectAll("path").data(this.links, link => link.id);
        routeElements.exit().remove();
        const newRoutes = routeElements.enter().append("path")
            .attr("class", "resource-link");
        this.routeElements = newRoutes.merge(routeElements);
    }

    // Shows the calls between the resources, or stops showing them when there is no flow.
    updateFlow(flow) {
        this.flow = this.retainFlowEdges(flow ?? null);

        let layoutChanged = false;
        if (this.flow) {
            for (const edge of this.flow.edges ?? []) {
                const key = getFlowKey(edge.source, edge.target);
                if (edge.source === edge.target || this.flowPairs.has(key)) {
                    continue;
                }
                this.flowPairs.set(key, { source: edge.source, target: edge.target });
                // Calls between resources that aren't in the graph (yet) don't change how it is arranged.
                if (this.getLinkNode(edge.source) && this.getLinkNode(edge.target)) {
                    layoutChanged = true;
                }
            }
        } else if (this.flowPairs.size > 0) {
            this.flowPairs.clear();
            layoutChanged = true;
        }

        this.updateFlowElements();
        if (layoutChanged && this.isHierarchical && this.nodes.length > 0) {
            // Make room for the calls, or take it back.
            this.applyHierarchicalLayout(true);
        }
        this.onTick();
    }

    // Calls that a refresh no longer has, because their resources stopped calling each other within the window, stay
    // drawn with what was last known of them, at rest and faded, instead of vanishing. Calls come and go between refreshes
    // as traffic varies, and a graph whose lines appear and disappear is hard to follow. They go when the window changes
    // or the flow is turned off.
    retainFlowEdges(flow) {
        if (!flow) {
            this.retainedFlowEdges.clear();
            this.retainedFlowWindow = undefined;
            return null;
        }
        if (flow.window !== this.retainedFlowWindow) {
            this.retainedFlowEdges.clear();
            this.retainedFlowWindow = flow.window;
        }

        const edges = flow.edges ?? [];
        const current = new Set();
        for (const edge of edges) {
            const key = getFlowKey(edge.source, edge.target);
            current.add(key);
            this.retainedFlowEdges.set(key, edge);
        }
        const stale = [];
        for (const [key, edge] of this.retainedFlowEdges) {
            if (!current.has(key)) {
                stale.push({ ...edge, isActive: false, isStale: true });
            }
        }
        return stale.length === 0 ? flow : { ...flow, edges: [...edges, ...stale] };
    }

    // The calls whose resources are both in the graph, with what it takes to draw them.
    getVisibleFlowEdges() {
        const edges = this.flow?.edges ?? [];
        const keys = new Set(edges.map(edge => getFlowKey(edge.source, edge.target)));
        const visible = [];
        for (const edge of edges) {
            if (edge.source === edge.target || !this.getLinkNode(edge.source) || !this.getLinkNode(edge.target)) {
                continue;
            }
            visible.push({
                ...edge,
                key: getFlowKey(edge.source, edge.target),
                hasOpposite: keys.has(getFlowKey(edge.target, edge.source))
            });
        }
        return visible;
    }

    // Creates and removes what is drawn for the calls to match the flow. Where it goes is up to updateFlowGeometry.
    //
    // The calls are refreshed every few seconds while traffic flows, usually with nothing visibly different. Attributes
    // are only written when they change: the tooltip of a call closes when an attribute of it or its ancestors is
    // written, so rewriting the same values would close it shortly after it opens.
    updateFlowElements() {
        const edges = this.getVisibleFlowEdges();
        this.flowEdges = edges;
        this.flowedLinkKeys = new Set(edges.map(edge => edge.key));

        const edgeElements = this.flowEdgesG.selectAll(".flow-edge").data(edges, edge => edge.key);
        edgeElements.exit().remove();
        // Keep one keyboard target per call even when the nodes leave no room for its latency pill.
        const newEdges = edgeElements.enter().append("g").attr("class", "flow-edge")
            .attr("role", "button")
            .attr("tabindex", 0)
            .on("click", this.selectFlowEdge)
            .on("keydown", this.selectFlowEdgeWithKeyboard)
            .on("mouseenter", this.hoverFlowEdge)
            .on("mouseleave", this.unhoverFlowEdge);
        // The line and its arrow are faded together, so that the arrow doesn't look darker where it covers the line.
        const newShapes = newEdges.append("g").attr("class", "flow-edge-shape");
        newShapes.append("path").attr("class", "flow-edge-line").attr("stroke-width", flowLineWidth);
        // Light that moves along the line while it has traffic, faster the busier it is.
        newShapes.append("path").attr("class", "flow-edge-pulse").attr("stroke-width", flowLineWidth);
        newShapes.append("path").attr("class", "flow-edge-arrow").attr("d", getFlowArrowPath());
        // A thin line is hard to point at. This one is wider and invisible.
        newEdges.append("path").attr("class", "flow-edge-hit");
        this.flowEdgeElements = newEdges.merge(edgeElements);
        this.flowEdgeElements.attrIfChanged("role", edge => edge.isStale ? null : "button");
        this.flowEdgeElements.attrIfChanged("tabindex", edge => edge.isStale ? null : 0);
        this.flowEdgeElements.attrIfChanged("aria-hidden", edge => edge.isStale ? "true" : null);
        this.flowEdgeElements.attrIfChanged("aria-label", edge => edge.isStale ? null : edge.tooltip.split("\n").join(". "));
        this.flowEdgeElements.select(".flow-edge-pulse").attrIfChanged("style", edge => `animation-duration: ${getFlowPulseDuration(edge.callsPerMinute)}s`);
        this.flowEdgeElements.select(".flow-edge-hit").attrIfChanged("data-tooltip", edge => edge.isStale ? null : edge.tooltip);
        this.updateFlowGradients(edges);

        const pillElements = this.flowPillsG.selectAll(".flow-pill").data(edges, edge => edge.key);
        pillElements.exit().remove();
        const newPills = pillElements.enter().append("g")
            .attr("class", "flow-pill")
            .attr("aria-hidden", "true")
            .on("click", this.selectFlowEdge)
            .on("mouseenter", this.hoverFlowEdge)
            .on("mouseleave", this.unhoverFlowEdge);
        newPills.append("rect")
            .attr("y", -flowPillHeight / 2)
            .attr("height", flowPillHeight)
            .attr("rx", flowPillHeight / 2);
        newPills.append("text").attr("dy", "0.32em");
        this.flowPillElements = newPills.merge(pillElements);
        this.flowPillElements.attrIfChanged("data-tooltip", edge => edge.isStale ? null : edge.tooltip);
        this.flowPillElements.select("rect").attrIfChanged("x", edge => -getFlowPillWidth(edge.label) / 2);
        this.flowPillElements.select("rect").attrIfChanged("width", edge => getFlowPillWidth(edge.label));
        this.flowPillElements.select("text").text(edge => edge.label);

        // A call that was hovered can be gone after a refresh.
        if (this.flowHoverKey != null && !edges.some(edge => edge.key === this.flowHoverKey)) {
            this.flowHoverKey = null;
        }
        this.updateFlowStates();
        if (this.flowHoverKey != null) {
            this.applyFlowHover();
        }
        this.applyFlowedLinks();
    }

    // Every call has a gradient from the color of its caller to the color of its callee. The colors are those of the
    // resources' icons. Only healthy calls show it: the others take the color of their status, which matters more.
    updateFlowGradients(edges) {
        for (const edge of edges) {
            let id = this.flowGradientIds.get(edge.key);
            if (id === undefined) {
                // Resource names can contain characters that aren't allowed in an ID, so number the gradients instead.
                id = `resource-graph-flow-gradient-${this.nextFlowGradientId++}`;
                this.flowGradientIds.set(edge.key, id);
            }
            edge.gradientId = id;
        }
        const keys = new Set(edges.map(edge => edge.key));
        for (const key of [...this.flowGradientIds.keys()]) {
            if (!keys.has(key)) {
                this.flowGradientIds.delete(key);
            }
        }

        const gradients = this.flowGradientDefs.selectAll("linearGradient.flow-gradient").data(edges, edge => edge.key);
        gradients.exit().remove();
        const newGradients = gradients.enter().append("linearGradient")
            .attr("class", "flow-gradient")
            .attr("id", edge => edge.gradientId)
            // A gradient in the units of the bounding box would have no height to spread over on a horizontal line.
            .attr("gradientUnits", "userSpaceOnUse");
        newGradients.append("stop").attr("class", "flow-gradient-source").attr("offset", 0);
        newGradients.append("stop").attr("class", "flow-gradient-target").attr("offset", 1);
        this.flowGradientElements = newGradients.merge(gradients);
        this.flowGradientElements.select(".flow-gradient-source").attrIfChanged("style", edge => `stop-color: ${this.getFlowColor(edge.source)}`);
        this.flowGradientElements.select(".flow-gradient-target").attrIfChanged("style", edge => `stop-color: ${this.getFlowColor(edge.target)}`);

        this.flowEdgeElements.select(".flow-edge-line").attrIfChanged("stroke", edge => `url(#${edge.gradientId})`);
        // The arrow is moved into place with a transform, so a gradient in user space would be read in the arrow's own
        // coordinates instead of the graph's. It takes the color the line ends with: the callee's.
        this.flowEdgeElements.select(".flow-edge-arrow").attrIfChanged("style", edge => `--flow-target-color: ${this.getFlowColor(edge.target)}`);
    }

    // Hovering a call or its label highlights both and fades the other calls, so it is plain which label belongs to
    // which line where they cross. Only the shapes of the calls and the labels change: a class written on the hovered
    // line or one of its ancestors would close its tooltip.
    hoverFlowEdge = (event, edge) => {
        if (edge.isStale) {
            return;
        }

        this.flowHoverKey = edge.key;
        this.applyFlowHover();
    };

    unhoverFlowEdge = () => {
        this.flowHoverKey = null;
        this.applyFlowHover();
    };

    applyFlowHover() {
        const key = this.flowHoverKey;
        this.flowEdgeElements.select(".flow-edge-shape").attrIfChanged("class", edge => key === null
            ? "flow-edge-shape"
            : `flow-edge-shape ${edge.key === key ? "flow-edge-shape-hover" : "flow-edge-shape-muted"}`);
        this.updateFlowStates();
        if (key !== null) {
            // The label of the hovered call goes on top of any it overlaps.
            this.flowPillElements.filter(edge => edge.key === key).raise();
        }
    }

    // The classes that tell the calls apart: how healthy they are, whether they are moving and what is in focus.
    updateFlowStates() {
        const selectedKey = this.flow?.selectedSource != null && this.flow?.selectedTarget != null
            ? getFlowKey(this.flow.selectedSource, this.flow.selectedTarget)
            : null;
        const getClass = (edge, prefix) => {
            const classNames = [prefix, `${prefix}-${edge.severity}`];
            if (edge.isAsync) {
                classNames.push(`${prefix}-async`);
            }
            if (edge.isActive) {
                classNames.push(`${prefix}-active`);
            }
            if (edge.isStale) {
                classNames.push(`${prefix}-stale`);
            }
            if (edge.key === selectedKey) {
                classNames.push(`${prefix}-selected`);
            }
            if (this.flowFocus.size > 0 && !this.flowFocus.has(edge.source) && !this.flowFocus.has(edge.target)) {
                classNames.push(`${prefix}-dim`);
            }
            // Only labels show the hover in their class. See applyFlowHover.
            if (prefix === "flow-pill" && this.flowHoverKey != null) {
                classNames.push(edge.key === this.flowHoverKey ? `${prefix}-hover` : `${prefix}-muted`);
            }
            return classNames.join(" ");
        };
        this.flowEdgeElements.attrIfChanged("class", edge => getClass(edge, "flow-edge"));
        this.flowEdgeElements.attrIfChanged("aria-pressed", edge => edge.key === selectedKey);
        this.flowPillElements.attrIfChanged("class", edge => getClass(edge, "flow-pill"));
    }

    // A link that has calls is drawn as the calls instead.
    applyFlowedLinks() {
        const isFlowed = link => this.flowedLinkKeys.has(getFlowKey(this.getLinkEndId(link.source), this.getLinkEndId(link.target)));
        this.linkElements.classed("resource-link-flowed", isFlowed);
        this.routeElements.classed("resource-link-flowed", isFlowed);
    }

    // How far a resource covers the links that end at it.
    getLinkMaskRadius(node) {
        return this.nodeEquals(node, this.selectedNode) ? selectedResourceLinkMaskRadius : resourceLinkMaskRadius;
    }

    // The corner radius of what a resource covers. It is as far out from the corners as the cover is from the sides,
    // and grows with a selected resource.
    getLinkMaskCornerRadius(node) {
        return (resourceNodeCornerRadius + resourceLinkMaskRadius - resourceNodeRadius) *
            (this.nodeEquals(node, this.selectedNode) ? selectedNodeScale : 1);
    }

    // How far from the middle of a resource a line in the direction leaves what the resource covers.
    getLinkMaskDistance(node, unitX, unitY) {
        return getRoundedSquareDistance(unitX, unitY, this.getLinkMaskRadius(node), this.getLinkMaskCornerRadius(node));
    }

    // Where a call is drawn: along the route of the layered layout when there is one, between the resources otherwise.
    // The line stops where its arrow starts, and the arrow ends just in front of the resource it points at.
    getFlowGeometry(edge) {
        const source = this.getLinkNode(edge.source);
        const target = this.getLinkNode(edge.target);
        const route = this.isHierarchical ? this.routes.get(getFlowRouteId(edge.source, edge.target)) : null;
        if (this.isHierarchical) {
            // A resource that was dragged away from the layout leaves the route behind. The call then takes a route of
            // its own between where the resources are now, drawn the same way, and keeps where its ends were on them.
            const inPlace = route && !this.isNodeDisplaced(source) && !this.isNodeDisplaced(target);
            const points = inPlace ? route.points : [
                { x: source.x, y: source.y + (route ? route.points[0].y - source.layoutY : 0) },
                { x: target.x, y: target.y + (route ? route.points[route.points.length - 1].y - target.layoutY : 0) }
            ];
            const bends = inPlace ? route.bends : undefined;
            const arrival = {
                center: target,
                radius: this.getLinkMaskRadius(target),
                cornerRadius: this.getLinkMaskCornerRadius(target),
                run: flowArrowSize.length,
                inset: flowArrowClearance + flowArrowSize.length
            };
            const candidates = getRouteLabelPoints(points, arrival, bends, this.getLinkMaskRadius(source), flowLabelFractions);
            return {
                path: buildRoutePath(points, arrival, bends),
                middle: candidates[0],
                candidates,
                // The layers are far enough apart to hold a label between them.
                canLabel: candidates.length > 0,
                arrow: getRouteArrow(points, arrival, flowArrowSize.length)
            };
        }

        // A straight line leaves and enters the resources at an angle, where the corners of their squares are further out
        // than their sides.
        const length = Math.hypot(target.x - source.x, target.y - source.y);
        const unitX = length > 0 ? (target.x - source.x) / length : 1;
        const unitY = length > 0 ? (target.y - source.y) / length : 0;
        return getDirectFlowLine(source, target, this.getLinkMaskDistance(source, unitX, unitY), this.getLinkMaskDistance(target, unitX, unitY),
            edge.hasOpposite ? flowLaneOffset : 0, getFlowPillWidth(edge.label), flowArrowSize.length);
    }

    updateFlowGeometry() {
        if (this.flowEdges.length === 0) {
            return;
        }

        for (const edge of this.flowEdges) {
            edge.geometry = this.getFlowGeometry(edge);
        }
        for (const selector of [".flow-edge-line", ".flow-edge-pulse", ".flow-edge-hit"]) {
            this.flowEdgeElements.select(selector).attrIfChanged("d", edge => edge.geometry.path);
        }
        const arrows = this.flowEdgeElements.select(".flow-edge-arrow");
        arrows.attrIfChanged("transform", edge => edge.geometry.arrow
            ? `translate(${round(edge.geometry.arrow.x)},${round(edge.geometry.arrow.y)}) rotate(${round(edge.geometry.arrow.angle)})`
            : null);
        arrows.attrIfChanged("display", edge => edge.geometry.arrow ? null : "none");

        // The gradient runs from the center of the caller to the tip of the arrow.
        const getSource = edge => this.getLinkNode(edge.source);
        const getEnd = edge => edge.geometry.arrow ?? this.getLinkNode(edge.target);
        this.flowGradientElements.attrIfChanged("x1", edge => round(getSource(edge).x));
        this.flowGradientElements.attrIfChanged("y1", edge => round(getSource(edge).y));
        this.flowGradientElements.attrIfChanged("x2", edge => round(getEnd(edge).x));
        this.flowGradientElements.attrIfChanged("y2", edge => round(getEnd(edge).y));

        const labels = this.placeFlowLabels();
        this.flowLabelCenters = labels;
        this.flowPillElements.attrIfChanged("transform", edge => {
            const center = labels.get(edge.key);
            return center ? `translate(${round(center.x)},${round(center.y)})` : null;
        });
        this.flowPillElements.attrIfChanged("display", edge => labels.has(edge.key) ? null : "none");
        // The outline of a label has the color its line has where the label is, so that it reads as part of that line
        // even where it crosses others.
        this.flowPillElements.attrIfChanged("style", edge => {
            const center = labels.get(edge.key);
            const fraction = center ? getGradientFraction(center, getSource(edge), getEnd(edge)) : 0.5;
            return `--flow-source-color: ${this.getFlowColor(edge.source)}; --flow-target-color: ${this.getFlowColor(edge.target)}; ` +
                `--flow-gradient-position: ${Math.round(fraction * 100)}%`;
        });
        this.positionFlowDetails();
    }

    // Watches for the details of a selected call, which the server renders into the graph's container, to place them
    // next to the call as soon as they appear and again whenever their size changes.
    watchFlowDetails() {
        const viewport = this.getViewportElement();
        if (!viewport || typeof MutationObserver === "undefined" || typeof ResizeObserver === "undefined") {
            return;
        }

        const resizeObserver = new ResizeObserver(() => this.positionFlowDetails());
        let observed = null;
        const observe = () => {
            const card = viewport.querySelector(":scope > .graph-flow-details");
            if (card !== observed) {
                if (observed) {
                    resizeObserver.unobserve(observed);
                }
                observed = card;
                if (card) {
                    // Observing reports the size right away, which places the details.
                    resizeObserver.observe(card);
                }
            }
        };
        const mutationObserver = new MutationObserver(observe);
        mutationObserver.observe(viewport, { childList: true });
        this.observers.push(resizeObserver, mutationObserver);
        observe();
    }

    dispose() {
        this.cancelLayoutAnimation();
        this.simulation.stop();
        for (const observer of this.observers) {
            observer.disconnect();
        }
        this.observers = [];
    }

    // Places the details of the selected call beside its label, on the side with room, and keeps them clear of the
    // graph's controls and inside the graph. In a narrow graph, they span its width above the controls at the bottom.
    positionFlowDetails() {
        const viewport = this.getViewportElement();
        const card = typeof viewport?.querySelector === "function" ? viewport.querySelector(":scope > .graph-flow-details") : null;
        if (!card) {
            return;
        }

        const bounds = viewport.getBoundingClientRect();
        const width = bounds.width;
        const height = bounds.height;
        if (width <= 0 || height <= 0) {
            return;
        }

        const margin = 12;
        const gap = 12;
        let minTop = margin;
        let maxBottom = height - margin;
        for (const controls of viewport.querySelectorAll(":scope > .resource-graph-controls:not(.graph-flow-details)")) {
            const rect = controls.getBoundingClientRect();
            if (rect.height <= 0) {
                continue;
            }
            if (rect.top - bounds.top < height / 2) {
                minTop = Math.max(minTop, rect.bottom - bounds.top + gap);
            } else {
                maxBottom = Math.min(maxBottom, rect.top - bounds.top - gap);
            }
        }

        const narrow = width < 560;
        const cardWidth = narrow ? width - margin * 2 : Math.min(card.offsetWidth, width - margin * 2);
        const availableHeight = Math.max(0, maxBottom - minTop);
        const cardHeight = Math.min(card.offsetHeight, availableHeight);
        let left;
        let top;
        const anchor = this.getFlowDetailsAnchor();
        if (narrow) {
            left = margin;
            top = maxBottom - cardHeight;
        } else if (anchor) {
            const matrix = this.baseGroup.node().getScreenCTM();
            const x = anchor.point.x * matrix.a + anchor.point.y * matrix.c + matrix.e - bounds.left;
            const y = anchor.point.x * matrix.b + anchor.point.y * matrix.d + matrix.f - bounds.top;
            const reach = anchor.halfWidth * matrix.a + gap;
            // To the right of the label, or to its left when there isn't room on the right.
            left = x + reach + cardWidth <= width - margin ? x + reach : x - reach - cardWidth;
            top = y - cardHeight / 2;
        } else {
            left = width - margin - cardWidth;
            top = minTop;
        }
        left = Math.max(margin, Math.min(left, width - margin - cardWidth));
        top = Math.max(minTop, Math.min(top, maxBottom - cardHeight));

        // Only write what changes. The close button's tooltip closes when an ancestor's style is written.
        const style = `left: ${Math.round(left)}px; top: ${Math.round(top)}px; max-height: ${Math.round(availableHeight)}px;${narrow ? ` width: ${Math.round(cardWidth)}px;` : ""}`;
        if (card.getAttribute("style") !== style) {
            card.setAttribute("style", style);
        }
        if (!card.hasAttribute("data-placed")) {
            card.setAttribute("data-placed", "");
        }
    }

    // Where the details of the selected call go next to: its label, or the middle of its line when it has no label.
    getFlowDetailsAnchor() {
        if (this.flow?.selectedSource == null || this.flow?.selectedTarget == null) {
            return null;
        }
        const key = getFlowKey(this.flow.selectedSource, this.flow.selectedTarget);
        const edge = this.flowEdges.find(candidate => candidate.key === key);
        if (!edge?.geometry) {
            return null;
        }
        const label = this.flowLabelCenters?.get(key);
        return label
            ? { point: label, halfWidth: getFlowPillWidth(edge.label) / 2 }
            : { point: edge.geometry.middle, halfWidth: 0 };
    }

    // The color of a resource's icon, which the calls to and from it take.
    getFlowColor(name) {
        return this.getLinkNode(name)?.resourceIcon.color ?? "currentColor";
    }

    // Puts the labels of the calls where they don't cover each other or the resources, if possible. A label prefers the
    // middle of its line and otherwise slides along it.
    placeFlowLabels() {
        const obstacles = [];
        for (const node of this.nodes) {
            if (!Number.isFinite(node.x) || !Number.isFinite(node.y)) {
                continue;
            }
            const half = this.getLinkMaskRadius(node);
            obstacles.push({ left: node.x - half, right: node.x + half, top: node.y - half, bottom: node.y + half });
            if (node.bounds) {
                // The name of the resource is below its square.
                obstacles.push({
                    left: node.x + node.bounds.x,
                    right: node.x + node.bounds.x + node.bounds.width,
                    top: node.y + resourceNodeRadius,
                    bottom: node.y + node.bounds.y + node.bounds.height
                });
            }
        }

        const labels = [];
        for (const edge of this.flowEdges) {
            // Every call with a line has its label, also where the resources leave little room: the label is what tells
            // the calls apart, and it is placed where it covers the least.
            if (edge.geometry.path && edge.geometry.candidates?.length > 0) {
                labels.push({ key: edge.key, width: getFlowPillWidth(edge.label), height: flowPillHeight, candidates: edge.geometry.candidates });
            }
        }
        // A fixed order keeps the labels where they are when the calls are refreshed.
        labels.sort((a, b) => a.key < b.key ? -1 : a.key > b.key ? 1 : 0);
        return placeFlowLabels(labels, obstacles);
    }

    selectFlowEdge = (event, edge) => {
        if (edge.isStale) {
            return;
        }

        event.preventDefault();
        event.stopPropagation();
        // The server shows the details of the call. It clears the selection if the same call is clicked again.
        return this.resourcesInterop.invokeMethodAsync('SelectFlowEdge', edge.source, edge.target);
    };

    selectFlowEdgeWithKeyboard = (event, edge) => {
        if (event.repeat || (event.key !== "Enter" && event.key !== " ")) {
            return;
        }
        return this.selectFlowEdge(event, edge);
    };

    updateLinkMask() {
        let [minX = 0, maxX = 0] = d3.extent(this.nodes, node => node.x);
        let [minY = 0, maxY = 0] = d3.extent(this.nodes, node => node.y);
        if (this.isHierarchical && this.routeBounds) {
            // Routes bend around resources, so they can leave the area the resources themselves cover.
            minX = Math.min(minX, this.routeBounds.minX);
            maxX = Math.max(maxX, this.routeBounds.maxX);
            minY = Math.min(minY, this.routeBounds.minY);
            maxY = Math.max(maxY, this.routeBounds.maxY);
        }
        const padding = selectedResourceLinkMaskRadius + 4;
        const x = minX - padding;
        const y = minY - padding;
        const width = maxX - minX + padding * 2;
        const height = maxY - minY + padding * 2;
        // Explicit graph-space bounds also work for horizontal/vertical links and nodes dragged outside the viewport.
        for (const element of [this.linkMask, this.linkMaskBackground]) {
            element
                .attr("x", x)
                .attr("y", y)
                .attr("width", width)
                .attr("height", height);
        }
        this.linkMaskNodes = this.linkMask.selectAll("rect.resource-link-mask-node")
            .data(this.nodes, node => node.id)
            .join("rect")
            .attr("class", "resource-link-mask-node")
            .attr("fill", "black")
            .attr("x", node => node.x - this.getLinkMaskRadius(node))
            .attr("y", node => node.y - this.getLinkMaskRadius(node))
            .attr("width", node => this.getLinkMaskRadius(node) * 2)
            .attr("height", node => this.getLinkMaskRadius(node) * 2)
            .attr("rx", node => this.getLinkMaskCornerRadius(node));
    }

    onTick = () => {
        this.updateLinkMask();
        if (this.isHierarchical) {
            // The tag outlines belong to the force-directed layout and are hidden in this one.
            this.nodeElements.attr("transform", function (d) { return "translate(" + d.x + "," + d.y + ")"; });
            this.updateRoutes();
            this.updateFlowGeometry();
            return;
        }
        const outline = d3.line().curve(d3.curveCatmullRomClosed.alpha(0.5));
        this.tagElements?.attr("d", group => {
            const hull = this.getTagHull(group);
            group.path = outline(hull);
            const top = hull.reduce((a, b) => b[1] < a[1] || (b[1] === a[1] && b[0] < a[0]) ? b : a);
            group.labelAnchor = [top[0], top[1] - 8];
            return group.path;
        });
        this.positionTagControls();
        this.nodeTagElements?.attr("d", group => group.path);
        // Keep each pattern tile node-sized while sampling the corresponding area of the group fills.
        this.nodeElements.select(".resource-node-tag-pattern")
            .attr("viewBox", node => [node.x - resourceNodeRadius, node.y - resourceNodeRadius,
                resourceNodeRadius * 2, resourceNodeRadius * 2]);
        this.nodeElements.attr("transform", function (d) { return "translate(" + d.x + "," + d.y + ")"; });
        // The arrow marker sits a fixed distance before the end of a link, which is the half size of the resource it
        // points at. Toward a corner, the square reaches further than that, so the end moves back by the difference.
        const getLinkEnd = link => {
            const dx = link.target.x - link.source.x;
            const dy = link.target.y - link.source.y;
            const length = Math.hypot(dx, dy);
            if (!(length > 0)) {
                return link.target;
            }
            const unitX = dx / length;
            const unitY = dy / length;
            const extra = this.getLinkMaskDistance(link.target, unitX, unitY) - this.getLinkMaskRadius(link.target);
            return { x: link.target.x - unitX * extra, y: link.target.y - unitY * extra };
        };
        this.linkElements
            .attr('x1', function (link) { return link.source.x })
            .attr('y1', function (link) { return link.source.y })
            .attr('x2', link => getLinkEnd(link).x)
            .attr('y2', link => getLinkEnd(link).y);
        this.updateFlowGeometry();
    }

    getNeighbors(node) {
        return this.links.reduce(function (neighbors, link) {
            if (link.target.id === node.id) {
                neighbors.push(link.source.id);
            } else if (link.source.id === node.id) {
                neighbors.push(link.target.id);
            }
            return neighbors;
        },
            [node.id]);
    }

    getResourceMenuLabel(node) {
        return this.menuIcon ? this.menuIcon.labelFormat.split('{0}').join(node.label) : "";
    }

    appendMenuCog(container, openMenu) {
        const cog = container.append("g")
            .attr("class", "resource-menu-cog")
            .attr("role", "button")
            .attr("tabindex", 0)
            .attr("aria-haspopup", "menu")
            .attr("aria-expanded", "false")
            .on("mousedown touchstart", event => event.stopPropagation())
            .on("click", event => {
                event.preventDefault();
                event.stopPropagation();
                return openMenu(event.currentTarget.__data__, event.clientX, event.clientY, event.currentTarget, null);
            })
            .on("keydown", event => {
                if (event.repeat || (event.key !== "Enter" && event.key !== " ")) {
                    return;
                }
                event.preventDefault();
                event.stopPropagation();
                const trigger = event.currentTarget;
                const bounds = trigger.getBoundingClientRect();
                return openMenu(trigger.__data__, Math.round(bounds.left + bounds.width / 2),
                    Math.round(bounds.top + bounds.height / 2), trigger, trigger.id);
            });
        cog.append("circle").attr("r", menuCogRadius).attr("class", "resource-menu-cog-background");
        if (this.menuIcon) {
            cog.append("path")
                .attr("class", "resource-menu-cog-icon")
                .attr("d", this.menuIcon.path)
                .each(function () {
                    const bbox = this.getBBox();
                    const largestDimension = Math.max(bbox.width, bbox.height);
                    if (Number.isFinite(largestDimension) && largestDimension > 0) {
                        const cx = bbox.x + bbox.width / 2;
                        const cy = bbox.y + bbox.height / 2;
                        d3.select(this).attr("transform", `scale(${16 / largestDimension}) translate(${-cx},${-cy})`);
                    }
                });
        }
        return cog;
    }

    isNeighborLink(node, link) {
        return link.target.id === node.id || link.source.id === node.id
    }

    getLinkClass(nodes, selectedNode, link) {
        if (nodes.find(n => this.isNeighborLink(n, link))) {
            if (this.nodeEquals(selectedNode, link.target)) {
                return 'resource-link-highlight-expand';
            }
            return 'resource-link-highlight';
        }
        return 'resource-link';
    }

    nodeContextMenu = async (event) => {
        var data = event.target.__data__;

        // Prevent default browser context menu.
        event.preventDefault();
        event.stopPropagation();

        await this.openResourceContextMenu(data, event.clientX, event.clientY, null, null);
    };

    openResourceContextMenu = (node, clientX, clientY, trigger, focusElementId) =>
        this.openGraphContextMenu(trigger, "ResourceContextMenu", node.id, clientX, clientY, focusElementId);

    openTagContextMenu = (group, clientX, clientY, trigger) =>
        this.openGraphContextMenu(trigger, "TagGroupContextMenu", group.label, clientX, clientY);

    async openGraphContextMenu(trigger, method, ...args) {
        this.contextMenuTrigger?.setAttribute("aria-expanded", "false");
        this.contextMenuTrigger = trigger;
        this.contextMenuChanged(true);

        try {
            const opened = await this.resourcesInterop.invokeMethodAsync(method, ...args);
            if (opened === false && this.contextMenuTrigger === trigger) {
                this.contextMenuChanged(false);
            }
        } catch (error) {
            if (this.contextMenuTrigger === trigger) {
                this.contextMenuChanged(false);
            }
            throw error;
        }
    }

    contextMenuChanged = (open) => {
        this.openContextMenu = open;
        this.contextMenuTrigger?.setAttribute("aria-expanded", open ? "true" : "false");
        if (!open) {
            this.contextMenuTrigger = null;
            this.updateNodeHighlights(null);
        }
    };

    selectTagGroup = event => {
        event.preventDefault();
        event.stopPropagation();
        return this.resourcesInterop.invokeMethodAsync('SelectTagGroup', event.currentTarget.__data__.label, {
            ctrlKey: event.ctrlKey,
            metaKey: event.metaKey,
            shiftKey: event.shiftKey
        });
    };

    selectNode = (event) => {
        var data = event.target.__data__;

        // Always send the clicked on resource to the server. It will clear the selection if the same resource is clicked again.
        this.resourcesInterop.invokeMethodAsync('SelectResource', data.id);

        // Unscale the previous selected node.
        if (this.selectedNode) {
            changeScale(this, this.selectedNode.id, 1);
        }

        // Scale selected node if it is not the same as the previous selected node.
        var clearSelection = this.nodeEquals(data, this.selectedNode);
        if (!clearSelection) {
            changeScale(this, data.id, selectedNodeScale);
        }

        this.selectedNode = data;

        function changeScale(self, id, scale) {
            let match = self.nodeElementsG
                .selectAll(".resource-group")
                .filter(function (d) {
                    return d.id == id;
                });

            match
                .select(".resource-scale")
                .transition()
                .duration(300)
                .style("transform", `scale(${scale})`)
                .on("end", s => {
                    match.select(".resource-scale").style("transform", null);
                    self.updateNodeHighlights(null);
                });
        }
    }

    hoverNode = (event) => {
        var mouseoverNode = event.currentTarget.__data__;

        this.updateNodeHighlights([mouseoverNode]);
    }

    unHoverNode = (event) => {
        this.updateNodeHighlights(null);
    };

    nodeEquals(resource1, resource2) {
        if (!resource1 || !resource2) {
            return false;
        }
        return resource1.id === resource2.id;
    }

    updateNodeHighlights = (mouseoverNodes, hoveredTagKey = null) => {
        for (const paths of [this.tagElements, this.nodeTagElements]) {
            paths?.classed("resource-tag-fill-hover", group => group.key === hoveredTagKey);
        }
        mouseoverNodes = mouseoverNodes || [];
        var mouseoverNeighbors = mouseoverNodes.flatMap(node => this.getNeighbors(node));
        var selectNeighbors = this.selectedNode ? this.getNeighbors(this.selectedNode) : [];
        var neighbors = [...mouseoverNeighbors, ...selectNeighbors];

        // we modify the styles to highlight selected nodes
        this.nodeElements.attr('class', (node) => {
            var classNames = ['resource-group'];
            if (node.isHidden) {
                classNames.push('resource-group-hidden');
            }
            if (mouseoverNodes.some(mouseoverNode => this.nodeEquals(node, mouseoverNode))) {
                classNames.push('resource-group-hover');
            }
            if (this.nodeEquals(node, this.selectedNode)) {
                classNames.push('resource-group-selected');
            }
            if (neighbors.indexOf(node.id) > -1) {
                classNames.push('resource-group-highlight');
            }
            return classNames.join(' ');
        });
        var highlightedNodes = this.selectedNode ? [...mouseoverNodes, this.selectedNode] : mouseoverNodes;
        this.linkElements.attr('class', link => this.getLinkClass(highlightedNodes, this.selectedNode, link));
        this.routeElements.attr('class', link => this.getLinkClass(highlightedNodes, this.selectedNode, link));
        this.applyFlowedLinks();
        // The calls of the resources that aren't in focus step back.
        this.flowFocus = new Set(highlightedNodes.map(node => node.id));
        this.updateFlowStates();
        this.updateLinkMask();
        if (this.isHierarchical) {
            // A selected resource covers more of the routes that end at it, and their arrows move with it.
            this.updateRoutes();
        }
        // The arrows of the calls stop in front of what a resource covers, which grows when it is selected.
        this.updateFlowGeometry();
    };
};

function prefersReducedMotion() {
    return typeof window !== "undefined" && !!window.matchMedia?.("(prefers-reduced-motion: reduce)").matches;
}

function easeInOut(progress) {
    return progress < 0.5
        ? 4 * progress * progress * progress
        : 1 - Math.pow(-2 * progress + 2, 3) / 2;
}

function round(value) {
    return Math.round(value * 100) / 100;
}
