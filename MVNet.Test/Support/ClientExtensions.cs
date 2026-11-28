namespace MVNet.Test
{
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

        /// <summary>
        /// Sends a request and returns the status together with the body text, which the fault tests need in order
        /// to assert on content and framing rather than only on lengths.
        /// </summary>
        public static async Task<(int Status, string Body)> SendAndReadAsync(this FetchClient client, Uri uri,
            Version version, HttpMethod? method = null, HttpContent? content = null, string? connection = null,
            CancellationToken cancellationToken = default)
        {
            using var request = new HttpRequest(uri)
            {
                Version = version,
                Method = method ?? (content == null ? HttpMethod.Get : HttpMethod.Post),
                Content = content
            };

            if (connection != null)
            {
                request.AddHeader("Connection", connection);
            }

            using var response = await client.SendAsync(request, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);

            return ((int)response.StatusCode, body);
        }

        /// <summary>
        /// Builds the request used by the tests that need to inspect the response headers before disposing it.
        /// </summary>
        public static HttpRequest Request(Uri uri, Version version, string? connection = null)
        {
            var request = new HttpRequest(uri) { Version = version };

            if (connection != null)
            {
                request.AddHeader("Connection", connection);
            }

            return request;
        }
    }
}
