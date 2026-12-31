import './plotly-basic-4.4.0.min.js'

const chartLabelFontSize = 12;
const tooltipEdgeInset = 4;
const tooltipPointOffset = 13;
// How far the time axis can fall behind the time range from the server before it jumps to it instead of moving smoothly.
const maxTimeAxisLag = 1000;
// The shortest time between redraws, in milliseconds, when the time axis moves less than a pixel at a time.
const minSubpixelStepTime = 100;

export async function initializeChart(id, traces, exemplarTrace, rangeStartTime, rangeEndTime, serverLocale, chartInterop) {
    registerLocale(serverLocale);

    var chartContainerDiv = document.getElementById(id);
    if (!chartContainerDiv) {
        console.log(`Couldn't find container '${id}' when initializing chart.`);
        return;
    }

    // Reusing a div can create issues with chart lines appearing beyond the end range.
    // Workaround this issue by replacing the chart div. Ensures we start from a new state.
    var previousChartDiv = chartContainerDiv.firstChild;
    var chartDiv = document.createElement("div");
    chartContainerDiv.replaceChildren(chartDiv);
    if (previousChartDiv) {
        previousChartDiv.resizeObserver?.disconnect();
        purgeChart(previousChartDiv);
    }

    var themeColors = getThemeColors(chartContainerDiv);
    var isSplit = traces[0]?.splitSeriesIndex != null;

    var data = [];
    for (var i = 0; i < traces.length; i++) {
        // The server always sends a localized name, so there is no English fallback here.
        var name = traces[i].name;
        var splitIndex = traces[i].splitSeriesIndex;
        var color = themeColors.series[(splitIndex ?? i) % themeColors.series.length];
        var t = {
            x: traces[i].x,
            y: traces[i].y,
            name: name,
            tooltips: traces[i].tooltips,
            // 'none' hides Plotly's label but still allows point hover events for our tooltip.
            hoverinfo: 'none',
            line: {
                color: color,
                width: 2,
                // Spline gives smooth curves instead of jagged straight segments between ticks.
                // Smoothing is kept moderate (max is 1.3) so curves don't visibly overshoot the
                // actual values, e.g. dipping below zero between two zero-valued points.
                shape: 'spline',
                smoothing: 0.4
            }
        };
        if (splitIndex != null) {
            // Show isolated observations and leave gaps instead of filling missing buckets with zero.
            t.mode = 'lines+markers';
            t.marker = { size: 6, color: color };
            t.connectgaps = false;
            // Show all of a marker at the edge of the graph instead of cutting it in half. Plotly still clips lines, and
            // hides markers that are outside the range.
            t.cliponaxis = false;
            t.line.shape = 'linear';
            const dashStyles = ['solid', 'dash', 'dot', 'dashdot', 'longdash', 'longdashdot'];
            t.line.dash = dashStyles[Math.floor(splitIndex / themeColors.series.length) % dashStyles.length];
        } else {
            t.stackgroup = "one";
            // A translucent fill keeps the stacked areas readable without overpowering the lines.
            t.fillcolor = withAlpha(color, themeColors.isDark ? 0.22 : 0.16);
        }
        data.push(t);
    }

    var points = {
        x: exemplarTrace.x,
        y: exemplarTrace.y,
        name: exemplarTrace.name,
        tooltips: exemplarTrace.tooltips,
        hoverinfo: 'none',
        traceData: exemplarTrace.traceData,
        mode: 'markers',
        type: 'scatter',
        marker: {
            size: 10,
            color: themeColors.pointColor,
            // A ring in the surface color separates the marker from the lines and fills underneath.
            line: {
                color: themeColors.backgroundColor,
                width: 2
            }
        }
    };
    data.push(points);

    var layout = {
        paper_bgcolor: themeColors.backgroundColor,
        plot_bgcolor: themeColors.backgroundColor,
        font: {
            family: themeColors.fontFamily,
            color: themeColors.textColor
        },
        // Top margin leaves room for the legend, which sits above the plot area.
        margin: { t: 36, r: 16, b: 36, l: 48 },
        xaxis: getXAxisLayout(themeColors, rangeStartTime, rangeEndTime),
        yaxis: {
            rangemode: "tozero",
            fixedrange: true,
            automargin: true,
            nticks: 6,
            // Recessive dotted gridlines: they guide the eye without competing with the data.
            showgrid: true,
            gridcolor: themeColors.gridColor,
            gridwidth: 1,
            griddash: 'dot',
            zeroline: false,
            showline: false,
            ticks: '',
            ticklen: 0,
            tickfont: { color: themeColors.mutedTextColor, size: chartLabelFontSize }
        },
        hovermode: "closest",
        // Emit current hover data even if a live redraw leaves the same trace and point indices under the pointer.
        // https://plotly.com/javascript/reference/layout/#layout-hoveranywhere
        hoveranywhere: true,
        showlegend: true,
        legend: {
            orientation: "h",
            x: 0,
            xanchor: "left",
            y: 1.02,
            yanchor: "bottom",
            bgcolor: 'rgba(0,0,0,0)',
            font: {
                color: themeColors.textColor,
                size: chartLabelFontSize
            },
            itemsizing: 'constant',
            itemwidth: 30,
            traceorder: "normal",
            itemclick: false,
            itemdoubleclick: false
        }
    };

    if (isSplit) {
        // Keep the plot usable when a tag has enough values to make the legend scroll.
        layout.legend.maxheight = 0.25;
    }

    // Plotly 4.x flipped the `showSendToCloud` default to true and points `plotlyServerURL`
    // at https://cloud.plotly.com/newchart. That surfaces a "Share Chart" modebar button which
    // uploads the full chart JSON — i.e. the user's telemetry — to a third-party service.
    // `displayModeBar: false` already hides the button today, but these are set explicitly so
    // enabling the modebar later can never silently re-introduce outbound data egress.
    // Neither window.open nor postMessage is governed by our CSP, so this is the only guard.
    // See https://github.com/plotly/plotly.js/blob/master/CHANGELOG.md (v4.0.0 breaking changes).
    var options = {
        scrollZoom: false,
        displayModeBar: false,
        showSendToCloud: false,
        plotlyServerURL: ''
    };

    await Plotly.newPlot(chartDiv, data, layout, options);
    if (!chartDiv.isConnected) {
        purgeChart(chartDiv);
        return;
    }

    const rangeEnd = toAxisTime(rangeStartTime);
    chartDiv.timeAxis = {
        // The time at the end of the axis now, and the time that was last drawn there.
        position: rangeEnd,
        drawn: rangeEnd,
        // The latest end from the server. The axis moves toward it but never past it, because there's no data there yet.
        target: rangeEnd,
        duration: rangeEnd - toAxisTime(rangeEndTime),
        updatedAt: performance.now(),
        // The times of each trace's points from the server. Copy them because the axis moves the points that Plotly has.
        times: [...traces, exemplarTrace].map(trace => [...trace.x]),
        // The traces whose last point stays at the end of the axis, such as the latest rate.
        edgeTraces: getEdgeTraces(traces, rangeEnd),
        scheduled: false
    };

    const afterPlot = () => {
        useLocalClipPaths(chartDiv);
        fixTraceLineRendering(chartDiv);
    };
    afterPlot();
    chartDiv.on('plotly_afterplot', afterPlot);

    const chartTooltip = attachChartTooltip(chartDiv, traces.length, chartInterop);

    // Observe the viewport rather than the Plotly element, whose size changes as a result of resizing the plot.
    const resizeObserver = new ResizeObserver(entries => {
        // Removing the container notifies the observer because its size becomes zero.
        if (!chartDiv.isConnected) {
            resizeObserver.disconnect();
            purgeChart(chartDiv);
            return;
        }

        for (const entry of entries) {
            if (entry.target === chartTooltip.element) {
                chartTooltip.setSize(entry.borderBoxSize[0]);
            } else if (entry.contentRect.width > 0 && entry.contentRect.height > 0) {
                chartTooltip.setViewportSize(entry.contentRect);
                Plotly.Plots.resize(chartDiv).catch(error => {
                    if (chartDiv.isConnected && chartContainerDiv.clientWidth > 0 && chartContainerDiv.clientHeight > 0) {
                        console.error(`Failed to resize metric chart '${id}'.`, error);
                    }
                });
            }
        }
    });
    chartDiv.resizeObserver = resizeObserver;
    resizeObserver.observe(chartContainerDiv);
    resizeObserver.observe(chartTooltip.element, { box: 'border-box' });
}

