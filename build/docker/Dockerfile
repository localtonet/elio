# Elio in a container, serving only its web version (see docs/web.md).
#
#   docker build -t elio-web build/docker
#   docker run -d --name elio -p 127.0.0.1:47910:47910 -v elio:/data -e ELIO_VAULT_PASSWORD=... elio-web
#   docker logs elio        (the setup code)
#
# It takes the published program of a release, so there is nothing to compile here, and nothing to keep in step with
# the sources. The web version itself is downloaded by that program on its first start, into the volume.

FROM debian:bookworm-slim AS fetch
# A version such as 0.6.0, or "latest".
ARG VERSION=latest
ARG TARGETARCH
RUN apt-get update && apt-get install -y --no-install-recommends ca-certificates curl
RUN set -eu; \
    case "${TARGETARCH:-$(dpkg --print-architecture)}" in \
      amd64) arch=x64 ;; \
      arm64) arch=arm64 ;; \
      *) echo "There is no Elio for this processor." >&2; exit 1 ;; \
    esac; \
    from=https://github.com/localtonet/elio/releases; \
    if [ "$VERSION" = latest ]; then from=$from/latest/download; else from=$from/download/v$VERSION; fi; \
    curl -fsSL -O "$from/elio-linux-$arch.tar.gz" -O "$from/SHA256SUMS"; \
    grep " elio-linux-$arch.tar.gz\$" SHA256SUMS | sha256sum -c -; \
    mkdir /elio; \
    tar -xzf "elio-linux-$arch.tar.gz" -C /elio --strip-components=1

FROM debian:bookworm-slim
# What the program takes from the system: certificates for HTTPS, ICU for .NET and fontconfig for Avalonia.
RUN apt-get update \
    && apt-get install -y --no-install-recommends ca-certificates libicu72 libfontconfig1 \
    && rm -rf /var/lib/apt/lists/* \
    && useradd --create-home elio \
    && mkdir /data \
    && chown elio:elio /data
COPY --from=fetch /elio/ /opt/elio/
USER elio
ENV ELIO_DATA_DIR=/data
VOLUME /data
EXPOSE 47910
# Every address of the container; which of the computer's reach it is what "docker run -p" says.
ENTRYPOINT ["/opt/elio/elio", "--web", "--listen", "0.0.0.0"]
