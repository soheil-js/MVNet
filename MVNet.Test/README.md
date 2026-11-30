# MVNet.Test – health suite

The suite answers one question: *is the heart of MVNet sound?* It runs offline (loopback sockets and in-memory
certificates) and takes about 80 seconds.

```
dotnet run --project MVNet.Test            # xunit.v3 test project (Exe)
dotnet run --project MVNet.Test -- -class "MVNet.Test.Http2.Http2ClientTests"
```

## What is covered

| Folder | Subject | What it proves |
| --- | --- | --- |
| `Transport/` | `TransportConnection`, leases, `CoordinatedStream`, `TransportReadBuffer`, `AsyncSignal` | exclusive read/write gates, full duplex, lease lifetime, timeout vs. cancellation semantics, no overlapping operations on the underlying stream, no lost wake-ups |
| `Http1/` | chunked decoder, content decoder, `HttpResponseBuilder`, end-to-end client | response framing (length / chunked / until close), bodiless responses, interim responses, connection reuse decision, request bytes on the wire, redirects, cookies, keep-alive, retries |
| `Http2/` | frames, HPACK, end-to-end client, resilience | RFC 9113 frame layout, RFC 7541 vectors, pseudo headers, flow control in both directions, CONTINUATION, SETTINGS/PING, multiplexing, stream limits, GOAWAY / RST_STREAM / protocol violations, retry rules |
| `Concurrency/` | pool and multiplexing under load | every caller gets its own response, pool limits, connection reuse, cancellation and `Dispose` leave no sockets behind |
| `Lifecycle/` | timeouts and cancellation | `TimeoutException` vs. `OperationCanceledException`, inactivity timeout vs. deadline, slow but live peers |
| `Tls/` | certificates, ALPN | validation, name mismatch, protocol selection, HTTP/2 over TLS, fallback to HTTP/1.1 |
| `Proxy/` | SOCKS4/5, HTTP CONNECT, Azadi parsing | tunnels for HTTP/1.1 and HTTP/2, rejection, handshake timeouts |
| `Cookies/`, `Core/` | cookie jar, request/response model, protocol registry, client defaults | scope rules, persistence, wire format of requests, defaults |
| `KnownIssues/` | confirmed defects that are **not fixed yet** | one skipped test per defect, written as the correct behavior |

## Test servers (`Servers/`)

* `RecordingHttp1Server` – parses every request completely and answers with a scripted reply.
* `RecordingHttp2Server` – a protocol-correct HTTP/2 server: enforces flow control (and counts violations), honors the
  client's windows, reassembles CONTINUATION, records SETTINGS/PING/WINDOW_UPDATE, scripts GOAWAY.
* `Http1TestServer`, `Http2TestServer`, `ProxyTestServer`, `StalledServer` – fault injection and stalling.

## Known issues policy

A defect that cannot be fixed immediately gets a test in `KnownIssues/` with `Skip = "<reason>"`. Remove the `Skip`
when the defect is fixed; the test then guards against its return.
