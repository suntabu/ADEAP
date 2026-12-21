"""Only direct loopback HTTP here. Other transports require explicit host registration."""

from http.client import HTTPConnection
from urllib.parse import urlsplit

from common import now, parse, require, save, sha


def local_provider(endpoint):
    url = urlsplit(endpoint)
    require(
        url.scheme == "http"
        and url.hostname in ("127.0.0.1", "::1")
        and not (url.username or url.password or url.query or url.fragment)
        and url.path == "/v1/chat/completions",
        "direct loopback chat endpoint required",
    )

    def exchange(folder, body):
        connection = HTTPConnection(url.hostname, url.port, timeout=100)
        try:
            connection.request(
                "POST", url.path, (folder / "request.json").read_bytes(), {"Content-Type": "application/json"}
            )
            response = connection.getresponse()
            raw = response.read(8 * 1024 * 1024 + 1)
            require(len(raw) <= 8 * 1024 * 1024, "response too large")
            (folder / "response.json").write_bytes(raw)
            save(
                folder / "transport.json",
                dict(
                    status=response.status,
                    receivedAt=now(),
                    requestDigest=sha(folder / "request.json"),
                    responseDigest=sha(folder / "response.json"),
                ),
            )
            require(response.status == 200, f"model returned HTTP {response.status}")
            return parse(raw)
        finally:
            connection.close()

    return exchange
