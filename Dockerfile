# syntax=docker/dockerfile:1.7
# The project targets net10.0 and net11.0; the image ships one of them, the newest by default.
# Build the .NET 10 image with --build-arg DOTNET_VERSION=10.0.
ARG DOTNET_VERSION=11.0
FROM mcr.microsoft.com/dotnet/sdk:${DOTNET_VERSION} AS build
ARG DOTNET_VERSION
WORKDIR /src
# nuget.config adds the fork's GitHub Packages feed for the AgentClientProtocol package.
# The username is a build-arg; the token is mounted as a BuildKit secret so it never lands
# in an image layer. Both are read from the environment by nuget.config's %VAR% credentials.
ARG GITHUB_PACKAGES_USER=""
COPY DaggerAgent.csproj nuget.config ./
RUN --mount=type=secret,id=github_packages_token \
    GITHUB_PACKAGES_USER="$GITHUB_PACKAGES_USER" \
    GITHUB_PACKAGES_TOKEN="$(cat /run/secrets/github_packages_token 2>/dev/null || true)" \
    dotnet restore DaggerAgent.csproj -p:TargetFrameworks=net${DOTNET_VERSION}
COPY . ./
RUN dotnet publish DaggerAgent.csproj -c Release -f net${DOTNET_VERSION} -p:TargetFrameworks=net${DOTNET_VERSION} -o /app/publish /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:${DOTNET_VERSION} AS runtime
WORKDIR /app
COPY --from=build /app/publish ./
ENV ASPNETCORE_URLS=http://0.0.0.0:5090 \
    DAGGER_Server__Host=0.0.0.0 \
    DAGGER_Server__Port=5090 \
    DAGGER_Jobs__ConnectionString="Data Source=/data/jobs.db"
# /data holds the job database; /app/data holds runtime-config.json, where the web UI saves
# endpoints, MCP servers, triggers and Banter settings (it lives under the content root).
VOLUME ["/data", "/app/data", "/app/logs"]
EXPOSE 5090
ENTRYPOINT ["dotnet", "dagger.dll", "serve"]