function purgeChart(chartDiv) {
    chartDiv.hideTooltip?.();

    // Plotly adds window listeners for each chart. They keep the chart and its data in memory after it's
    // removed from the page, until it's purged.
    // Purge in a new task because Plotly throws if a chart is purged while it's being drawn or updated.
    // https://plotly.com/javascript/plotlyjs-function-reference/#plotlypurge
    setTimeout(() => Plotly.purge(chartDiv));
}

function attachChartTooltip(chartDiv, exemplarIndex, chartInterop) {
    const tooltip = document.createElement('div');
    tooltip.className = 'metric-chart-tooltip';
    tooltip.hidden = true;
    tooltip.style.setProperty('--metric-tooltip-side-space', `${tooltipPointOffset + tooltipEdgeInset}px`);

    const title = document.createElement('div');
    title.className = 'metric-chart-tooltip-title';
    const table = document.createElement('table');
    const body = table.createTBody();
    tooltip.append(title, table);
    chartDiv.append(tooltip);

    let chartWidth = chartDiv.clientWidth;
    let chartHeight = chartDiv.clientHeight;
    let tooltipWidth = 0;
    let tooltipHeight = 0;
    let displayedData;
    let displayedColor;
    let currentPoint;
    let pointerInside = false;
    let dismissed = false;

    function setViewportSize({ width, height }) {
        chartWidth = width;
        chartHeight = height;
        positionTooltip();
    }

    function setSize({ inlineSize, blockSize }) {
        tooltipWidth = inlineSize;
        tooltipHeight = blockSize;
        positionTooltip();
    }

    function positionTooltip() {
        if (!currentPoint || !tooltipWidth || !tooltipHeight) {
            return;
        }

        // ResizeObserver supplies the card size so hover events don't force synchronous layout.
        const { xPixel: x, yPixel: y } = currentPoint;
        // The card is narrower than half the graph, so it always fits on one side of the reading.
        const right = x + tooltipPointOffset;
        const fitsRight = right + tooltipWidth <= chartWidth - tooltipEdgeInset;
        const cardTop = Math.max(tooltipEdgeInset, Math.min(y - tooltipHeight / 2, chartHeight - tooltipHeight - tooltipEdgeInset));

        tooltip.style.left = `${fitsRight ? right : x - tooltipPointOffset - tooltipWidth}px`;
        tooltip.style.top = `${cardTop}px`;
        tooltip.style.setProperty('--metric-tooltip-arrow-offset', `${y - cardTop}px`);
        tooltip.dataset.placement = fitsRight ? 'right' : 'left';
    }

    function hideTooltip() {
        if (currentPoint) {
            currentPoint = undefined;
            tooltip.hidden = true;
            chartDiv.classList.remove('metric-chart-exemplar-hovered');
            document.removeEventListener('keydown', dismissOnEscape, true);
        }
    }

    function dismissOnEscape(event) {
        if (event.key === 'Escape') {
            // The resources layout goes home on Escape unless something else has handled it.
            event.preventDefault();
            // Live updates report the reading under a pointer that hasn't moved, which would show the tooltip again.
            dismissed = true;
            hideTooltip();
        }
    }

    chartDiv.on('plotly_hover', ({ points: [point] }) => {
        if (!pointerInside || dismissed) {
            return;
        }

        const trace = point && chartDiv.data[point.curveNumber];
        const tooltipData = trace?.tooltips?.[point.pointIndex];
        if (!tooltipData) {
            hideTooltip();
            return;
        }

        if (tooltipData !== displayedData) {
            displayedData = tooltipData;
            title.hidden = !tooltipData.title;
            title.textContent = tooltipData.title;
            const rows = tooltipData.rows.map(({ label, value }) => {
                const row = document.createElement('tr');
                const heading = document.createElement('th');
                heading.scope = 'row';
                heading.textContent = label;
                row.append(heading, document.createElement('td'));
                row.cells[1].textContent = value;
                return row;
            });
            body.replaceChildren(...rows);
        }

        const isExemplar = point.curveNumber === exemplarIndex;
        // Plotly can report a zero-height percentile band even though the lower band's line is visible.
        let visibleTraceIndex = point.curveNumber;
        while (trace.stackgroup && visibleTraceIndex > 0 &&
            chartDiv.data[visibleTraceIndex].y[point.pointIndex] === 0 &&
            chartDiv.data[visibleTraceIndex - 1].stackgroup === trace.stackgroup) {
            visibleTraceIndex--;
        }
        const color = isExemplar ? trace.marker.color : chartDiv.data[visibleTraceIndex].line.color;
        if (color !== displayedColor) {
            displayedColor = color;
            tooltip.style.setProperty('--metric-series-color', color);
        }
        const pointMoved = currentPoint?.xPixel !== point.xPixel || currentPoint?.yPixel !== point.yPixel;
        currentPoint = point;
        chartDiv.classList.toggle('metric-chart-exemplar-hovered', isExemplar);
        if (tooltip.hidden) {
            tooltip.hidden = false;
            // Hovering doesn't focus the chart, so listen on the document while the tooltip is visible.
            document.addEventListener('keydown', dismissOnEscape, true);
        }
        if (pointMoved) {
            positionTooltip();
        }
    });
    chartDiv.on('plotly_unhover', hideTooltip);
    // Known limitation: the tooltip can't be hovered. This isn't addressed because it's next to the pointer and would block
    // the readings underneath it. Its text is also in the table view, where it can be selected.
    chartDiv.addEventListener('pointerenter', () => { pointerInside = true; });
    chartDiv.addEventListener('pointermove', () => { dismissed = false; }, true);
    chartDiv.addEventListener('pointerleave', () => {
        pointerInside = false;
        hideTooltip();
    });
    // The pointer doesn't leave a chart that's removed or replaced underneath it.
    chartDiv.hideTooltip = hideTooltip;

    // Use mousedown instead of plotly_click because updating the chart can interrupt the click.
    chartDiv.addEventListener('mousedown', () => {
        if (currentPoint?.curveNumber === exemplarIndex) {
            const { traceId, spanId } = chartDiv.data[exemplarIndex].traceData[currentPoint.pointIndex];
            if (traceId && spanId) {
                chartInterop.invokeMethodAsync('ViewSpan', traceId, spanId);
            }
        }
    });

    return { element: tooltip, setViewportSize, setSize };
}

