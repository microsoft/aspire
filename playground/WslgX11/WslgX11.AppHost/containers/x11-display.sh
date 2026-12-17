#!/bin/sh
# Derive DISPLAY from the Aspire-provided X11 endpoint, then run the requested command.
#
# X11 clients connect to TCP port 6000 + N for DISPLAY=host:N
# (https://www.x.org/releases/X11R7.7/doc/man/man7/X.7.xhtml#heading5). The Aspire container
# tunnel publishes the host endpoint on a port that DCP allocates, so the display number has to
# be computed from that port, e.g. X11_HOST=aspire.dev.internal X11_PORT=43127 -> DISPLAY=aspire.dev.internal:37127.
set -eu

: "${X11_HOST:?X11_HOST must be set to the host of the x11 endpoint}"
: "${X11_PORT:?X11_PORT must be set to the port of the x11 endpoint}"

if [ "$X11_PORT" -lt 6000 ]; then
    echo "x11-display: X11_PORT=$X11_PORT is below 6000 and cannot be expressed as an X11 display number." >&2
    exit 1
fi

DISPLAY="${X11_HOST}:$((X11_PORT - 6000))"
export DISPLAY
echo "x11-display: DISPLAY=$DISPLAY"

exec "$@"
