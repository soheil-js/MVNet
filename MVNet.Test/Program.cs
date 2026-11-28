using System.Diagnostics;
using MVNet;
using MVNet.Test;

return await TestProgram.RunAsync(args);

internal static class TestProgram
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(120);

    public static async Task<int> RunAsync(string[] args)
    {
        string? filter = args.FirstOrDefault(a => !a.StartsWith('-'));

        var tests = ConcurrencyTests.All();
        int passed = 0;
        int failed = 0;
        int skipped = 0;

        Console.WriteLine("MVNet concurrency tests");
        Console.WriteLine();

        foreach (var (name, run) in tests)
        {
            if (filter != null && !name.Contains(filter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var stopwatch = Stopwatch.StartNew();

            try
            {
                await run().WaitAsync(TestTimeout);
                stopwatch.Stop();

                Console.WriteLine($"PASS  {name} ({stopwatch.ElapsedMilliseconds} ms)");
                passed++;
            }
            catch (TestSkippedException ex)
            {
                stopwatch.Stop();
                Console.WriteLine($"SKIP  {name} ({ex.Message})");
                skipped++;
            }
            catch (Exception ex)
            {
                stopwatch.Stop();
                Console.WriteLine($"FAIL  {name} ({stopwatch.ElapsedMilliseconds} ms): {ex.GetType().Name}: {ex.Message}");
                Console.WriteLine(Indent(ex.ToString()));
                failed++;
            }
        }

        Console.WriteLine();
        Console.WriteLine($"{passed} passed, {failed} failed, {skipped} skipped");

        return failed == 0 ? 0 : 1;
    }

    private static string Indent(string text)
        => string.Join(Environment.NewLine, text.Split('\n').Select(line => "      " + line.TrimEnd()));
}

internal sealed class TestFailedException(string message) : Exception(message);

internal sealed class TestSkippedException(string message) : Exception(message);

internal static class Assert
{
    public static void True(bool condition, string message)
    {
        if (!condition)
        {
            throw new TestFailedException(message);
        }
    }

    public static void Equal<T>(T expected, T actual, string message)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
        {
            throw new TestFailedException($"{message}: expected {expected}, got {actual}");
        }
    }

    public static async Task ThrowsAnyAsync<T>(Func<Task> action) where T : Exception
    {
        try
        {
            await action();
        }
        catch (T)
        {
            return;
        }
        catch (Exception ex)
        {
            throw new TestFailedException($"expected {typeof(T).Name} but got {ex.GetType().Name}: {ex.Message}");
        }

        throw new TestFailedException($"expected {typeof(T).Name} but no exception was thrown");
    }

    /// <summary>
    /// Waits for the tasks and fails only when they do not finish at all. Exceptions are expected here: a
    /// disposed client must fail its requests instead of hanging them.
    /// </summary>
    public static async Task CompletesWithoutHanging(Task[] tasks, TimeSpan timeout, string message)
    {
        try
        {
            await Task.WhenAll(tasks).WaitAsync(timeout);
        }
        catch (TimeoutException)
        {
            throw new TestFailedException(message);
        }
        catch (Exception)
        {
            // At least one request failed, which is fine: the point of the test is that none of them hang.
        }
    }
}

internal static class ClientExtensions
{
    public static async Task<(int Status, int Length)> GetAsync(this FetchClient client, string url, Version version,
        CancellationToken cancellationToken = default, string? connection = null, HttpContent? content = null,
        string? userAgent = null)
    {
        using var request = new HttpRequest(url)
        {
            Version = version,
            Method = content == null ? HttpMethod.Get : HttpMethod.Post,
            Content = content
        };

        if (connection != null)
        {
            request.AddHeader("Connection", connection);
        }

        if (userAgent != null)
        {
            request.AddHeader("User-Agent", userAgent);
        }

        using var response = await client.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);

        return ((int)response.StatusCode, body.Length);
    }
}