export async function updateChart(id, traces, exemplarTrace, rangeStartTime, rangeEndTime) {
    var chartContainerDiv = document.getElementById(id);
    if (!chartContainerDiv) {
        console.log(`Couldn't find container '${id}' when updating chart.`);
        return;
    }

    var chartDiv = chartContainerDiv.firstChild;
    if (!chartDiv?.data) {
        console.log(`Couldn't find div inside container '${id}' when updating chart. Chart may not have been successfully initialized.`);
        return;
    }

    const timeAxis = chartDiv.timeAxis;
    advanceTimeAxis(timeAxis);
    const rangeEnd = toAxisTime(rangeStartTime);
    const duration = rangeEnd - toAxisTime(rangeEndTime);
    timeAxis.target = rangeEnd;
    if (duration !== timeAxis.duration || Math.abs(rangeEnd - timeAxis.position) > maxTimeAxisLag) {
        // Show a new duration, or the current time after updates were interrupted, right away.
        timeAxis.duration = duration;
        timeAxis.position = rangeEnd;
        timeAxis.drawn = -Infinity;
    }

    const nextTraces = [...traces, exemplarTrace];
    const nextTimes = nextTraces.map(trace => trace.x);
    const edgeTraces = getEdgeTraces(traces, rangeEnd);

    // The live time range moves between metric exports. Updating unchanged trace data makes
    // Plotly recalculate every series and measure the legend on each tick.
    const dataUnchanged = nextTraces.length === chartDiv.data.length &&
        valuesEqual(edgeTraces, timeAxis.edgeTraces) &&
        nextTraces.every((trace, index) => {
            // A point at the end of the axis moves with it, so its time is always different.
            const edgeIndex = edgeTraces.includes(index) ? trace.x.length - 1 : -1;
            return valuesEqual(trace.x, timeAxis.times[index], (a, b, i) => a === b || i === edgeIndex) &&
                valuesEqual(trace.y, chartDiv.data[index].y);
        }) &&
        valuesEqual(exemplarTrace.traceData, chartDiv.data.at(-1).traceData,
            (a, b) => a.traceId === b.traceId && a.spanId === b.spanId);
    timeAxis.times = nextTimes;
    timeAxis.edgeTraces = edgeTraces;

    if (dataUnchanged) {
        // Only our tooltip uses these, so Plotly doesn't need to update.
        nextTraces.forEach((trace, index) => { chartDiv.data[index].tooltips = trace.tooltips; });
    } else {
        timeAxis.drawn = timeAxis.position;
        await Plotly.update(chartDiv, {
            x: nextTimes.map((times, index) => edgeTraces.includes(index)
                ? [...times.slice(0, -2), ...getEdgePointTimes(times, timeAxis.position).map(toPlotlyTime)]
                : times),
            y: nextTraces.map(trace => trace.y),
            tooltips: nextTraces.map(trace => trace.tooltips),
            traceData: nextTraces.map(trace => trace.traceData)
        }, { 'xaxis.range': getTimeAxisRange(timeAxis) });
    }

    if (chartDiv.isConnected) {
        await moveTimeAxis(chartDiv);
    }
}

