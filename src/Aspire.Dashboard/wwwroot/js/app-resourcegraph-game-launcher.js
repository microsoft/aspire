// Launches Aspire Outage, the game played on the resource graph. The game is much larger than this file and is rarely
// played, so it's loaded only when it's launched.

const attachedGraphs = new WeakSet();

/**
 * Whether a key press on the focused graph starts the game. Keys typed in a control inside the graph, such as the zoom
 * buttons, stay with that control.
 */
export function isLaunchKey(event) {
    return (event.key === 'o' || event.key === 'O') &&
        !event.repeat && !event.ctrlKey && !event.metaKey && !event.altKey &&
        !event.target?.closest?.('a, button, fluent-button, [role="button"], input, textarea, select, [contenteditable=""], [contenteditable="true"]');
}

/** Wires up the graph's Play button and the O key on the focused graph. */
export function attachResourceGraphGame(graph, strings) {
    const svg = typeof graph?.svg?.node === 'function' ? graph.svg.node() : null;
    const container = svg?.closest?.('.resource-graph-container');
    if (!container || attachedGraphs.has(svg)) {
        return;
    }
    attachedGraphs.add(svg);

    const launch = async (opener) => {
        const game = await import('./app-resourcegraph-game.js')
            .catch((error) => console.error('Failed to load Aspire Outage.', error));
        // The graph can be rendered again while the game loads.
        if (svg.isConnected) {
            game?.launchGame(graph, svg, opener, strings);
        }
    };

    // The container outlives this SVG when the graph is rendered again, hence the isConnected checks. stopPropagation
    // keeps the key from reaching the dashboard's global shortcuts.
    const onKeyDown = (event) => {
        if (svg.isConnected && isLaunchKey(event)) {
            event.preventDefault();
            event.stopPropagation();
            return launch(null);
        }
    };
    const onPlayClick = (event) => {
        if (svg.isConnected) {
            return launch(event.currentTarget);
        }
    };

    container.addEventListener('keydown', onKeyDown);
    container.querySelector('.graph-game')?.addEventListener('click', onPlayClick);
}
