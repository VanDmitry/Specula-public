"""HTTPS control endpoint for an owner-operated host; records no client telemetry."""
import argparse
from http.server import BaseHTTPRequestHandler, HTTPServer
import ipaddress
import re
import socket
import ssl
from urllib.parse import urlsplit


class EchoHandler(BaseHTTPRequestHandler):
    def do_GET(self):
        request = urlsplit(self.path)
        if request.path != "/echo":
            self.send_error(404)
            return
        if request.query and not re.fullmatch(r"specula=[0-9a-f]{32}", request.query):
            self.send_error(400)
            return
        address = ipaddress.ip_address(self.client_address[0])
        body = (str(getattr(address, "ipv4_mapped", None) or address) + "\n").encode("ascii")
        self.send_response(200)
        self.send_header("Content-Type", "text/plain; charset=us-ascii")
        self.send_header("Cache-Control", "no-store")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def log_message(self, format, *args):
        return


class EchoServer(HTTPServer):
    def get_request(self):
        connection, address = super().get_request()
        connection.settimeout(4)
        try:
            return self.tls.wrap_socket(connection, server_side=True), address
        except OSError:
            connection.close()
            raise


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--bind", default="127.0.0.1")
    parser.add_argument("--port", type=int, default=8443)
    parser.add_argument("--cert", required=True)
    parser.add_argument("--key", required=True)
    options = parser.parse_args()
    address = ipaddress.ip_address(options.bind)
    if not 1 <= options.port <= 65535:
        parser.error("port out of range")
    if address.version == 6:
        EchoServer.address_family = socket.AF_INET6
    tls = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    tls.minimum_version = ssl.TLSVersion.TLSv1_2
    tls.load_cert_chain(options.cert, options.key)
    with EchoServer((str(address), options.port), EchoHandler) as server:
        server.tls = tls
        server.serve_forever()


if __name__ == "__main__":
    main()
