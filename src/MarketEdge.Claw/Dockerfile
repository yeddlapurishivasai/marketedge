FROM rust:1.100-trixie AS rust-build
WORKDIR /build
COPY Cargo.toml Cargo.lock ./
COPY src ./src
COPY prompts/long-swing-selection.md ./prompts/long-swing-selection.md
COPY prompts/long-swing-screen.md ./prompts/long-swing-screen.md
COPY prompts/long-swing-review.md ./prompts/long-swing-review.md
COPY python/yahoo_candles.py ./python/yahoo_candles.py
RUN --mount=type=cache,target=/usr/local/cargo/registry \
    cargo build --release --locked && \
    install -m 755 target/release/marketedge-swing-shadow /marketedge-runner

FROM rust-build AS aca-planner-runner
COPY examples/india-context.json examples/india-selection.json ./examples/
RUN --mount=type=cache,target=/usr/local/cargo/registry \
    cargo test --release --locked --bin marketedge-swing-shadow

FROM ghcr.io/zeroclaw-labs/zeroclaw@sha256:d3f567f253eb1de4dd89bc41730ff954f45958862c29465c21ec46d5c2387fd1 AS zeroclaw-runtime

FROM zeroclaw-runtime AS planner
COPY --from=rust-build /marketedge-runner /usr/local/bin/marketedge-swing-shadow

FROM golang:1.25-trixie AS dashboard-edge
WORKDIR /build
COPY aca/go.mod aca/go.sum ./
RUN go mod download
COPY aca/edge.go aca/edge_test.go aca/manual_chat.go aca/manual_chat_test.go ./
RUN go test ./... && CGO_ENABLED=0 go build -trimpath -o /owner-edge .

FROM python@sha256:191083cdf6c7bda8c76158983163ead5d5cf7b77cf3033e805bb0f5296f51b4b AS aca-gateway
COPY python/requirements.txt /tmp/claw-python-requirements.txt
RUN grep '^websockets==' /tmp/claw-python-requirements.txt > /tmp/claw-listener-requirements.txt && \
    python -m pip install --no-deps --no-cache-dir -r /tmp/claw-listener-requirements.txt && \
    install -d -o 65534 -g 65534 -m 0700 /zeroclaw-data && \
    install -d -m 0755 /opt/marketedge/aca /opt/marketedge/telegram
COPY --from=planner /usr/local/bin/zeroclaw /usr/local/bin/zeroclaw
COPY --from=zeroclaw-runtime /usr/share/zeroclawlabs/web/dist /usr/share/zeroclawlabs/web/dist
COPY --from=rust-build /marketedge-runner /opt/marketedge/bin/marketedge-swing-shadow
COPY --from=dashboard-edge /owner-edge /opt/marketedge/bin/owner-edge
COPY --chmod=0444 aca/gateway.py /opt/marketedge/aca/gateway.py
COPY --chmod=0444 aca/test_gateway.py /opt/marketedge/aca/test_gateway.py
COPY --chmod=0444 telegram/*.py /opt/marketedge/telegram/
ENV HOME=/zeroclaw-data PYTHONDONTWRITEBYTECODE=1
USER 65534:65534
RUN python -IB /opt/marketedge/aca/test_gateway.py
EXPOSE 8080
ENTRYPOINT ["/usr/local/bin/python","-IB","/opt/marketedge/aca/gateway.py"]
CMD ["gateway"]

FROM marketedgeclawacr01.azurecr.io/marketedge/claw-gateway@sha256:f4d70670fd04d2194e4ab3f6ddd83a18b4618020afc69a5a3af8171e086fc1c6 AS aca-gateway-local
COPY --from=aca-planner-runner /marketedge-runner /opt/marketedge/bin/marketedge-swing-shadow
COPY --from=dashboard-edge /owner-edge /opt/marketedge/bin/owner-edge
COPY --from=zeroclaw-runtime /usr/share/zeroclawlabs/web/dist /usr/share/zeroclawlabs/web/dist
COPY --chmod=0444 skills/india-swing-watchlist/SKILL.md /opt/marketedge/skills/marketedge_india/india-swing-watchlist/SKILL.md
COPY --chmod=0444 skills/india-swing-entry-check/SKILL.md /opt/marketedge/skills/marketedge_india/india-swing-entry-check/SKILL.md
COPY --chmod=0444 skills/us-swing-watchlist/SKILL.md /opt/marketedge/skills/marketedge_us/us-swing-watchlist/SKILL.md
COPY --chmod=0444 skills/us-swing-entry-check/SKILL.md /opt/marketedge/skills/marketedge_us/us-swing-entry-check/SKILL.md
USER 0:0
RUN find /opt/marketedge/skills -type d -exec chmod 0555 {} +
COPY --chmod=0555 aca/marketedge-cron /usr/local/bin/marketedge-cron
RUN sed -i 's/\r$//' /usr/local/bin/marketedge-cron && chmod 0555 /usr/local/bin/marketedge-cron
USER 65534:65534
COPY --chmod=0444 aca/gateway.py aca/test_gateway.py /opt/marketedge/aca/
ENV MARKETEDGE_ACA_STORAGE=replica-local
RUN python -IB /opt/marketedge/aca/test_gateway.py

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
