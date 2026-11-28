# MVNet [![Nuget](https://img.shields.io/nuget/v/MVNet)](https://www.nuget.org/packages/MVNet/)
Lightweight, high-control HTTP/1.1 & HTTP/2 library for .NET

## Features
- **HTTP/1.1 & HTTP/2 Support:** Automatic protocol negotiation (ALPN) over TLS, cleartext HTTP/2 (`h2c` with prior knowledge), and HPACK header compression.
- **Built-in Proxy Support:** Connect through HTTP, SOCKS4, SOCKS4a, and SOCKS5 proxies, with quick presets for local debugging tools.
- **Extensible Protocol Architecture:** Easily plug in support for custom or future HTTP versions without modifying the core client.
- **Fine-Grained TLS Control:** Customize SSL/TLS protocol versions, cipher suites, and certificate validation behavior.
- **Smart Cookie & Redirect Management:** Automatic handling of 3xx redirects, cookie persistence, filtering, and file/byte serialization.
- **Low-Level Inspection & Performance:** Built on modern `.NET 10` pipelines with access to raw request bytes and frames.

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