// Moves the axis to where it should be now, and keeps it moving until it reaches the time range from the server.
//
// The server sends the range a few times a second at uneven intervals, so following it directly looks jerky. Moving at the
// speed of time between updates is smooth, and stops by itself when updates do, such as when metrics are paused.
//
// Each step redraws the graph, so don't draw more often than can be seen. Browsers draw lines and text between pixels, so a
// slow graph looks smoother when it moves a third of a pixel at a time. A 1 minute graph moves fast enough to use whole pixels.
// It's roughly 11 steps a second for a 1 minute graph, 7 for a 5 minute graph and one every few seconds for a 3 hour graph.
async function moveTimeAxis(chartDiv) {
    const timeAxis = chartDiv.timeAxis;
    const timePerPixel = timeAxis.duration / chartDiv._fullLayout.width;
    // The range is in local time, so its duration is zero or negative when the clock goes back within it. The step must still be
    // positive, or the axis never counts as having reached its target and keeps redrawing.
    const timePerStep = Math.max(1, timePerPixel / 3, Math.min(timePerPixel, minSubpixelStepTime));

    advanceTimeAxis(timeAxis);
    if (timeAxis.position - timeAxis.drawn >= timePerStep) {
        timeAxis.drawn = timeAxis.position;
        for (const index of timeAxis.edgeTraces) {
            // Move the points in Plotly's calculated data too. Plotly.update would recalculate every series for each step.
            const { x } = chartDiv.data[index];
            const points = chartDiv.calcdata[index];
            getEdgePointTimes(timeAxis.times[index], timeAxis.position).reverse().forEach((time, i) => {
                x[x.length - 1 - i] = toPlotlyTime(time);
                points[points.length - 1 - i].x = time;
            });
        }

        // Plotly puts the traces back in its own order each time it draws, then fixTraceLineRendering has to move them again.
        // That makes the browser restyle the whole page because of its :has() CSS, which costs more than drawing the graph.
        // The order can't change when only the axis moves, so leave them where they are. Plotly draws before relayout returns.
        const traceLayer = chartDiv.querySelector('.scatterlayer');
        traceLayer.insertBefore = node => node;
        let relayout;
        try {
            relayout = Plotly.relayout(chartDiv, { 'xaxis.range': getTimeAxisRange(timeAxis) });
        } finally {
            delete traceLayer.insertBefore;
        }
        await relayout;
    }

    if (!timeAxis.scheduled && timeAxis.target - timeAxis.drawn >= timePerStep) {
        timeAxis.scheduled = true;
        // Wait until the next step is due instead of checking every frame. The browser doesn't run animation frames in a
        // hidden tab, so nothing is drawn there between updates.
        setTimeout(() => requestAnimationFrame(() => {
            timeAxis.scheduled = false;
            if (chartDiv.isConnected) {
                moveTimeAxis(chartDiv);
            }
        }), timePerStep - (timeAxis.position - timeAxis.drawn));
    }
}

