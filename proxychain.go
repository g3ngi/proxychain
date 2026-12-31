package main

import (
	"bytes"
	"errors"
	"flag"
	"fmt"
	"io"
	"net"
	"os"
	"os/signal"
	"regexp"
	"strconv"
	"strings"
	"sync"
	"sync/atomic"
	"syscall"
	"time"
)

const (
	bufSize        = 32 * 1024
	maxHead        = 128 * 1024
	connectTimeout = 15 * time.Second
	idleTimeout    = 300 * time.Second
)

var (
	headEnd     = []byte("\r\n\r\n")
	nextRequest = regexp.MustCompile(`(?i)^(?:CONNECT \S+ HTTP/|[!-~]+ https?://)`)
	hopByHop    = map[string]bool{
		"proxy-connection":    true,
		"proxy-authorization": true,
		"proxy-authenticate":  true,
	}
)

type logger struct {
	mu      sync.Mutex
	verbose bool
	file    *os.File
}

var log logger

func (l *logger) write(level, format string, args ...any) {
	now := time.Now()
	msg := fmt.Sprintf(format, args...)
	l.mu.Lock()
	defer l.mu.Unlock()
	fmt.Printf("%s %-7s %s\n", now.Format("15:04:05"), level, msg)
	if l.file != nil {
		fmt.Fprintf(l.file, "%s %-7s %s\n", now.Format("2006-01-02 15:04:05"), level, msg)
	}
}

func (l *logger) debug(format string, args ...any) {
	if l.verbose {
		l.write("DEBUG", format, args...)
	}
}
func (l *logger) info(format string, args ...any)  { l.write("INFO", format, args...) }
func (l *logger) warn(format string, args ...any)  { l.write("WARNING", format, args...) }
func (l *logger) error(format string, args ...any) { l.write("ERROR", format, args...) }

type endpoint struct {
	host string
	port int
}

func (e endpoint) String() string {
	return net.JoinHostPort(e.host, strconv.Itoa(e.port))
}

func (e endpoint) sameAs(o endpoint) bool {
	return e.port == o.port && (e.host == o.host || e.isLocal() && o.isLocal())
}

func (e endpoint) isLocal() bool {
	switch e.host {
	case "127.0.0.1", "localhost", "0.0.0.0", "::1", "::":
		return true
	}
	return false
}

func parsePort(text string) (int, error) {
	port, err := strconv.ParseUint(text, 10, 16)
	if err != nil {
		return 0, fmt.Errorf("invalid port %q", text)
	}
	return int(port), nil
}

func splitHostPort(authority string, defaultPort int) (endpoint, error) {
	authority = strings.TrimSpace(authority)
	host, portText := authority, ""
	if strings.HasPrefix(authority, "[") {
		end := strings.IndexByte(authority, ']')
		if end < 0 {
			return endpoint{}, fmt.Errorf("invalid address %q", authority)
		}
		host, portText = authority[1:end], strings.TrimPrefix(authority[end+1:], ":")
	} else if colon := strings.LastIndexByte(authority, ':'); colon >= 0 {
		host, portText = authority[:colon], authority[colon+1:]
	}
	if portText == "" {
		return endpoint{host, defaultPort}, nil
	}
	port, err := parsePort(portText)
	return endpoint{host, port}, err
}

func splitAbsolute(target string) (endpoint, string, error) {
	scheme, rest, found := strings.Cut(target, "://")
	authority, path := rest, ""
	if end := strings.IndexAny(rest, "/?#"); end >= 0 {
		authority, path = rest[:end], rest[end:]
	}
	authority = authority[strings.LastIndexByte(authority, '@')+1:]
	if !found || authority == "" {
		return endpoint{}, "", fmt.Errorf("cannot determine target host from %q", target)
	}
	defaultPort := 80
	if strings.EqualFold(scheme, "https") {
		defaultPort = 443
	}
	if !strings.HasPrefix(path, "/") {
		path = "/" + path
	}
	dest, err := splitHostPort(authority, defaultPort)
	return dest, path, err
}

type request struct {
	method, target, version string
	head, leftover          []byte
}

