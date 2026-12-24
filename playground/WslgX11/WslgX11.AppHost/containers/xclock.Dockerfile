FROM mcr.microsoft.com/devcontainers/base:bookworm

RUN apt-get update \
    && DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends x11-apps \
    && rm -rf /var/lib/apt/lists/*

USER vscode
CMD ["xclock", "-update", "1"]
