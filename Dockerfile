# All images: docker build --target <api|controller|session-claude> .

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
ARG REGISTRY=docker.io/chemsorly
ENV DOTNET_EnableDiagnostics=0 Agents__claude__Image=$REGISTRY/cloud-agent-session-claude:$COMMIT
ENTRYPOINT ["dotnet", "CloudAgent.Controller.dll"]

# Pinned release files, compared with the SHA-256 their projects publish.
FROM --platform=$BUILDPLATFORM ubuntu:26.04 AS download
RUN apt-get update && apt-get install -y --no-install-recommends ca-certificates curl xz-utils && rm -rf /var/lib/apt/lists/*
COPY --chmod=755 docker/fetch.sh /usr/local/bin/fetch

FROM download AS node
ARG TARGETARCH
ARG NODE_VERSION=26.15.1
ARG NODE_SHA256_AMD64=382e7f8a496c242fcfa2063d23d7904cb5b0629a6cb059e26548f047511e41ae
ARG NODE_SHA256_ARM64=47740c479c839dec174bfffccda8207540211c4d33031759fa168472f2fa6420
RUN case "$TARGETARCH" in \
        amd64) fetch "https://nodejs.org/dist/v${NODE_VERSION}/node-v${NODE_VERSION}-linux-x64.tar.xz" $NODE_SHA256_AMD64 ;; \
        arm64) fetch "https://nodejs.org/dist/v${NODE_VERSION}/node-v${NODE_VERSION}-linux-arm64.tar.xz" $NODE_SHA256_ARM64 ;; \
    esac && rm -r /out/include /out/share /out/*.md

FROM download AS uv
ARG TARGETARCH
ARG UV_VERSION=0.14.0
ARG UV_SHA256_AMD64=5ef099434875a9c9178db4c6d058b829f9b0619aaf9258ee38dec848acc216b9
ARG UV_SHA256_ARM64=8c02faed8eca1fba99194a9ee56c4795ff78d894bb28559cc2898257d7a88fef
RUN case "$TARGETARCH" in \
        amd64) fetch "https://github.com/astral-sh/uv/releases/download/${UV_VERSION}/uv-x86_64-unknown-linux-gnu.tar.gz" $UV_SHA256_AMD64 ;; \
        arm64) fetch "https://github.com/astral-sh/uv/releases/download/${UV_VERSION}/uv-aarch64-unknown-linux-gnu.tar.gz" $UV_SHA256_ARM64 ;; \
    esac

FROM download AS claude
ARG TARGETARCH
ARG CLAUDE_AGENT_ACP_VERSION=0.120.1
ARG CLAUDE_AGENT_ACP_SHA256_AMD64=2822464cf5d98510b2e46c8dee2586e0947236dc78f5e28d3cd47ea698a2327f
ARG CLAUDE_AGENT_ACP_SHA256_ARM64=f6df703241e91656c9283fe3acfed5fcbd9137d419cf3e939e3f500356915972
RUN url="https://github.com/agentclientprotocol/claude-agent-acp/releases/download/v${CLAUDE_AGENT_ACP_VERSION}/claude-agent-acp-linux" && \
    case "$TARGETARCH" in \
        amd64) STRIP=0 fetch "$url-x64.tar.gz" $CLAUDE_AGENT_ACP_SHA256_AMD64 ;; \
        arm64) STRIP=0 fetch "$url-arm64.tar.gz" $CLAUDE_AGENT_ACP_SHA256_ARM64 ;; \
    esac

# What every session has. All of it belongs to root, so the agent can't change it.
FROM ubuntu:26.04 AS session
RUN apt-get update && \
    apt-get install -y --no-install-recommends ca-certificates curl git libatomic1 libicu78 ripgrep sudo && \
    rm -rf /var/lib/apt/lists/* && \
    echo 'ubuntu ALL=(ALL) NOPASSWD:ALL' > /etc/sudoers.d/ubuntu && chmod 440 /etc/sudoers.d/ubuntu && \
    install -d -o ubuntu -g ubuntu /drive
COPY --from=node /out/ /usr/local/
COPY --from=uv /out/ /usr/local/bin/
# For our runner only, and not on the path of the agent.
COPY --from=mcr.microsoft.com/dotnet/aspnet:11.0.1-resolute /usr/share/dotnet/ /opt/cloud-agent/dotnet/
COPY --chmod=755 docker/user-apt.sh /usr/local/bin/user-apt
ENV HOME=/drive/home DOTNET_EnableDiagnostics=0
USER ubuntu
WORKDIR /drive
ENTRYPOINT ["/opt/cloud-agent/dotnet/dotnet", "/opt/cloud-agent/runner/cloud-agent-runner.dll"]

FROM session AS session-claude
COPY --from=claude /out/ /opt/claude-agent-acp/
ENV AGENT_COMMAND=/opt/claude-agent-acp/claude-agent-acp \
    CLAUDE_AGENT_ACP_PROTOCOL=v1 \
    DISABLE_UPDATES=1 \
    DISABLE_AUTOUPDATER=1
# The last layer: an update of ours loads only this one.
COPY --from=build /out/Runner/ /opt/cloud-agent/runner/