func readRequest(conn net.Conn, buf []byte) (*request, error) {
	conn.SetReadDeadline(time.Now().Add(connectTimeout))
	defer conn.SetReadDeadline(time.Time{})
	chunk := make([]byte, bufSize)
	for {
		if i := bytes.Index(buf, headEnd); i >= 0 {
			return parseRequest(buf[:i+4], buf[i+4:])
		}
		if len(buf) > maxHead {
			return nil, fmt.Errorf("request head exceeds %d bytes", maxHead)
		}
		n, err := conn.Read(chunk)
		buf = append(buf, chunk[:n]...)
		if err != nil && n == 0 {
			return nil, io.EOF
		}
	}
}

func parseRequest(head, leftover []byte) (*request, error) {
	line, _, _ := strings.Cut(string(head), "\r\n")
	parts := strings.Fields(line)
	if len(parts) != 3 {
		return nil, fmt.Errorf("malformed request line: %.120q", line)
	}
	return &request{parts[0], parts[1], parts[2], head, leftover}, nil
}

func (r *request) header(name string) string {
	for _, line := range strings.Split(string(r.head), "\r\n")[1:] {
		key, value, found := strings.Cut(line, ":")
		if found && strings.EqualFold(strings.TrimSpace(key), name) {
			return strings.TrimSpace(value)
		}
	}
	return ""
}

func (r *request) raw() []byte {
	return append(append([]byte{}, r.head...), r.leftover...)
}

func (r *request) originForm(path string) []byte {
	var out bytes.Buffer
	fmt.Fprintf(&out, "%s %s %s\r\n", r.method, path, r.version)
	for _, line := range strings.Split(string(r.head), "\r\n")[1:] {
		key, _, _ := strings.Cut(line, ":")
		if line == "" || hopByHop[strings.ToLower(strings.TrimSpace(key))] {
			continue
		}
		out.WriteString(line + "\r\n")
	}
	out.WriteString("\r\n")
	out.Write(r.leftover)
	return out.Bytes()
}

func (r *request) destination() (endpoint, string, error) {
	if !strings.HasPrefix(r.target, "/") {
		return splitAbsolute(r.target)
	}
	host := r.header("Host")
	if host == "" {
		return endpoint{}, "", errors.New("origin-form request with no Host header")
	}
	dest, err := splitHostPort(host, 80)
	return dest, r.target, err
}

func sendError(conn net.Conn, status, detail string) {
	body := status + "\n" + detail + "\n"
	fmt.Fprintf(conn, "HTTP/1.1 %s\r\nContent-Type: text/plain; charset=utf-8\r\n"+
		"Content-Length: %d\r\nConnection: close\r\nProxy-Agent: proxychain\r\n\r\n%s",
		status, len(body), body)
}

func dial(dest endpoint) (net.Conn, error) {
	if dest.host == "" {
		return nil, errors.New("empty host name")
	}
	return net.DialTimeout("tcp", dest.String(), connectTimeout)
}

func dialOr502(client net.Conn, method string, dest endpoint) net.Conn {
	conn, err := dial(dest)
	if err != nil {
		log.error("back: %s %s failed: %v", method, dest, err)
		sendError(client, "502 Bad Gateway", fmt.Sprintf("proxychain could not connect to %s\n%v", dest, err))
		return nil
	}
	return conn
}

func isInterim(data []byte) bool {
	return (bytes.HasPrefix(data, []byte("HTTP/1.1 1")) || bytes.HasPrefix(data, []byte("HTTP/1.0 1"))) &&
		bytes.Index(data, headEnd) == len(data)-4
}

func relay(client, remote net.Conn, label string, splitRequests bool) (pending []byte, reusable bool) {
	var sent, received int64
	var responded atomic.Bool
	closeBoth := func() {
		client.Close()
		remote.Close()
	}
	idle := time.AfterFunc(idleTimeout, func() {
		log.debug("%s idle for %s, closing", label, idleTimeout)
		closeBoth()
	})
	defer idle.Stop()

	downDone := make(chan error, 1)
	go func() {
		buf := make([]byte, bufSize)
		for {
			n, err := remote.Read(buf)
			if n > 0 {
				idle.Reset(idleTimeout)
				received += int64(n)
				if !responded.Load() && !isInterim(buf[:n]) {
					responded.Store(true)
				}
				if _, werr := client.Write(buf[:n]); werr != nil {
					err = werr
				}
			}
			if err != nil {
				client.SetReadDeadline(time.Now())
				downDone <- err
				return
			}
		}
	}()

	buf := make([]byte, bufSize)
	for {
		n, err := client.Read(buf)
		if n > 0 {
			idle.Reset(idleTimeout)
			if splitRequests && responded.Load() && nextRequest.Match(buf[:n]) {
				pending = append([]byte{}, buf[:n]...)
				break
			}
			sent += int64(n)
			if _, werr := remote.Write(buf[:n]); werr != nil {
				err = werr
			}
		}
		if err != nil {
			break
		}
	}

	if pending == nil {
		closeBoth()
	} else {
		remote.SetReadDeadline(time.Now())
	}
	reusable = errors.Is(<-downDone, os.ErrDeadlineExceeded)
	remote.SetReadDeadline(time.Time{})
	log.debug("%s closed  up=%dB down=%dB", label, sent, received)
	return pending, reusable
}

