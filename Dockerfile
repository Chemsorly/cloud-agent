# syntax=docker/dockerfile:1
# All images: docker build --target <api|controller|session-claude|session-opencode> .

# Our programs are the same for every processor, so they are built once, on the processor of the build machine.
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:11.0.101 AS build
WORKDIR /src
COPY Directory.Build.props Directory.Packages.props global.json ./
COPY src/ src/
# The web app compares this with the version of the API.
ARG COMMIT=local
RUN for project in Api Controller Runner; do \
        dotnet publish src/CloudAgent.$project -c Release -o /out/$project \
            -p:UseAppHost=false -p:InformationalVersion=$COMMIT -p:IncludeSourceRevisionInInformationalVersion=false || exit 1; \
    done

FROM mcr.microsoft.com/dotnet/aspnet:11.0.1-resolute-chiseled AS api
# The API names its two ports itself.
ENV ASPNETCORE_HTTP_PORTS=
WORKDIR /app
COPY --from=build /out/Api/ ./
ENV DOTNET_EnableDiagnostics=0
ENTRYPOINT ["dotnet", "CloudAgent.Api.dll"]

FROM mcr.microsoft.com/dotnet/aspnet:11.0.1-resolute-chiseled AS controller
WORKDIR /app
COPY --from=build /out/Controller/ ./
# Sessions run the image that was built together with this one, so runner and API always match.
ARG COMMIT=local
ARG REPOSITORY=docker.io/chemsorly/cloud-agent
ENV DOTNET_EnableDiagnostics=0 \
    Agents__claude__Image=$REPOSITORY:cloud-agent-session-claude-$COMMIT \
    Agents__opencode__Image=$REPOSITORY:cloud-agent-session-opencode-$COMMIT
ENTRYPOINT ["dotnet", "CloudAgent.Controller.dll"]

# The agents, with the checksums their projects publish. Only the one for the processor of the image is loaded.
FROM scratch AS claude-amd64
ADD --unpack=true --checksum=sha256:2822464cf5d98510b2e46c8dee2586e0947236dc78f5e28d3cd47ea698a2327f https://github.com/agentclientprotocol/claude-agent-acp/releases/download/v0.120.1/claude-agent-acp-linux-x64.tar.gz /agent/
FROM scratch AS claude-arm64
ADD --unpack=true --checksum=sha256:f6df703241e91656c9283fe3acfed5fcbd9137d419cf3e939e3f500356915972 https://github.com/agentclientprotocol/claude-agent-acp/releases/download/v0.120.1/claude-agent-acp-linux-arm64.tar.gz /agent/
FROM claude-$TARGETARCH AS claude
FROM scratch AS opencode-amd64
ADD --unpack=true --checksum=sha256:da3079ad0a80fa2c4c751ac5a14e1d6f7877f2529cbc417a039fe563e7171c60 https://github.com/anomalyco/opencode/releases/download/v2.7.0/opencode-linux-x64.tar.gz /agent/
FROM scratch AS opencode-arm64
ADD --unpack=true --checksum=sha256:15ed34ebf68256a86b808ccbd99d32e9ab654186487c06d8199acb662edb498a https://github.com/anomalyco/opencode/releases/download/v2.7.0/opencode-linux-arm64.tar.gz /agent/
FROM opencode-$TARGETARCH AS opencode

# What every session has. All of it belongs to root, so the agent can't change it.
FROM ubuntu:26.04 AS session
RUN apt-get update && \
    apt-get install -y --no-install-recommends ca-certificates curl g++ gcc git libatomic1 libc6-dev libicu78 make ripgrep sudo && \
    rm -rf /var/lib/apt/lists/* && \
    echo 'ubuntu ALL=(ALL) NOPASSWD:ALL' > /etc/sudoers.d/ubuntu && chmod 440 /etc/sudoers.d/ubuntu && \
    install -d -o ubuntu -g ubuntu /drive
COPY --from=node:26.15.1-trixie-slim /usr/local/bin/ /usr/local/bin/
COPY --from=node:26.15.1-trixie-slim /usr/local/lib/node_modules/ /usr/local/lib/node_modules/
COPY --from=ghcr.io/astral-sh/uv:0.14.0 /uv /uvx /usr/local/bin/
# For our runner only, and not on the path of the agent.
COPY --from=mcr.microsoft.com/dotnet/aspnet:11.0.1-resolute /usr/share/dotnet/ /opt/cloud-agent/dotnet/
COPY --chmod=755 docker/user-apt.sh /usr/local/bin/user-apt
COPY docker/gitconfig /etc/gitconfig
ENV HOME=/drive/home DOTNET_EnableDiagnostics=0
USER ubuntu
WORKDIR /drive
ENTRYPOINT ["/opt/cloud-agent/dotnet/dotnet", "/opt/cloud-agent/runner/cloud-agent-runner.dll"]

FROM session AS session-claude
COPY --from=claude --chown=0:0 /agent/ /opt/claude-agent-acp/
# Newer models only get the tools for the list of tasks when they are switched on, and the chat shows that list.
ENV AGENT_COMMAND=/opt/claude-agent-acp/claude-agent-acp \
    CLAUDE_AGENT_ACP_PROTOCOL=v1 \
    CLAUDE_CODE_ENABLE_TODO_TOOLS=1 \
    DISABLE_UPDATES=1 \
    DISABLE_AUTOUPDATER=1
# The last layer: an update of ours loads only this one.
COPY --from=build /out/Runner/ /opt/cloud-agent/runner/

FROM session AS session-opencode
COPY --from=opencode --chown=0:0 /agent/ /opt/opencode/
# Everything OpenCode knows. The runner takes the models of the configuration out of it, and OpenCode gets only those.
ADD --chmod=644 https://models.dev/api.json /opt/opencode/models.json
ENV AGENT_COMMAND="/opt/opencode/opencode acp" \
    OPENCODE_MODELS_PATH=/drive/home/.config/opencode/models.json \
    OPENCODE_DISABLE_MODELS_FETCH=1
COPY --from=build /out/Runner/ /opt/cloud-agent/runner/
