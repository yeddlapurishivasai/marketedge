#include <stdio.h>
#include <stdlib.h>
#include <unistd.h>

/* Use only this bundle's runtime; don't modify the gateway's loader paths or
   rely on inherited variables (the Rust candle helper clears its environment). */
int main(int argc, char **argv) {
    if (setenv("SSL_CERT_FILE", "/etc/ssl/certs/ca-certificates.crt", 1) != 0) return 1;
    char **args = calloc((size_t)argc + 5, sizeof(*args));
    if (!args) return 1;
    args[0] = "/marketedge-swing/libs/loader";
    args[1] = "--library-path";
    args[2] = "/marketedge-swing/lib:/marketedge-swing/libs";
    args[3] = "/marketedge-swing/venv/bin/python3.12";
    for (int i = 1; i < argc; ++i) args[i + 3] = argv[i];
    execv(args[0], args);
    perror("Cannot start the Swing Python runtime");
    return 1;
}
