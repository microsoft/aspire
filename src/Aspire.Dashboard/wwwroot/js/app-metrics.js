import './plotly-basic-4.0.0-rc.0.min.js'

const chartLabelFontSize = 12;
const chartResizeObservers = new Map();

export async function initializeChart(id, traces, exemplarTrace, rangeStartTime, rangeEndTime, serverLocale, chartInterop) {
    registerLocale(serverLocale);

    var chartContainerDiv = document.getElementById(id);
    if (!chartContainerDiv) {
        console.log(`Couldn't find container '${id}' when initializing chart.`);
        return;
    }

    // Reusing a div can create issues with chart lines appearing beyond the end range.
    // Workaround this issue by replacing the chart div. Ensures we start from a new state.
    disposeChart(id);
    var chartDiv = document.createElement("div");
    chartContainerDiv.replaceChildren(chartDiv);

    var themeColors = getThemeColors();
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
            text: traces[i].tooltips,
            hoverinfo: 'text',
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
            t.marker = { size: 4, color: color };
            t.connectgaps = false;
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
        text: exemplarTrace.tooltips,
        hoverinfo: 'text',
        traceData: exemplarTrace.traceData,
        mode: 'markers',
        type: 'scatter',
        marker: {
            size: 9,
            color: themeColors.pointColor,
            // A ring in the surface color separates the marker from the lines and fills underneath.
            line: {
                color: themeColors.backgroundColor,
                width: 2
            }
        },
        hoverlabel: {
            bgcolor: themeColors.pointColor,
            bordercolor: themeColors.pointColor,
            font: { color: themeColors.pointTextColor }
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
        margin: { t: 36, r: 16, b: 36, l: 56 },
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
        hoverlabel: {
            bgcolor: themeColors.surfaceColor,
            bordercolor: themeColors.strokeColor,
            font: {
                family: themeColors.fontFamily,
                color: themeColors.textColor,
                size: 12
            },
            align: 'left'
        },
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
        return;
    }

    if (!isSplit) {
        fixTraceLineRendering(chartDiv);
    }

    // We only want a pointer cursor when the mouse is hovering over an exemplar point.
    // Set the drag layer cursor back to the default and then use plotly_hover/ploty_unhover events to set to pointer.
    var dragLayer = chartDiv.querySelector('.nsewdrag');
    dragLayer.style.cursor = 'default';

    // Use mousedown instead of plotly_click event because plotly_click has issues with updating charts.
    // The current point is tracked by setting it with hover/unhover events and then mousedown uses the current value.
    var currentPoint = null;
    chartDiv.on('plotly_hover', function (data) {
        var point = data.points[0];
        if (point.curveNumber === traces.length) {
            currentPoint = point;
            dragLayer.style.cursor = 'pointer';
        }
    });
    chartDiv.on('plotly_unhover', function (data) {
        var point = data.points[0];
        if (point.curveNumber === traces.length) {
            currentPoint = null;
            dragLayer.style.cursor = 'default';
        }
    });
    chartDiv.addEventListener("mousedown", (e) => {
        if (currentPoint) {
            var point = currentPoint;
            var pointTraceData = point.data.traceData[point.pointIndex];

            var traceId = pointTraceData.traceId;
            var spanId = pointTraceData.spanId;

            // If the exemplar has trace and span details then navigate to the span on click.
            if (traceId && spanId) {
                chartInterop.invokeMethodAsync('ViewSpan', traceId, spanId);
            }
        }
    });

    // Observe the viewport rather than the Plotly element, whose size changes as a result of resizing the plot.
    const resizeObserver = new ResizeObserver(([entry]) => {
        if (chartDiv.isConnected && entry.contentRect.width > 0 && entry.contentRect.height > 0) {
            Plotly.Plots.resize(chartDiv).catch(error => {
                if (chartDiv.isConnected && chartContainerDiv.clientWidth > 0 && chartContainerDiv.clientHeight > 0) {
                    console.error(`Failed to resize metric chart '${id}'.`, error);
                }
            });
        }
    });
    chartResizeObservers.set(id, resizeObserver);
    resizeObserver.observe(chartContainerDiv);
}

