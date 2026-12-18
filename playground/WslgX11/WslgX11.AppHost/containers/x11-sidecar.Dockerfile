FROM mcr.microsoft.com/devcontainers/base:bookworm

RUN apt-get update \
    && DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends ca-certificates openssl socat \
    && rm -rf /var/lib/apt/lists/*

COPY --chmod=755 x11-sidecar.sh /usr/local/bin/x11-sidecar.sh

HEALTHCHECK --interval=1s --timeout=2s --start-period=2s --retries=10 \
    CMD test -S /tmp/.X11-unix/X0

ENTRYPOINT ["/usr/local/bin/x11-sidecar.sh"]
