using MVNet;
using System.Diagnostics;
using System.Net;

try
{
    Console.Title = "MVNet Example";

    const int bot = 20;
    const string url = "https://www.cloudflare.com/cdn-cgi/trace";
    const string userAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/115.0.0.0 Safari/537.36";

    foreach (var version in new[] { HttpVersion.Version11, HttpVersion.Version20 })
    {
        using FetchClient client = new();
        client.ConnectionPool.MaxConnectionsPerOrigin = bot;
        // The default is 8: with 20 HTTP/1.1 requests the other 12 connections would be closed after every round.
        client.ConnectionPool.MaxIdleConnectionsPerOrigin = bot;
        // HTTP/2 only: one connection per concurrent request. Set it to 1 to compare with a single connection.
        client.ConnectionPool.Http2ConnectionsPerOrigin = 1;
        client.ReadWriteTimeOut = TimeSpan.FromSeconds(10);
        client.ConnectTimeout = TimeSpan.FromSeconds(10);

        // Round 1 includes the TCP/TLS handshakes; rounds 2 and 3 reuse the connections.
        await RunAsync($"MVNet HTTP/{version}", async () =>
        {
            using HttpRequest req = new(url);
            req.Version = version;
            req.AddHeader("User-Agent", userAgent);
            req.AddHeader("Connection", "keep-alive");
            req.AddHeader("Accept-Encoding", "gzip, deflate, br");

            using HttpResponse res = await client.SendAsync(req);
            var content = await res.Content.ReadAsStringAsync();
            return $"HTTP/{res.Version} - {(int)res.StatusCode} - {content.Length} chars";
        });

        // The same load with System.Net.Http, as a baseline on the same network.
        using var baseline = new HttpClient(new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All
        });
        baseline.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", userAgent);
        baseline.DefaultRequestHeaders.TryAddWithoutValidation("Connection", "keep-alive");

        await RunAsync($"HttpClient HTTP/{version}", async () =>
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url)
            {
                Version = version,
                VersionPolicy = HttpVersionPolicy.RequestVersionOrLower
            };

            using var res = await baseline.SendAsync(req);
            var content = await res.Content.ReadAsStringAsync();
            return $"HTTP/{res.Version} - {(int)res.StatusCode} - {content.Length} chars";
        });
    }

    async Task RunAsync(string name, Func<Task<string>> send)
    {
        for (int round = 1; round <= 3; round++)
        {
            var total = Stopwatch.StartNew();
            var results = await Task.WhenAll(Enumerable.Range(1, bot).Select(async i =>
            {
                var watch = Stopwatch.StartNew();
                try
                {
                    var info = await send();
                    return $"  #{i}: {info} - {watch.ElapsedMilliseconds}ms";
                }
                catch (Exception ex)
                {
                    return $"  #{i}: ERROR => {ex.Message}";
                }
            }));
            total.Stop();

            Console.WriteLine($"{name} - round {round} - total {total.ElapsedMilliseconds}ms");
            foreach (var line in results) Console.WriteLine(line);
        }
    }
}
catch (Exception ex)
{
    Console.WriteLine(ex.Message);
}

Console.WriteLine();
Console.WriteLine("Press any key to exit...");
Console.ReadKey();