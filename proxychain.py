#!/usr/bin/env python3

import argparse
import logging
import os
import re
import selectors
import socket
import sys
import threading
import time

try:
    import resource
except ImportError:
    resource = None

BUFSIZE = 65536
MAX_HEAD = 128 * 1024
CONNECT_TIMEOUT = 15
IDLE_TIMEOUT = 300

log = logging.getLogger("proxychain")

Selector = getattr(selectors, "PollSelector", selectors.SelectSelector)

HOP_BY_HOP = (
    b"proxy-connection",
    b"proxy-authorization",
    b"proxy-authenticate",
)

NEXT_REQUEST = re.compile(rb"CONNECT \S+ HTTP/|[!-~]+ https?://", re.IGNORECASE)


def recv_head(sock, buf=b""):
    sock.settimeout(CONNECT_TIMEOUT)
    while True:
        idx = buf.find(b"\r\n\r\n")
        if idx != -1:
            return buf[: idx + 4], buf[idx + 4 :]
        if len(buf) > MAX_HEAD:
            raise ValueError("request head exceeds %d bytes" % MAX_HEAD)
        try:
            chunk = sock.recv(BUFSIZE)
        except (socket.timeout, OSError):
            return b"", b""
        if not chunk:
            return b"", b""
        buf += chunk


def parse_request_line(head):
    first = head.split(b"\r\n", 1)[0]
    parts = first.decode("latin-1").split()
    if len(parts) != 3:
        raise ValueError("malformed request line: %r" % first[:120])
    return parts[0], parts[1], parts[2]


def split_absolute(target):
    scheme, sep, rest = target.partition("://")
    end = min((i for i in map(rest.find, "/?#") if i != -1), default=len(rest))
    authority = rest[:end].rpartition("@")[2].rstrip(":")
    if not sep or not authority:
        raise ValueError("cannot determine target host from %r" % target)
    host, port = split_hostport(authority, 443 if scheme.lower() == "https" else 80)
    path = rest[end:]
    return host, port, path if path.startswith("/") else "/" + path


def split_hostport(authority, default_port):
    authority = authority.strip()
    if authority.startswith("["):
        close = authority.find("]")
        host = authority[1:close]
        rest = authority[close + 1 :]
        port = int(rest[1:]) if rest.startswith(":") else default_port
        return host, port
    if ":" in authority:
        host, _, port = authority.rpartition(":")
        return host, int(port)
    return authority, default_port


def header_value(head, name):
    want = name.lower().encode("latin-1")
    for line in head.split(b"\r\n")[1:]:
        if not line:
            break
        key, sep, val = line.partition(b":")
        if sep and key.strip().lower() == want:
            return val.strip().decode("latin-1")
    return None


def rebuild_head(head, method, target, version, drop_hop_by_hop):
    lines = head.split(b"\r\n")
    out = ["%s %s %s" % (method, target, version)]
    for line in lines[1:]:
        if not line:
            continue
        if drop_hop_by_hop:
            key = line.partition(b":")[0].strip().lower()
            if key in HOP_BY_HOP:
                continue
        out.append(line.decode("latin-1"))
    return ("\r\n".join(out) + "\r\n\r\n").encode("latin-1")


def dial(host, port):
    sock = socket.create_connection((host, port), timeout=CONNECT_TIMEOUT)
    sock.settimeout(None)
    sock.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
    return sock


def send_error(sock, status, reason, detail=""):
    body = ("%s %s\n%s\n" % (status, reason, detail)).encode("utf-8")
    try:
        sock.sendall(
            b"HTTP/1.1 %d %s\r\n"
            b"Content-Type: text/plain; charset=utf-8\r\n"
            b"Content-Length: %d\r\n"
            b"Connection: close\r\n"
            b"Proxy-Agent: proxychain\r\n\r\n" % (status, reason.encode(), len(body))
            + body
        )
    except OSError:
        pass


