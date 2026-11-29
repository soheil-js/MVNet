# MVNet [![Nuget](https://img.shields.io/nuget/v/MVNet)](https://www.nuget.org/packages/MVNet/)
Lightweight, high-control HTTP/1.1 & HTTP/2 library for .NET

## Features
- **HTTP/1.1 & HTTP/2 Support:** Automatic protocol negotiation (ALPN) over TLS, cleartext HTTP/2 (`h2c` with prior knowledge), and HPACK header compression.
- **Built-in Proxy Support:** Connect through HTTP, SOCKS4, SOCKS4a, and SOCKS5 proxies, with quick presets for local debugging tools.
- **Extensible Protocol Architecture:** Easily plug in support for custom or future HTTP versions without modifying the core client.
- **Fine-Grained TLS Control:** Customize SSL/TLS protocol versions, cipher suites, and certificate validation behavior.
- **Smart Cookie & Redirect Management:** Automatic handling of 3xx redirects, cookie persistence, filtering, and file/byte serialization.
- **Low-Level Inspection & Performance:** Built on modern `.NET 10` pipelines with access to raw request bytes and frames.

## Concurrency
A single `FetchClient` can be shared by any number of concurrent requests. Every request leases its own connection
from `FetchClient.ConnectionPool` (a connection, or a stream for multiplexed protocols), so no request can dispose,
replace or read from the connection of another one.

- **HTTP/1.1:** a connection carries one request/response exchange at a time. Concurrent requests use separate
  connections (up to `ConnectionPool.MaxConnectionsPerOrigin`), and a connection goes back to the pool only when the
  response was complete, framed exactly and the request did not ask to close it.
- **HTTP/2:** one connection per origin is shared by all requests. Requests run on independent streams over a
  single connection: one dedicated frame reader, a coordinated frame writer and independent per-stream flow control.

```csharp
using FetchClient client = new FetchClient();
client.ConnectionPool.MaxConnectionsPerOrigin = 32; // HTTP/1.1 only, HTTP/2 connections are shared

var tasks = Enumerable.Range(0, 100).Select(async _ =>
{
    using HttpRequest req = new HttpRequest("https://www.example.com/");
    using HttpResponse res = await client.SendAsync(req);
    return await res.Content.ReadAsStringAsync();
});

string[] bodies = await Task.WhenAll(tasks);
```

### Transport layer (for new protocols)
`HttpConnection.Transport` is a `TransportConnection`: it owns the stream and hands out `TransportLease` objects
that serialize the read and the write side. A handler holds a read lease while a logical read operation lasts (a
frame, a header block, a whole HTTP/1.1 response) and a write lease while it writes, so two operations are never
pending on the stream at the same time. Custom protocol handlers registered in `FetchClient.Protocols` should perform
their I/O through it instead of using the raw stream.

## Timeouts
Three independent settings, each with one meaning:

```csharp
using FetchClient client = new FetchClient
{
    ConnectTimeout = TimeSpan.FromSeconds(5),      // establishing a connection: TCP + proxy handshake + TLS
    ReadWriteTimeOut = TimeSpan.FromSeconds(10),   // inactivity: no progress at all for this long
    RequestTimeout = Timeout.InfiniteTimeSpan      // disabled: an optional deadline for the whole request
};
```

| Setting | Covers | Resets | Not covered |
| --- | --- | --- | --- |
| `ConnectTimeout` | Connecting to the proxy, the proxy handshake (CONNECT / SOCKS negotiation), the TCP connect, the TLS handshake, and waiting for the HTTP/2 `SETTINGS` frame. | — it is one period for the whole establishment. | Nothing after the connection exists. |
| `ReadWriteTimeOut` | Every read and every write of the exchange (HTTP/1.1), and both directions of an HTTP/2 stream: sending the request body (including the wait for flow-control credit) and waiting for response frames. | After every successful read or write (on HTTP/2: after every batch of DATA frames sent or bytes received), so a body that keeps flowing never times out. | The total duration of the exchange. |
| `RequestTimeout` | The complete request: connection, handshakes, response body and redirects. | Never. | Nothing; this is the hard upper bound. |

- `Timeout.InfiniteTimeSpan`, `TimeSpan.Zero` and negative values disable the corresponding timeout. Disabling all
  three leaves only the caller's `CancellationToken` to end a request.
- A timeout is reported as `TimeoutException`; cancelling the `CancellationToken` passed to `SendAsync` is reported as
  `OperationCanceledException` with that token, so the two can never be confused.
- A connection that timed out is never reused: an HTTP/1.1 connection is closed instead of being returned to the pool,
  a connection whose transport read or write was cut in the middle is closed, and an HTTP/2 connection that stopped
  receiving stops getting new streams (the streams it already carries keep running). An HTTP/2 upload that timed out
  only resets its own stream, so the connection stays usable for the other requests.
- A peer that drops an HTTP/2 stream (RST_STREAM, a GOAWAY that refuses it, a stream-level protocol error) ends every
  operation that waits on it at once, including an upload that is blocked on flow control.
- `ReadWriteTimeOut` is **not** a deadline. A server that delivers a body slowly, staying below the inactivity
  timeout between chunks, is allowed to take as long as it needs; use `RequestTimeout` for a hard limit.

## Example
```csharp
using MVNet;

CookieStorage cookies = new CookieStorage();

using FetchClient client = new FetchClient();
client.ReadWriteTimeOut = TimeSpan.FromSeconds(10);
client.ConnectTimeout = TimeSpan.FromSeconds(10);
client.Proxy = ProxyClient.Parse("http://127.0.0.1:10808");

using HttpRequest req = new HttpRequest("https://www.google.com/");
req.Cookies = cookies;
req.AddHeader("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/115.0.0.0 Safari/537.36");

using HttpResponse res = await client.SendAsync(req);
string source = await res.Content.ReadAsStringAsync();

Console.WriteLine(source);
```

## How to add header?
```csharp
using HttpRequest req = new HttpRequest("https://www.example.com/");
req.AddHeader("name", "value");
```

## How to add cookie?
```csharp
using HttpRequest req = new HttpRequest("https://www.example.com/");
req.AddCookie("name", "value");
```

## How to change proxy?
```csharp
using FetchClient client = new()
client.Proxy = ProxyClient.Parse("http://127.0.0.1:8080"); //http
//or
client.Proxy = ProxyClient.Parse("socks4://127.0.0.1:1080"); //socks4
//or
client.Proxy = ProxyClient.Parse("socks4a://127.0.0.1:1080"); //socks4a
//or
client.Proxy = ProxyClient.Parse("socks5://127.0.0.1:1080"); //socks5
```

## 📌 Credits

- [Leaf.xNet](https://github.com/csharp-leaf/Leaf.xNet) — HTTP Library. Impoved original xNet.
- [RuriLib.Http](https://github.com/openbullet/OpenBullet2/tree/master/RuriLib.Http) — This is a library that provides a custom HTTP client.
- [RuriLib.Proxies](https://github.com/openbullet/OpenBullet2/tree/master/RuriLib.Proxies) — This is a library that can proxy a TcpClient via a proxy server.
- [hpack](https://github.com/ringostarr80/hpack) — Header Compression for HTTP/2 written in C#.