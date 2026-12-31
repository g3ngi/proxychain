# proxychain

A two-hop HTTP/HTTPS proxy for Windows 10/11 and Linux that feeds traffic into Burp Suite
and takes it back out on the same machine.

```text
┌──────────────────────────────────────────────┐
│ CLIENT   browser, app or system proxy        │
└──────────────────────────────────────────────┘
                      │  HTTP or CONNECT
                      ▼
┌──────────────────────────────────────────────┐
│ FRONT    127.0.0.1:8081   proxychain         │
│ forwards each request to Burp unchanged      │
└──────────────────────────────────────────────┘
                      │  --burp
                      ▼
┌──────────────────────────────────────────────┐
│ BURP     127.0.0.1:8080   proxy listener     │
│ intercept, inspect, modify                   │
└──────────────────────────────────────────────┘
                      │  Burp's upstream proxy rule
                      ▼
┌──────────────────────────────────────────────┐
│ BACK     127.0.0.1:8082   proxychain         │
│ connects to the real target                  │
└──────────────────────────────────────────────┘
                      │  direct, or via --upstream
                      ▼
┌──────────────────────────────────────────────┐
│ TARGET   internet, or another proxy          │
└──────────────────────────────────────────────┘
```

Responses return through the same hops in reverse. Use it only on systems you are authorized to test.

## Choose a version

Use any one of them. They all take the same options and behave the same way.

| Version | Needs | Run it with |
|---|---|---|
| Windows binary | Nothing to run, Go to build | `.\proxychain.exe both` |
| Linux binary | Nothing to run, Go to build | `./proxychain both` |
| Python, any system | Python 3.8+, no packages | `python3 proxychain.py both` (Windows: `py -3 proxychain.py both`) |

## Build the binaries

Both binaries come from `proxychain.go`. You need [Go](https://go.dev/dl/) 1.21 or
newer to build them, but not to run them.

1. Clone this repo, or download the ZIP and extract it.
2. On Windows, double-click `build.bat`. On Linux, run `sh build.sh`.

Either script builds `proxychain.exe` for Windows and `proxychain` for Linux, for
your machine's processor type. If you copy the Linux one over from Windows, run
`chmod +x proxychain` first.

To build only for the system you're on:

```
go build proxychain.go
```

## Set up

### 1. Start proxychain

From the repo folder, on Windows:

```powershell
.\proxychain.exe both
```

On Linux:

```sh
./proxychain both
```

This runs both hops. Leave the window open, and press Ctrl-C to stop. Add
`--log proxychain.log` to keep a log; it contains full HTTP URLs, so treat it as
sensitive.

### 2. Point Burp at the back hop

In Burp, go to **Settings > Network > Connections > Upstream proxy servers** and
add:

| Field | Value |
|---|---|
| Destination host | `*` |
| Proxy host | `127.0.0.1` |
| Proxy port | `8082` |
| Authentication type | None |

Leave Burp's own listener on `127.0.0.1:8080`.

### 3. Point your system at the front hop

**Windows**, from the repo folder:

```powershell
powershell -ExecutionPolicy Bypass -File .\Set-SystemProxy.ps1 -Enable
```

This saves your current proxy settings first. To put them back when you finish:

```powershell
powershell -ExecutionPolicy Bypass -File .\Set-SystemProxy.ps1 -Disable
```

`-Status` shows the current state. Add `-WinHttp` in an elevated PowerShell to
cover services that use the machine-wide WinHTTP proxy.

**Linux with GNOME**, from the repo folder:

```sh
./set-systemproxy.sh enable
./set-systemproxy.sh disable
```

`enable` saves your current settings and `disable` restores them. `status` shows
the current state.

**Other Linux desktops, or terminal programs:** set the proxy variables in your
current shell, then start the program from there:

```sh
eval "$(./set-systemproxy.sh env)"
```

### 4. Trust Burp's CA certificate

With the proxy on, open <http://burp>, download the CA certificate, then install it.

**Windows**, in an elevated PowerShell:

```powershell
certutil -addstore -f ROOT cacert.der
```

**Debian, Ubuntu or Kali:**

```sh
openssl x509 -inform der -in cacert.der -out burp.crt
sudo cp burp.crt /usr/local/share/ca-certificates/
sudo update-ca-certificates
```

Firefox may need it imported separately in its own certificate settings. On Linux,
so may Chrome and Chromium.

### 5. Check it works

```
curl -x http://127.0.0.1:8081 http://example.com/
```

In Windows PowerShell, type `curl.exe` instead of `curl`.

The request should appear in Burp's HTTP history, with a `front` and a `back` line
in the proxychain window. If you only see `front`, recheck step 2.

## Options

```
proxychain {front|back|both} [options]
```

| Option | Default | Purpose |
|---|---|---|
| `--listen HOST:PORT` | `127.0.0.1:8081` | Front listener |
| `--burp HOST:PORT` | `127.0.0.1:8080` | Burp listener the front hop feeds |
| `--back-listen HOST:PORT` | `127.0.0.1:8082` | Back listener |
| `--upstream HOST:PORT` | none | Send back-hop traffic to another proxy |
| `--log FILE` | none | Also append logs to a file |
| `-v` | off | Debug logging |

To intercept another machine, use `--listen 0.0.0.0:8081` and allow the port
through the firewall. There is no authentication, so anyone who can reach the port
can use the proxy.

## Troubleshooting

| Symptom | Fix |
|---|---|
| `could not reach Burp` | Start Burp and check that its listener matches `--burp`. |
| `cannot bind 127.0.0.1:8081` | Something already uses the port. Find it with `netstat -ano \| findstr :8081` on Windows or `ss -ltnp \| grep :8081` on Linux. |
| Traffic reaches Burp but not proxychain's back hop | Check Burp's upstream proxy rule (step 2). |
| Certificate warnings on every site | Install Burp's CA certificate (step 4). |
| Intranet sites are not intercepted | On Windows, enable with `-Bypass ''`. |

## To-do

- [x] Windows binary
- [x] Linux binary
- [x] Python version
- [x] Save and restore the Windows proxy settings
- [x] Route each request on a reused connection to its own host
- [x] Save and restore the GNOME proxy settings
- [x] Listen on IPv6 addresses
- [ ] Save and restore the KDE proxy settings
- [ ] Forward malformed request lines instead of returning a 400, for fuzzing
- [ ] Split pipelined plain-HTTP requests, which now all go to the first host
- [ ] Publish prebuilt binaries as GitHub releases
- [ ] Add optional authentication for listeners exposed to the network