export function disposeChart(id) {
    chartResizeObservers.get(id)?.disconnect();
    chartResizeObservers.delete(id);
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

    const nextTraces = [...traces, exemplarTrace];
    const range = [rangeEndTime, rangeStartTime];

    // The live time range moves between metric exports. Updating unchanged trace data makes
    // Plotly recalculate every series and measure the legend on each tick.
    if (nextTraces.length === chartDiv.data.length &&
        nextTraces.every((trace, index) => {
            const current = chartDiv.data[index];
            return valuesEqual(trace.x, current.x) &&
                valuesEqual(trace.y, current.y) &&
                valuesEqual(trace.tooltips, current.text);
        }) &&
        valuesEqual(exemplarTrace.traceData, chartDiv.data.at(-1).traceData,
            (a, b) => a.traceId === b.traceId && a.spanId === b.spanId)) {
        // The axis labels show whole seconds. Don't lay out the graph again for subsecond
        // changes to the time range when there is no new data.
        if (valuesEqual(range, chartDiv.layout.xaxis.range, (a, b) => toAxisSecond(a) === toAxisSecond(b))) {
            return;
        }
        await Plotly.relayout(chartDiv, { 'xaxis.range': range });
    } else {
        await Plotly.update(chartDiv, {
            x: nextTraces.map(trace => trace.x),
            y: nextTraces.map(trace => trace.y),
            text: nextTraces.map(trace => trace.tooltips),
            traceData: nextTraces.map(trace => trace.traceData)
        }, { 'xaxis.range': range });
    }

    if (chartDiv.isConnected && traces[0]?.splitSeriesIndex == null) {
        fixTraceLineRendering(chartDiv);
    }
}

function valuesEqual(left, right, equals = (a, b) => a === b) {
    return left.length === right?.length && left.every((value, index) => equals(value, right[index]));
}

function toAxisSecond(time) {
    return Math.floor(Date.parse(time) / 1000);
}

function getXAxisLayout(themeColors, rangeStartTime, rangeEndTime) {
    return {
        type: 'date',
        range: [rangeEndTime, rangeStartTime],
        fixedrange: true,
        tickformat: "%X",
        showgrid: false,
        zeroline: false,
        showline: true,
        linecolor: themeColors.strokeColor,
        ticks: 'outside',
        ticklen: 4,
        tickcolor: themeColors.strokeColor,
        tickfont: { color: themeColors.mutedTextColor, size: chartLabelFontSize },
        // Vertical crosshair at the hovered point makes it easy to read the time against the axis.
        showspikes: true,
        spikemode: 'across',
        spikesnap: 'data',
        spikethickness: 1,
        spikedash: 'dot',
        spikecolor: themeColors.mutedTextColor
    };
}

// Categorical series palette, validated for color-vision deficiency separation on adjacent
// series in both modes. The dark column is the same hues stepped for a dark surface rather
// than an automatic inversion. Order matters: it's what keeps adjacent series distinguishable.
const lightSeriesColors = ['#2a78d6', '#eb6834', '#1baf7a', '#eda100', '#e87ba4', '#008300', '#6250d6', '#e34948'];
const darkSeriesColors = ['#3987e5', '#d95926', '#199e70', '#c98500', '#d55181', '#008300', '#9085e9', '#e66767'];

function getThemeColors() {
    // Get colors from the current light/dark theme.
    var style = getComputedStyle(document.body);
    var isDark = document.documentElement.dataset.theme === "dark";
    return {
        isDark: isDark,
        series: isDark ? darkSeriesColors : lightSeriesColors,
        backgroundColor: style.getPropertyValue("--colorNeutralBackground2").trim(),
        surfaceColor: style.getPropertyValue("--colorNeutralBackground1").trim(),
        textColor: style.getPropertyValue("--colorNeutralForeground1").trim(),
        mutedTextColor: style.getPropertyValue("--colorNeutralForeground3").trim(),
        gridColor: style.getPropertyValue("--colorNeutralStroke2").trim(),
        strokeColor: style.getPropertyValue("--colorNeutralStroke1").trim(),
        pointColor: style.getPropertyValue("--colorBrandBackground").trim(),
        pointTextColor: style.getPropertyValue("--colorNeutralForegroundOnBrand").trim() || "#ffffff",
        fontFamily: style.fontFamily
    };
}

function withAlpha(hexColor, alpha) {
    // Expects '#rrggbb' from the series palette and returns an rgba() string for translucent fills.
    var r = parseInt(hexColor.substring(1, 3), 16);
    var g = parseInt(hexColor.substring(3, 5), 16);
    var b = parseInt(hexColor.substring(5, 7), 16);
    return `rgba(${r}, ${g}, ${b}, ${alpha})`;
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
    var parent = chartDiv.querySelector(".scatterlayer");

    if (parent?.childNodes.length > 0) {
        for (var i = 1; i < parent.childNodes.length; i++) {
            var child = parent.childNodes[i];
            parent.insertBefore(child, parent.firstChild);
        }

        // Check if there is a trace with points. It should be top most.
        for (var i = 0; i < parent.childNodes.length; i++) {
            var child = parent.childNodes[i];
            if (child.querySelector(".point")) {
                // Append trace to parent to move to the last in the collection.
                parent.appendChild(child);
            }
        }
    }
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
