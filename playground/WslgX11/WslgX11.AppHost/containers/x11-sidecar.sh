#!/bin/bash
# Serves /tmp/.X11-unix/X0 on the shared volume and forwards each X11 client connection over TLS, through the Aspire
# container tunnel, to the x11-host bridge in the WSL distribution. The bridge requires the bearer token as the first
# line of each stream:
#   <X11_TOKEN>\n<X11 connection setup and requests...>
set -euo pipefail

if [ "${1:-}" = "connect" ]; then
    # Invoked once per X11 client connection by the listener below. `exec` hands this connection's stdout to socat
    # so the connection closes as soon as the TLS side does (for example, when the bridge rejects the token), rather
    # than waiting for the token writer that is still reading the client's input. `nodelay` and `-b 65536` match
    # the bridge: X11 is dominated by small round trips, and large image uploads benefit from bigger transfers.
    exec socat -b 65536 STDIO "OPENSSL-CONNECT:${X11_HOST}:${X11_PORT},cafile=${X11_CA_FILE},verify=1,nodelay" \
        < <(printf '%s\n' "$X11_TOKEN"; exec cat)
fi

: "${X11_HOST:?X11_HOST must be set to the host of the x11-host endpoint}"
: "${X11_PORT:?X11_PORT must be set to the port of the x11-host endpoint}"
: "${X11_TOKEN:?X11_TOKEN must be set to the x11-host bearer token}"
: "${X11_CA_FILE:?X11_CA_FILE must be set to the trusted developer certificate bundle}"

# Restore the standard sticky-bit permissions on the shared volume and replace any stale X0 left by a previous run.
chmod 1777 /tmp/.X11-unix

# `pipes` gives each connection process separate stdin and stdout pipes, so the token writer holding stdin can't keep
# the client connection open after socat exits.
exec socat -b 65536 UNIX-LISTEN:/tmp/.X11-unix/X0,mode=0777,unlink-early,fork "EXEC:$0 connect,pipes"
