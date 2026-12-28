# proxychain

A two-hop HTTP/HTTPS proxy for Windows 10/11 that feeds traffic into Burp Suite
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

Use either one. Both take the same options and behave the same way.

| Version | Needs | Run it with |
|---|---|---|
| Windows `.exe` | Nothing extra, but you build it once | `.\proxychain.exe both` |
| Python | Python 3.8+, no packages | `py -3 proxychain.py both` |

## Build the .exe

There is no prebuilt download: you compile `proxychain.exe` yourself from one
source file. The C# compiler ships with Windows as part of .NET Framework 4, so
you don't need Visual Studio, an SDK or admin rights.

1. Clone this repo, or download the ZIP and extract it.
2. Double-click `build.bat`.

`proxychain.exe` appears next to it.

To compile it by hand instead, run this in PowerShell from the repo folder:

```powershell
& "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /optimize+ /platform:anycpu /target:exe /out:proxychain.exe proxychain.cs
```

## Set up

### 1. Start proxychain

From the repo folder:

```powershell
.\proxychain.exe both
```

Or with Python:

```powershell
py -3 proxychain.py both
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

### 3. Point Windows at the front hop

From the repo folder:

```powershell
powershell -ExecutionPolicy Bypass -File .\Set-SystemProxy.ps1 -Enable
```

This saves your current proxy settings first. To put them back when you finish:

```powershell
powershell -ExecutionPolicy Bypass -File .\Set-SystemProxy.ps1 -Disable
```

`-Status` shows the current state. Add `-WinHttp` in an elevated PowerShell to
cover services that use the machine-wide WinHTTP proxy.

### 4. Trust Burp's CA certificate

With the proxy on, open <http://burp>, download the CA certificate, then run this
in an elevated PowerShell:

```powershell
certutil -addstore -f ROOT cacert.der
```

Firefox may need it imported separately in its own certificate settings.

### 5. Check it works

```powershell
curl.exe -x http://127.0.0.1:8081 http://example.com/
```

The request should appear in Burp's HTTP history, with a `front` and a `back` line
in the proxychain window. If you only see `front`, recheck step 2.

## Options

```
proxychain.exe {front|back|both} [options]
py -3 proxychain.py {front|back|both} [options]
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
| `cannot bind 127.0.0.1:8081` | Something already uses the port. Find it with `netstat -ano \| findstr :8081`. |
| Traffic reaches Burp but not proxychain's back hop | Check Burp's upstream proxy rule (step 2). |
| Certificate warnings on every site | Install Burp's CA certificate (step 4). |
| Intranet sites are not intercepted | Enable with `-Bypass ''`. |

## To-do

- [x] Windows build with no extra installs
- [x] Python version
- [x] Save and restore the Windows proxy settings
- [x] Route each request on a reused connection to its own host
- [ ] Linux build
- [ ] Forward malformed request lines instead of returning a 400, for fuzzing
- [ ] Split pipelined plain-HTTP requests, which now all go to the first host
- [ ] Listen on IPv6 addresses
- [ ] Add optional authentication for listeners exposed to the network
