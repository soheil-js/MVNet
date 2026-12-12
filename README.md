# MVNet [![Nuget](https://img.shields.io/nuget/v/MVNet)](https://www.nuget.org/packages/MVNet/)
Lightweight, high-control HTTP/1.1 & HTTP/2 library for .NET

MVNet is an HTTP client library for **.NET 10**, built for applications that need more control over their requests than usual: proxies, TLS settings, cookies, connection pooling and inspection of the bytes that are sent. A single `FetchClient` can be shared by many concurrent requests.

## Features
- **HTTP/1.1 and HTTP/2:** ALPN negotiation over TLS, cleartext HTTP/2 (`h2c` with prior knowledge) and HPACK header compression.
- **Connection pooling:** HTTP/1.1 connections are reused (send `Connection: keep-alive`; the default is `Connection: Close`), and HTTP/2 requests are multiplexed.
- **Multiple HTTP/2 connections:** `ConnectionPool.Http2ConnectionsPerOrigin` spreads requests over several connections (default: 1).
- **Proxy support:** HTTP, SOCKS4, SOCKS4a and SOCKS5.
- **TLS control:** protocol versions, cipher suites (not applied on Windows) and custom certificate validation.
- **Cookies and redirects:** cookie storage and automatic handling of 3xx responses.
- **Decompression:** gzip, deflate and Brotli response bodies are decoded automatically.
- **Timeouts and retries:** separate connect, inactivity and total request timeouts, cancellation, and automatic retries when it is safe to repeat a request.
- **Extensibility and inspection:** register custom protocol handlers and read the raw request bytes.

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