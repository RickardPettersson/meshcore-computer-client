# syntax=docker/dockerfile:1
# MeshCore.Web in a container (docs/KUBERNETES-PLAN.md, K-04): what build/package.ps1 publishes for Linux, in <arch>/web
# of the context (build/docker/build-images.ps1). See api.Dockerfile for the base image.
FROM mcr.microsoft.com/dotnet/runtime-deps:10.0-noble-chiseled-extra

ARG TARGETARCH
ARG VERSION=dev
LABEL org.opencontainers.image.title="MeshCore Computer Client website" \
      org.opencontainers.image.description="The website of MeshCore Computer Client; it reaches everything through the API" \
      org.opencontainers.image.source="https://github.com/RickardPettersson/meshcore-computer-client" \
      org.opencontainers.image.licenses="MIT" \
      org.opencontainers.image.version="${VERSION}"

WORKDIR /app
COPY ${TARGETARCH}/web/ /app/
COPY --chmod=0755 ${TARGETARCH}/web/MeshCore.Web /app/MeshCore.Web

# Container mode (K-03): console logs, no files written, plain HTTP on 8080 (the ingress has the certificate).
# /tmp must be writable and not noexec (native libraries unpack there); the base image's ASPNETCORE_HTTP_PORTS is
# cleared, as the program sets its own port.
ENV MeshCore__Container=true \
    DOTNET_BUNDLE_EXTRACT_BASE_DIR=/tmp/.net \
    ASPNETCORE_HTTP_PORTS=

USER 1654
EXPOSE 8080
ENTRYPOINT ["/app/MeshCore.Web"]