def dial_or_502(client, method, host, port):
    try:
        return dial(host, port)
    except OSError as exc:
        log.error("back: %s %s:%d failed: %s", method, host, port, exc)
        send_error(client, 502, "Bad Gateway",
                   "proxychain could not connect to %s:%d\n%s" % (host, port, exc))
        return None


def is_interim(data):
    return (data.startswith((b"HTTP/1.1 1", b"HTTP/1.0 1"))
            and data.find(b"\r\n\r\n") == len(data) - 4)


def close_quietly(sock):
    if sock is None:
        return
    try:
        sock.shutdown(socket.SHUT_RDWR)
    except OSError:
        pass
    try:
        sock.close()
    except OSError:
        pass


def pump(a, b, label="", split_requests=False):
    sent = recvd = 0
    responded = False
    with Selector() as selector:
        for sock in (a, b):
            sock.settimeout(None)
            selector.register(sock, selectors.EVENT_READ)
        while True:
            events = selector.select(IDLE_TIMEOUT)
            if not events:
                log.debug("%s idle for %ds, closing", label, IDLE_TIMEOUT)
                break
            readable = [key.fileobj for key, _ in events]
            for src in sorted(readable, key=lambda s: s is a):
                dst = b if src is a else a
                try:
                    data = src.recv(BUFSIZE)
                    if not data:
                        return sent, recvd, b""
                    if src is a:
                        if split_requests and responded and NEXT_REQUEST.match(data):
                            return sent, recvd, data
                        sent += len(data)
                    else:
                        responded = responded or not is_interim(data)
                        recvd += len(data)
                    dst.sendall(data)
                except OSError:
                    return sent, recvd, b""
    return sent, recvd, b""


def handle_front(client, peer, burp_host, burp_port):
    upstream = None
    try:
        head, leftover = recv_head(client)
        if not head:
            return
        method, target, version = parse_request_line(head)
        log.info("front %s:%d  %s %s -> burp %s:%d",
                 peer[0], peer[1], method, target, burp_host, burp_port)

        try:
            upstream = dial(burp_host, burp_port)
        except OSError as exc:
            log.error("front: cannot reach Burp at %s:%d (%s)", burp_host, burp_port, exc)
            send_error(client, 502, "Bad Gateway",
                       "proxychain could not reach Burp at %s:%d - is the Burp "
                       "proxy listener running?\n%s" % (burp_host, burp_port, exc))
            return

        upstream.sendall(head + leftover)
        sent, recvd, _ = pump(client, upstream, "front %s" % target)
        log.debug("front %s closed  up=%dB down=%dB", target, sent, recvd)

    except ValueError as exc:
        log.warning("front %s:%d bad request: %s", peer[0], peer[1], exc)
        send_error(client, 400, "Bad Request", str(exc))
    except OSError as exc:
        log.debug("front %s:%d socket error: %s", peer[0], peer[1], exc)
    finally:
        close_quietly(client)
        close_quietly(upstream)


