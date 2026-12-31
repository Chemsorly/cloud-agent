# The session image with the scripted agent in place of a real one, to try everything on a cluster without a login. Based on
# the target "session" and with the runner of the target "session-claude", see the workflow for the commands.
ARG BASE
ARG SESSION
FROM mcr.microsoft.com/dotnet/sdk:11.0.101 AS build
WORKDIR /src
COPY Directory.Build.props Directory.Packages.props global.json ./
COPY tests/CloudAgent.FakeAgent/ tests/CloudAgent.FakeAgent/
RUN dotnet publish tests/CloudAgent.FakeAgent -c Release -o /out -p:UseAppHost=false

FROM $SESSION AS session

FROM $BASE
COPY --from=session /opt/cloud-agent/runner/ /opt/cloud-agent/runner/
COPY --from=build /out/ /opt/fake-agent/
ENV AGENT_COMMAND="/opt/cloud-agent/dotnet/dotnet /opt/fake-agent/CloudAgent.FakeAgent.dll"
