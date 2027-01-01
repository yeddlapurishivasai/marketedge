FROM golang:1.25-trixie@sha256:2c4c60ef415fbfa5e90300722293bef36c5e63fae17570ce18f580af933dbd73 AS build
WORKDIR /edge
COPY edge.go edge_test.go ./
RUN go test edge.go edge_test.go && CGO_ENABLED=0 go build -trimpath -o /mec-edge edge.go

FROM scratch AS edge
COPY --from=build /mec-edge /mec-edge
USER 65532:65532
ENTRYPOINT ["/mec-edge"]

FROM ghcr.io/openclaw/openclaw:2026.12.26@sha256:3769edc15332de597516537340d26577b47ffdc10b39983243740467125272da AS gateway
ENV OPENCLAW_CONFIG_READONLY=1 OPENCLAW_DISABLE_BONJOUR=1
COPY --chown=node:node openclaw.json /home/node/.openclaw/openclaw.json
COPY --chown=node:node AGENTS.md /home/node/.openclaw/workspace/AGENTS.md
USER node
COPY --chown=node:node probe.mjs /tmp/probe.mjs
RUN sed 's/\r$//' /tmp/probe.mjs > /home/node/mec-probe && chmod 500 /home/node/mec-probe && rm /tmp/probe.mjs
