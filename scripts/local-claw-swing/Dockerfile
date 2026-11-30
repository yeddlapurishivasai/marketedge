ARG EXECUTOR_IMAGE=marketedge-claw-executor:manual-rollout
FROM ${EXECUTOR_IMAGE} AS runtime
FROM rust:1.100-trixie AS compiler
COPY launch-python.c /build/launch-python.c
RUN cc -O2 -Wall -Wextra -Werror -o /launch-python /build/launch-python.c

FROM runtime AS package
USER 0:0
WORKDIR /marketedge-swing
COPY --from=compiler /launch-python ./python
COPY swing-child.py pilot.py ./
RUN mkdir -p bin lib libs && \
    cp /usr/local/bin/python3.12 bin/ && \
    cp /usr/local/bin/marketedge-swing-shadow /usr/bin/openssl bin/ && \
    cp /usr/local/lib/libpython3.12.so.1.0 lib/ && \
    cp -a /usr/local/lib/python3.12 lib/ && \
    rm -rf lib/python3.12/site-packages && \
    ./bin/python3.12 -m venv --without-pip --copies /marketedge-swing/venv && \
    cp -a /opt/marketedge/python/lib/python3.12/site-packages/. venv/lib/python3.12/site-packages/ && \
    arch=$(dpkg-architecture -qDEB_HOST_MULTIARCH 2>/dev/null || gcc -dumpmachine 2>/dev/null || ls /usr/lib | grep -Ex '(x86_64|aarch64)-linux-gnu') && \
    cp -aL /lib/"$arch"/ld-linux-*.so.* libs/loader && \
    find bin lib venv -type f \( -name '*.so*' -o -name openssl -o -name python3.12 \) -exec ldd {} \; 2>/dev/null | \
      awk '/=> \/(usr\/)?lib\// {print $3}' | sort -u | xargs -r cp -L -t libs/ && \
    chmod -R go-w . && install -d -o 65534 -g 65534 -m 700 keys && \
    ./python -IB -c 'import ssl, yfinance, sys; assert sys.prefix != sys.base_prefix; print(yfinance.__version__)'

FROM ghcr.io/zeroclaw-labs/zeroclaw@sha256:d3f567f253eb1de4dd89bc41730ff954f45958862c29465c21ec46d5c2387fd1
COPY --from=package /marketedge-swing /marketedge-swing
RUN ["/marketedge-swing/python", "-IB", "/marketedge-swing/swing-child.py", "check-helper"]
