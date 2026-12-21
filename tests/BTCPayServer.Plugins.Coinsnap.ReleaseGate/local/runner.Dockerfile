# The gate's own process: the pinned .NET SDK plus a Docker CLI, so the gate can start its fault proxy
# through the host's Docker daemon (the socket is mounted at run time).
FROM mcr.microsoft.com/dotnet/sdk:10.0.203
COPY --from=docker:27-cli /usr/local/bin/docker /usr/local/bin/docker
RUN apt-get update && apt-get install -y --no-install-recommends ca-certificates curl && rm -rf /var/lib/apt/lists/*