function advanceTimeAxis(timeAxis) {
    const now = performance.now();
    timeAxis.position = Math.min(timeAxis.target, timeAxis.position + now - timeAxis.updatedAt);
    timeAxis.updatedAt = now;
}

function getTimeAxisRange({ position, duration }) {
    return [toPlotlyTime(position - duration), toPlotlyTime(position)];
}

// Gets where to show the last two points of a trace whose last point stays at the end of the axis. The axis can be slightly
// behind the point before it, so that point waits at the end too until the axis catches up. Keep them 1ms apart, which can't
// be seen, because Plotly expects each point in a stacked area to have its own time.
function getEdgePointTimes(times, position) {
    // The axis is drawn at a whole millisecond. Plotly hides a marker that's even a fraction past the end.
    const end = Math.floor(position);
    return times.slice(-2).map((time, index, last) => Math.min(toAxisTime(time), end - (last.length - 1 - index)));
}

function getEdgeTraces(traces, rangeEnd) {
    return [...traces.keys()].filter(index => traces[index].x.length > 0 && toAxisTime(traces[index].x.at(-1)) === rangeEnd);
}

function valuesEqual(left, right, equals = (a, b) => a === b) {
    return left.length === right?.length && left.every((value, index) => equals(value, right[index], index));
}

// Gets a time in milliseconds from its written date and time, ignoring the time zone like Plotly does. The time zones can differ:
// a point has the browser's (2026-12-29T13:21:18.0374086+08:00) and the range has the server's (2026-12-29T13:21:18.0374086Z).
//
// Known limitation: points and the axis range are wrong while the graph includes the moment that daylight saving time ends and
// the clock goes back. 1:59 AM is a minute before the second 1:00 AM, but is written as 59 minutes after it. This isn't addressed
// because it happens once a year, usually in the early hours of a Sunday, and is over once the graph has moved past that moment.
// Plotly doesn't support time zones, so a fix would have to use one UTC offset for the whole graph or create the axis labels here.
function toAxisTime(time) {
    return Date.parse(`${time.replace(/(Z|[+-]\d{2}:\d{2})$/, '')}Z`);
}

