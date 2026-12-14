# syntax=docker/dockerfile:1
# MeshCore.Api in a container (docs/KUBERNETES-PLAN.md, K-04). Nothing is compiled here: the context holds what
# build/package.ps1 publishes for Linux (build/docker/build-images.ps1 puts it in <arch>/api), so the image and the
# packages hold the same program. Self-contained, so the base is only what .NET needs from the system; "extra" adds
# ICU and time zone data. No shell, no package manager; runs as the image's non-root user (uid 1654).
FROM mcr.microsoft.com/dotnet/runtime-deps:10.0-noble-chiseled-extra

ARG TARGETARCH
ARG VERSION=dev
LABEL org.opencontainers.image.title="MeshCore Computer Client API" \
      org.opencontainers.image.description="The radio, the database and the REST API of MeshCore Computer Client" \
      org.opencontainers.image.source="https://github.com/RickardPettersson/meshcore-computer-client" \
      org.opencontainers.image.licenses="MIT" \
      org.opencontainers.image.version="${VERSION}"

WORKDIR /app
COPY ${TARGETARCH}/api/ /app/
COPY --chmod=0755 ${TARGETARCH}/api/MeshCore.Api /app/MeshCore.Api

# Container mode (K-03): console logs, no files written, the website's endpoint on 8080 and the bridge's on 8083.
# The program unpacks its native libraries (SQLite, SkiaSharp) to /tmp on start: give the pod a writable /tmp
# (an emptyDir; not mounted noexec) even with a read-only root file system. The base image's ASPNETCORE_HTTP_PORTS
# is cleared: the program sets its own ports.
ENV MeshCore__Container=true \
    DOTNET_BUNDLE_EXTRACT_BASE_DIR=/tmp/.net \
    ASPNETCORE_HTTP_PORTS=

USER 1654
EXPOSE 8080 8083
ENTRYPOINT ["/app/MeshCore.Api"]
