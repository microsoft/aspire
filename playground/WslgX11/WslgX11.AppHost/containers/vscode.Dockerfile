FROM mcr.microsoft.com/devcontainers/base:bookworm

# Install VS Code desktop from the Microsoft apt repository:
# https://code.visualstudio.com/docs/setup/linux#_debian-and-ubuntu-based-distributions
RUN apt-get update \
    && DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends ca-certificates gpg wget \
    && wget -qO- https://packages.microsoft.com/keys/microsoft.asc | gpg --dearmor > /usr/share/keyrings/microsoft.gpg \
    && echo "deb [arch=amd64,arm64,armhf signed-by=/usr/share/keyrings/microsoft.gpg] https://packages.microsoft.com/repos/code stable main" > /etc/apt/sources.list.d/vscode.list \
    && apt-get update \
    && DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends \
        code \
        fonts-dejavu \
        libasound2 \
        libgbm1 \
        libgtk-3-0 \
        libnss3 \
        libsecret-1-0 \
        libxkbfile1 \
        libxss1 \
        xdg-utils \
    && rm -rf /var/lib/apt/lists/*

COPY --chmod=755 x11-display.sh /usr/local/bin/x11-display.sh

# WSLc containers run on the WSL kernel, so the `code` launcher detects WSL and blocks on a
# "install VS Code on Windows instead?" [y/N] prompt. This variable is the launcher's opt-out.
ENV DONT_PROMPT_WSL_INSTALL=1

USER vscode
WORKDIR /home/vscode
ENTRYPOINT ["/usr/local/bin/x11-display.sh"]
# --wait keeps the launcher in the foreground until the window closes, so the container lifetime
# tracks the VS Code window. The container has no Chromium sandbox support or GPU, hence
# --no-sandbox and --disable-gpu.
CMD ["code", "--wait", "--new-window", "--no-sandbox", "--disable-gpu", "/home/vscode"]