def handle_back(client, peer, upstream_addr):
    remote = None
    connected_to = None
    pending = b""
    try:
        while True:
            head, leftover = recv_head(client, pending)
            if not head:
                return
            method, target, version = parse_request_line(head)

            if upstream_addr:
                log.info("back  %s %s -> upstream %s:%d",
                         method, target, upstream_addr[0], upstream_addr[1])
                remote = dial_or_502(client, method, *upstream_addr)
                if remote is None:
                    return
                remote.sendall(head + leftover)
                pump(client, remote, "back %s" % target)
                return

            if method.upper() == "CONNECT":
                host, port = split_hostport(target, 443)
                log.info("back  CONNECT %s:%d", host, port)
                close_quietly(remote)
                remote = dial_or_502(client, method, host, port)
                if remote is None:
                    return
                client.sendall(b"HTTP/1.1 200 Connection established\r\n"
                               b"Proxy-Agent: proxychain\r\n\r\n")
                if leftover:
                    remote.sendall(leftover)
                sent, recvd, _ = pump(client, remote, "back %s:%d" % (host, port))
                log.debug("back  CONNECT %s:%d closed  up=%dB down=%dB",
                          host, port, sent, recvd)
                return

            if target.startswith("/"):
                host_hdr = header_value(head, "Host")
                if not host_hdr:
                    raise ValueError("origin-form request with no Host header")
                host, port = split_hostport(host_hdr, 80)
                path = target
            else:
                host, port, path = split_absolute(target)

            log.info("back  %s http://%s:%d%s", method, host, port, path)
            new_head = rebuild_head(head, method, path, version, drop_hop_by_hop=True)
            if (host, port) != connected_to:
                close_quietly(remote)
                remote = dial_or_502(client, method, host, port)
                if remote is None:
                    return
                connected_to = (host, port)
            remote.sendall(new_head + leftover)
            _, _, pending = pump(client, remote, "back %s:%d" % (host, port),
                                 split_requests=True)
            if not pending:
                return

    except ValueError as exc:
        log.warning("back  %s:%d bad request: %s", peer[0], peer[1], exc)
        send_error(client, 400, "Bad Request", str(exc))
    except OSError as exc:
        log.debug("back  %s:%d socket error: %s", peer[0], peer[1], exc)
    finally:
        close_quietly(client)
        close_quietly(remote)


def serve(name, bind, handler, stop_event, failed):
    host, port = bind
    family = socket.AF_INET6 if ":" in host else socket.AF_INET
    srv = socket.socket(family, socket.SOCK_STREAM)
    if os.name == "nt":
        srv.setsockopt(socket.SOL_SOCKET, socket.SO_EXCLUSIVEADDRUSE, 1)
    else:
        srv.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    try:
        srv.bind((host, port))
    except OSError as exc:
        log.error("%s: cannot bind %s:%d - %s", name, host, port, exc)
        failed.set()
        stop_event.set()
        return
    srv.listen(128)
    srv.settimeout(1.0)
    log.warning("%s listening on %s:%d", name, host, port)

    while not stop_event.is_set():
        try:
            client, peer = srv.accept()
        except socket.timeout:
            continue
        except OSError as exc:
            log.error("%s: cannot accept connection: %s", name, exc)
            stop_event.wait(0.5)
            continue
        client.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
        t = threading.Thread(target=handler, args=(client, peer), daemon=True)
        t.start()
    close_quietly(srv)
    log.warning("%s stopped", name)


def parse_endpoint(text, default_host, default_port):
    if not text:
        return default_host, default_port
    if ":" not in text:
        return text, default_port
    host, port = split_hostport(text, default_port)
    return (host or default_host), port


def setup_logging(verbose, logfile):
    level = logging.DEBUG if verbose else logging.INFO
    fmt = logging.Formatter("%(asctime)s %(levelname)-7s %(message)s", "%H:%M:%S")
    log.setLevel(level)
    con = logging.StreamHandler(sys.stdout)
    con.setFormatter(fmt)
    log.addHandler(con)
    if logfile:
        fh = logging.FileHandler(logfile, encoding="utf-8")
        fh.setFormatter(logging.Formatter(
            "%(asctime)s %(levelname)-7s %(message)s", "%Y-%m-%d %H:%M:%S"))
        log.addHandler(fh)
        log.warning("logging to %s", logfile)


def raise_file_limit():
    if resource is None:
        return
    _, hard = resource.getrlimit(resource.RLIMIT_NOFILE)
    try:
        resource.setrlimit(resource.RLIMIT_NOFILE, (hard, hard))
    except (ValueError, OSError) as exc:
        log.debug("cannot raise the open file limit: %s", exc)


