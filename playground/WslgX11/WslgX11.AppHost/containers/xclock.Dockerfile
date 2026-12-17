FROM mcr.microsoft.com/devcontainers/base:bookworm

RUN apt-get update \
    && DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends x11-apps \
    && rm -rf /var/lib/apt/lists/*

COPY --chmod=755 x11-display.sh /usr/local/bin/x11-display.sh

USER vscode
ENTRYPOINT ["/usr/local/bin/x11-display.sh"]
CMD ["xclock", "-update", "1"]
