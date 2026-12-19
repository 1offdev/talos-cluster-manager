# syntax=docker/dockerfile:1
FROM mcr.microsoft.com/dotnet/sdk:11.0.101@sha256:6a14ece77c00a311b43289dd63ba7ae5aec70242374648fb9c32e629a1434f7d AS build
WORKDIR /src
COPY global.json Directory.Build.props ./
COPY Manager/Manager.csproj Manager/packages.lock.json Manager/
# The Razor SDK infers the framework assets package from the presence of components.
COPY Manager/Components/App.razor Manager/Components/
RUN --mount=type=cache,target=/root/.nuget/packages dotnet restore Manager --locked-mode
COPY Manager/ Manager/
ARG MANAGER_RELEASE
RUN --mount=type=cache,target=/root/.nuget/packages dotnet publish Manager --no-restore -c Release -o /out -p:ManagerRelease="$MANAGER_RELEASE"
# Run on the target architecture so the installer also exercises every binary.
RUN TALOS_MANAGER_TOOLS=/tools dotnet /out/Manager.dll --install-tools && chmod -R a+rX /tools

FROM mcr.microsoft.com/dotnet/aspnet:11.0.1@sha256:ec42ae2b180bd5ac1bb71d9aa746edacde13428a75ebc4d859917742a63edc30 AS runtime
WORKDIR /app
RUN test -x /usr/bin/script && test -x /bin/stty || (apt-get update && apt-get install -y --no-install-recommends bsdutils coreutils && rm -r /var/lib/apt/lists/*)
ENV ASPNETCORE_HTTP_PORTS=5080 \
    HOME=/state \
    TALOS_MANAGER_HOME=/state/data \
    TALOS_MANAGER_KEYS=/state/keys \
    TALOS_MANAGER_TOOLS=/opt/manager-tools \
    TALOS_MANAGER_BUNDLED=1
RUN mkdir -p /state/data /state/keys /state/.cache && chown -R app:app /state && chmod 700 /state/data /state/keys /state/.cache
COPY --link --from=build /out/ ./
COPY --link --from=build /tools/ /opt/manager-tools/
COPY LICENSE THIRD-PARTY.md /app/
COPY notices/ /app/notices/
LABEL org.opencontainers.image.title="Talos Cluster Manager" \
      org.opencontainers.image.description="Self-hosted Talos Kubernetes cluster management for VMware vCenter" \
      org.opencontainers.image.licenses="0BSD"
USER 1654:1654
RUN dotnet Manager.dll --check-tools
EXPOSE 5080
HEALTHCHECK --interval=30s --timeout=8s --start-period=20s --retries=3 CMD ["dotnet", "Manager.dll", "--healthcheck"]
ENTRYPOINT ["dotnet", "Manager.dll"]
