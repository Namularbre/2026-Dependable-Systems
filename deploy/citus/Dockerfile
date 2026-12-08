# Citus for amd64 AND arm64 (Raspberry Pi cluster).
#
# citusdata/citus:13.0 only exists for amd64: on an arm64 node it fails with
# "exec /usr/local/bin/docker-entrypoint.sh: exec format error". This image is the same thing built from source on
# the official multi-arch postgres image (Debian, like citusdata/citus, so the data directory and collations match).
# Adapted from github.com/citusdata/docker (Apache 2.0). Built and pushed by .github/workflows/citus-image.yml as
# ghcr.io/<owner>/citus:13.0.3-pg17.
#
#   docker buildx build --platform linux/amd64,linux/arm64 -t <registry>/citus:13.0.3-pg17 --push deploy/citus
ARG PG_MAJOR=17

FROM postgres:${PG_MAJOR}-bookworm AS build
ARG PG_MAJOR
ARG CITUS_VERSION=13.0.3
RUN apt-get update \
 && apt-get install -y --no-install-recommends \
      build-essential ca-certificates curl "postgresql-server-dev-${PG_MAJOR}" \
      libcurl4-openssl-dev libkrb5-dev liblz4-dev libzstd-dev libssl-dev libicu-dev libxml2-dev libxslt1-dev \
 && rm -rf /var/lib/apt/lists/*
WORKDIR /src
RUN curl -fsSL "https://github.com/citusdata/citus/archive/v${CITUS_VERSION}.tar.gz" | tar xz --strip-components=1 \
 && ./configure --with-security-flags \
 # with_llvm=no: no JIT bitcode, so the build does not depend on the clang/llvm version postgres was built with.
 && make -j"$(nproc)" with_llvm=no \
 && make install with_llvm=no DESTDIR=/out

FROM postgres:${PG_MAJOR}-bookworm
ARG PG_MAJOR
ARG CITUS_VERSION=13.0.3
LABEL org.opencontainers.image.title="citus" \
      org.opencontainers.image.version="${CITUS_VERSION}" \
      org.opencontainers.image.description="Citus ${CITUS_VERSION} on PostgreSQL, multi-arch (amd64, arm64)" \
      org.opencontainers.image.licenses="AGPL-3.0-only"

# libcurl is the only runtime library of Citus that the postgres image does not already have.
RUN apt-get update \
 && apt-get install -y --no-install-recommends libcurl4 \
 && rm -rf /var/lib/apt/lists/*
COPY --from=build /out/ /
# Fail the build, not the pod, if a library citus.so needs is missing.
RUN ! ldd "/usr/lib/postgresql/${PG_MAJOR}/lib/citus.so" | grep "not found"

# Same setup as citusdata/citus: load citus, create the extension at initdb, keep PGPASSWORD for worker connections.
RUN echo "shared_preload_libraries='citus'" >> /usr/share/postgresql/postgresql.conf.sample \
 && sed -i "/unset PGPASSWORD/d" /usr/local/bin/docker-entrypoint.sh
COPY 001-create-citus-extension.sql /docker-entrypoint-initdb.d/