// Plotly shows a time as it's written, so leave out the time zone.
function toPlotlyTime(time) {
    return new Date(time).toISOString().slice(0, -1);
}

function useLocalClipPaths(chartDiv) {
    // With a <base> element, Plotly emits url('https://host/metrics?...#clip123xyplot').
    // Use a local SVG fragment so Blazor URL changes don't break clipping between redraws.
    // https://github.com/plotly/plotly.js/issues/5871
    for (const element of chartDiv.querySelectorAll('svg [clip-path]')) {
        const match = /^url\('.+(#[\w-]+)'\)$/.exec(element.getAttribute('clip-path'));
        if (match) {
            element.setAttribute('clip-path', `url(${match[1]})`);
        }
    }
}

function getXAxisLayout(themeColors, rangeStartTime, rangeEndTime) {
    return {
        type: 'date',
        range: [rangeEndTime, rangeStartTime],
        fixedrange: true,
        tickformat: "%X",
        // Avoid measuring each time label for overflow on every live redraw.
        ticklabeloverflow: 'allow',
        showgrid: false,
        zeroline: false,
        showline: true,
        linecolor: themeColors.strokeColor,
        ticks: 'outside',
        ticklen: 4,
        tickcolor: themeColors.strokeColor,
        tickfont: { color: themeColors.mutedTextColor, size: chartLabelFontSize }
    };
}

