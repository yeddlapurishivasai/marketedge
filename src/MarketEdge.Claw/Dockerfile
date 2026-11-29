FROM rust:1.100-trixie AS rust-build
WORKDIR /build
COPY Cargo.toml Cargo.lock ./
COPY src ./src
COPY prompts/long-swing-selection.md ./prompts/long-swing-selection.md
COPY prompts/long-swing-screen.md ./prompts/long-swing-screen.md
COPY python/yahoo_candles.py ./python/yahoo_candles.py
RUN --mount=type=cache,target=/usr/local/cargo/registry \
    cargo build --release --locked && \
    install -m 755 target/release/marketedge-swing-shadow /marketedge-runner

FROM ghcr.io/zeroclaw-labs/zeroclaw@sha256:d3f567f253eb1de4dd89bc41730ff954f45958862c29465c21ec46d5c2387fd1 AS planner
COPY --from=rust-build /marketedge-runner /usr/local/bin/marketedge-swing-shadow

FROM python:3.12-slim-trixie AS python-build
RUN apt-get update && \
    apt-get install -y --no-install-recommends gcc libc6-dev && \
    rm -rf /var/lib/apt/lists/*
COPY python/requirements.txt /tmp/requirements.txt
RUN python -m venv /opt/marketedge/python && \
    /opt/marketedge/python/bin/pip install --no-cache-dir --no-deps -r /tmp/requirements.txt && \
    /opt/marketedge/python/bin/pip check

FROM python:3.12-slim-trixie AS executor
RUN apt-get update && \
    apt-get install -y --no-install-recommends ca-certificates libssl3t64 && \
    rm -rf /var/lib/apt/lists/*
COPY --from=python-build /opt/marketedge/python /opt/marketedge/python
COPY --from=rust-build /marketedge-runner /usr/local/bin/marketedge-swing-shadow
ENV MARKETEDGE_CLAW_PYTHON=/opt/marketedge/python/bin/python HOME=/tmp
USER 65534:65534
ENTRYPOINT ["/usr/local/bin/marketedge-swing-shadow"]
CMD ["paper-monitor"]
