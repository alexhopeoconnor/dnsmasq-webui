#!/usr/bin/env python3
"""Local HTTPS release fixture for the systemd installer acceptance test.

The real install.sh uses curl and the normal GitHub API URL. During the test
/etc/hosts maps api.github.com and fixture.invalid to 127.0.0.1 and a test CA
is trusted, so no curl wrapper or installer edit is needed.

Usage: release-fixture.py ROOT CERT KEY PORT
"""
import functools
import http.server
import ssl
import sys


def main() -> int:
    if len(sys.argv) != 5:
        print(__doc__, file=sys.stderr)
        return 2
    root, cert, key, port = sys.argv[1], sys.argv[2], sys.argv[3], int(sys.argv[4])

    handler = functools.partial(
        http.server.SimpleHTTPRequestHandler,
        directory=root,
    )
    server = http.server.ThreadingHTTPServer(("127.0.0.1", port), handler)
    context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    context.load_cert_chain(certfile=cert, keyfile=key)
    server.socket = context.wrap_socket(server.socket, server_side=True)
    server.serve_forever()
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
