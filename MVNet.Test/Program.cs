using MVNet;

try
{
    Console.Title = "MVNet.Test";

    int bot = 1;
    var tasks = Enumerable.Range(1, bot).Select(async i =>
    {
        try
        {
            using FetchClient client = new();
            client.ReadWriteTimeOut = TimeSpan.FromSeconds(10);
            client.ConnectTimeout = TimeSpan.FromSeconds(10);

            using HttpRequest req = new("https://www.google.com/");
            req.AddHeader("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/115.0.0.0 Safari/537.36");

            using HttpResponse res = await client.SendAsync(req);
            var content = await res.Content.ReadAsStringAsync();

            Console.WriteLine($"Request #{i}: HTTP/{res.Version} - StatusCode: {(int)res.StatusCode} - Content: {content.Length}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Request #{i}: ERROR");
            Console.WriteLine(ex.ToString());
        }
    });

    await Task.WhenAll(tasks);
}
catch (Exception ex)
{
    Console.WriteLine(ex.Message);
}

Console.WriteLine();
Console.WriteLine("Press any key to exit...");
Console.ReadKey();