def main(argv=None):
    ap = argparse.ArgumentParser(
        description="Chained HTTP/HTTPS proxy for Windows and Linux + Burp Suite.",
        formatter_class=argparse.RawDescriptionHelpFormatter,
        epilog="chain:  client -> front(8081) -> Burp(8080) -> back(8082) -> internet")
    ap.add_argument("mode", choices=["front", "back", "both"],
                    help="front = feed Burp; back = Burp's upstream/egress; both = run each in one process")
    ap.add_argument("--listen", metavar="HOST:PORT",
                    help="front listener (default 127.0.0.1:8081)")
    ap.add_argument("--back-listen", metavar="HOST:PORT",
                    help="back listener (default 127.0.0.1:8082)")
    ap.add_argument("--burp", metavar="HOST:PORT", default="127.0.0.1:8080",
                    help="Burp proxy listener the front hop feeds (default 127.0.0.1:8080)")
    ap.add_argument("--upstream", metavar="HOST:PORT",
                    help="optional further proxy the back hop forwards to (e.g. a corporate proxy)")
    ap.add_argument("--log", metavar="FILE", help="also append logs to FILE")
    ap.add_argument("-v", "--verbose", action="store_true", help="debug logging")
    args = ap.parse_args(argv)

    setup_logging(args.verbose, args.log)
    raise_file_limit()

    front_bind = parse_endpoint(args.listen, "127.0.0.1", 8081)
    back_bind = parse_endpoint(args.back_listen, "127.0.0.1", 8082)
    burp = parse_endpoint(args.burp, "127.0.0.1", 8080)
    upstream = parse_endpoint(args.upstream, None, 3128) if args.upstream else None

    def same(a, b):
        loopbacks = {"127.0.0.1", "localhost", "0.0.0.0", "::1"}
        host_a = a[0] if a[0] not in loopbacks else "*local*"
        host_b = b[0] if b[0] not in loopbacks else "*local*"
        return a[1] == b[1] and host_a == host_b

    if args.mode in ("front", "both") and same(front_bind, burp):
        log.error("refusing to start: front listener and --burp are the same "
                  "endpoint (%s:%d) - traffic would loop back into itself",
                  burp[0], burp[1])
        return 2
    if args.mode in ("both",) and same(front_bind, back_bind):
        log.error("refusing to start: front and back listeners are both %s:%d",
                  front_bind[0], front_bind[1])
        return 2
    if upstream and args.mode in ("back", "both") and same(back_bind, upstream):
        log.error("refusing to start: --upstream points at the back listener "
                  "itself (%s:%d)", upstream[0], upstream[1])
        return 2

    stop = threading.Event()
    failed = threading.Event()
    threads = []

    if args.mode in ("front", "both"):
        threads.append(threading.Thread(
            target=serve, daemon=True,
            args=("front", front_bind,
                  lambda c, p: handle_front(c, p, burp[0], burp[1]), stop, failed)))
    if args.mode in ("back", "both"):
        threads.append(threading.Thread(
            target=serve, daemon=True,
            args=("back ", back_bind,
                  lambda c, p: handle_back(c, p, upstream), stop, failed)))

    for t in threads:
        t.start()

    if args.mode in ("front", "both"):
        log.warning("point your client / Windows system proxy at %s:%d",
                    front_bind[0], front_bind[1])
        log.warning("Burp proxy listener expected at %s:%d", burp[0], burp[1])
    if args.mode in ("back", "both"):
        log.warning("set Burp -> Settings -> Network -> Connections -> "
                    "Upstream Proxy Servers: destination '*' -> %s:%d",
                    back_bind[0], back_bind[1])
        if upstream:
            log.warning("back hop forwards on to %s:%d", upstream[0], upstream[1])
    log.warning("Ctrl-C to stop")

    try:
        while not stop.is_set() and any(t.is_alive() for t in threads):
            time.sleep(0.5)
    except KeyboardInterrupt:
        log.warning("interrupted, shutting down")
    stop.set()
    for t in threads:
        t.join(timeout=2)
    return 1 if failed.is_set() else 0


if __name__ == "__main__":
    sys.exit(main())