func handleFront(client net.Conn, burp endpoint) {
	defer client.Close()
	peer := client.RemoteAddr()
	req, err := readRequest(client, nil)
	if err != nil {
		reject(client, "front", err)
		return
	}
	log.info("front %s  %s %s -> burp %s", peer, req.method, req.target, burp)
	upstream, err := dial(burp)
	if err != nil {
		log.error("front: cannot reach Burp at %s (%v)", burp, err)
		sendError(client, "502 Bad Gateway", fmt.Sprintf(
			"proxychain could not reach Burp at %s - is the Burp proxy listener running?\n%v", burp, err))
		return
	}
	defer upstream.Close()
	if _, err := upstream.Write(req.raw()); err != nil {
		log.debug("front %s socket error: %v", peer, err)
		return
	}
	relay(client, upstream, "front "+req.target, false)
}

func reject(client net.Conn, name string, err error) {
	if err == io.EOF {
		return
	}
	log.warn("%s %s bad request: %v", name, client.RemoteAddr(), err)
	sendError(client, "400 Bad Request", err.Error())
}

func handleBack(client net.Conn, upstream *endpoint) {
	defer client.Close()
	var remote net.Conn
	var connectedTo endpoint
	var pending []byte
	disconnect := func() {
		if remote != nil {
			remote.Close()
			remote = nil
		}
	}
	defer func() { disconnect() }()

	for {
		req, err := readRequest(client, pending)
		if err != nil {
			reject(client, "back ", err)
			return
		}

		if upstream != nil {
			log.info("back  %s %s -> upstream %s", req.method, req.target, upstream)
			if remote = dialOr502(client, req.method, *upstream); remote == nil {
				return
			}
			if _, err := remote.Write(req.raw()); err == nil {
				relay(client, remote, "back "+req.target, false)
			}
			return
		}

		if strings.EqualFold(req.method, "CONNECT") {
			dest, err := splitHostPort(req.target, 443)
			if err != nil {
				reject(client, "back ", err)
				return
			}
			log.info("back  CONNECT %s", dest)
			disconnect()
			if remote = dialOr502(client, req.method, dest); remote == nil {
				return
			}
			io.WriteString(client, "HTTP/1.1 200 Connection established\r\nProxy-Agent: proxychain\r\n\r\n")
			if _, err := remote.Write(req.leftover); err == nil {
				relay(client, remote, "back "+dest.String(), false)
			}
			return
		}

		dest, path, err := req.destination()
		if err != nil {
			reject(client, "back ", err)
			return
		}
		log.info("back  %s http://%s%s", req.method, dest, path)
		if remote == nil || dest != connectedTo {
			disconnect()
			if remote = dialOr502(client, req.method, dest); remote == nil {
				return
			}
			connectedTo = dest
		}
		if _, err := remote.Write(req.originForm(path)); err != nil {
			log.debug("back  %s socket error: %v", dest, err)
			return
		}
		var reusable bool
		pending, reusable = relay(client, remote, "back "+dest.String(), true)
		if pending == nil {
			return
		}
		if !reusable {
			disconnect()
		}
	}
}

func serve(name string, listener net.Listener, handle func(net.Conn)) {
	for {
		conn, err := listener.Accept()
		if errors.Is(err, net.ErrClosed) {
			return
		}
		if err != nil {
			log.error("%s: cannot accept connection: %v", name, err)
			time.Sleep(500 * time.Millisecond)
			continue
		}
		go handle(conn)
	}
}