// Categorical series palette, validated for color-vision deficiency separation on adjacent
// series in both modes. The dark column is the same hues stepped for a dark surface rather
// than an automatic inversion. Order matters: it's what keeps adjacent series distinguishable.
const lightSeriesColors = ['#2a78d6', '#eb6834', '#1baf7a', '#eda100', '#e87ba4', '#008300', '#6250d6', '#e34948'];
const darkSeriesColors = ['#3987e5', '#d95926', '#199e70', '#c98500', '#d55181', '#008300', '#9085e9', '#e66767'];

function getThemeColors(chartContainerDiv) {
    // Get colors from the current light/dark theme.
    var style = getComputedStyle(document.body);
    var isDark = document.documentElement.dataset.theme === "dark";
    return {
        isDark: isDark,
        series: isDark ? darkSeriesColors : lightSeriesColors,
        // Each page sets the color of the surface that its chart sits on.
        backgroundColor: getComputedStyle(chartContainerDiv).getPropertyValue("--metrics-chart-background").trim(),
        textColor: style.getPropertyValue("--colorNeutralForeground1").trim(),
        mutedTextColor: style.getPropertyValue("--colorNeutralForeground3").trim(),
        gridColor: style.getPropertyValue("--colorNeutralStroke2").trim(),
        strokeColor: style.getPropertyValue("--colorNeutralStroke1").trim(),
        pointColor: style.getPropertyValue("--colorBrandBackground").trim(),
        fontFamily: style.fontFamily
    };
}

function withAlpha(hexColor, alpha) {
    const [r, g, b] = parseHexColor(hexColor);
    return `rgba(${r}, ${g}, ${b}, ${alpha})`;
}

function parseHexColor(color) {
    return [1, 3, 5].map(index => parseInt(color.substring(index, index + 2), 16));
}

function fixTraceLineRendering(chartDiv) {
    // In stack area charts Plotly orders traces so the top line area overwrites the line of areas below it.
    // This isn't the effect we want. When the P50, P90 and P99 values are the same, the line displayed is P99
    // on the P50 area.
    //
    // The fix is to reverse the order of traces so the correct line is on top. There isn't a way to do this
    // with CSS because SVG doesn't support z-index. Node order is what determines the rendering order.
    //
    // https://github.com/plotly/plotly.js/issues/6579
    //
    // This runs each time Plotly draws, so only move traces that are in the wrong place.
    const layer = chartDiv.querySelector('.scatterlayer');
    const getIndex = element => chartDiv._fullData.findIndex(trace => element.classList.contains(`trace${trace.uid}`));
    const getOrder = element => {
        const index = getIndex(element);
        // Points for exemplars aren't stacked. They stay on top.
        return chartDiv._fullData[index]?.stackgroup ? -index : 1;
    };
    const traces = [...layer?.children ?? []].sort((a, b) => getOrder(a) - getOrder(b));
    traces.forEach((trace, index) => {
        if (layer.children[index] !== trace) {
            layer.insertBefore(trace, layer.children[index]);
        }
    });
}

function registerLocale(serverLocale) {
    // Register the locale for Plotly.js. This is to enable localization of time format shown by the charts.
    // Changing plotly.js time formatting is better than supplying values from the server which is very difficult to do correctly.

    // Right now necessary changes are to:
    // -Update AM/PM
    // -Update time format to 12/24 hour.
    // -Use the user's culture for day and month names and number separators.
    var locale = {
        moduleType: 'locale',
        name: 'en',
        dictionary: {
            'Click to enter Colorscale title': 'Click to enter Colourscale title'
        },
        format: {
            days: serverLocale.days,
            shortDays: serverLocale.shortDays,
            months: serverLocale.months,
            shortMonths: serverLocale.shortMonths,
            periods: serverLocale.periods,
            dateTime: '%a %b %e %X %Y',
            date: '%d/%m/%Y',
            time: serverLocale.time,
            decimal: serverLocale.decimal,
            thousands: serverLocale.thousands,
            grouping: [3],
            currency: ['$', ''],
            year: '%Y',
            month: '%b %Y',
            dayMonth: '%b %-d',
            dayMonthYear: '%b %-d, %Y'
        }
    };
    Plotly.register(locale);
}