func usage() {
	fmt.Print(`Chained HTTP/HTTPS proxy for Windows and Linux + Burp Suite.

usage: proxychain {front|back|both} [options]

  front   feed Burp
  back    Burp's upstream/egress
  both    run each in one process

options:
  --listen HOST:PORT       front listener        (default 127.0.0.1:8081)
  --back-listen HOST:PORT  back listener         (default 127.0.0.1:8082)
  --burp HOST:PORT         Burp proxy listener   (default 127.0.0.1:8080)
  --upstream HOST:PORT     optional further proxy the back hop forwards to
  --log FILE               also append logs to FILE
  -v, --verbose            debug logging
  -h, --help               this help

chain:  client -> front(8081) -> Burp(8080) -> back(8082) -> internet
`)
}

func fail(format string, args ...any) int {
	fmt.Fprintf(os.Stderr, "error: "+format+"\n", args...)
	return 2
}

func run(args []string) int {
	flags := flag.NewFlagSet("proxychain", flag.ContinueOnError)
	flags.SetOutput(io.Discard)
	listen := flags.String("listen", "", "")
	backListen := flags.String("back-listen", "", "")
	burpText := flags.String("burp", "", "")
	upstreamText := flags.String("upstream", "", "")
	logFile := flags.String("log", "", "")
	flags.BoolVar(&log.verbose, "v", false, "")
	flags.BoolVar(&log.verbose, "verbose", false, "")

	mode := ""
	for {
		if err := flags.Parse(args); errors.Is(err, flag.ErrHelp) {
			usage()
			return 0
		} else if err != nil {
			return fail("%v", err)
		}
		if flags.NArg() == 0 {
			break
		}
		if mode != "" {
			return fail("unexpected argument %q", flags.Arg(0))
		}
		mode, args = flags.Arg(0), flags.Args()[1:]
	}
	if mode != "front" && mode != "back" && mode != "both" {
		usage()
		return 2
	}

	parse := func(text, host string, port int) (endpoint, error) {
		dest, err := splitHostPort(text, port)
		if dest.host == "" {
			dest.host = host
		}
		return dest, err
	}
	front, err1 := parse(*listen, "127.0.0.1", 8081)
	back, err2 := parse(*backListen, "127.0.0.1", 8082)
	burp, err3 := parse(*burpText, "127.0.0.1", 8080)
	var upstream *endpoint
	var err4 error
	if *upstreamText != "" {
		var dest endpoint
		dest, err4 = parse(*upstreamText, "127.0.0.1", 3128)
		upstream = &dest
	}
	if err := errors.Join(err1, err2, err3, err4); err != nil {
		return fail("%v", err)
	}

	if *logFile != "" {
		file, err := os.OpenFile(*logFile, os.O_APPEND|os.O_CREATE|os.O_WRONLY, 0o600)
		if err != nil {
			return fail("cannot open log file: %v", err)
		}
		defer file.Close()
		log.file = file
		log.warn("logging to %s", *logFile)
	}

	useFront, useBack := mode != "back", mode != "front"
	if useFront && front.sameAs(burp) {
		log.error("refusing to start: front listener and --burp are the same endpoint (%s) - traffic would loop back into itself", burp)
		return 2
	}
	if useFront && useBack && front.sameAs(back) {
		log.error("refusing to start: front and back listeners are both %s", front)
		return 2
	}
	if useBack && upstream != nil && back.sameAs(*upstream) {
		log.error("refusing to start: --upstream points at the back listener itself (%s)", upstream)
		return 2
	}

	start := func(name string, at endpoint, handle func(net.Conn)) bool {
		listener, err := net.Listen("tcp", at.String())
		if err != nil {
			log.error("%s: cannot bind %s - %v", name, at, err)
			return false
		}
		log.warn("%s listening on %s", name, at)
		go serve(name, listener, handle)
		return true
	}
	if useFront && !start("front", front, func(c net.Conn) { handleFront(c, burp) }) {
		return 1
	}
	if useBack && !start("back ", back, func(c net.Conn) { handleBack(c, upstream) }) {
		return 1
	}

	if useFront {
		log.warn("point your client / system proxy at %s", front)
		log.warn("Burp proxy listener expected at %s", burp)
	}
	if useBack {
		log.warn("set Burp -> Settings -> Network -> Connections -> Upstream Proxy Servers: destination '*' -> %s", back)
		if upstream != nil {
			log.warn("back hop forwards on to %s", upstream)
		}
	}
	log.warn("Ctrl-C to stop")

	stop := make(chan os.Signal, 1)
	signal.Notify(stop, os.Interrupt, syscall.SIGTERM)
	<-stop
	log.warn("interrupted, shutting down")
	return 0
}

func main() {
	os.Exit(run(os.Args[1:]))
}
