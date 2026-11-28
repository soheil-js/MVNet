using System.Net;
using System.Text;

namespace MVNet
{
    /// <summary>
    /// An HTTP request that can be sent using a <see cref="FetchClient"/>.
    /// </summary>
    public class HttpRequest : IDisposable
    {
        /// <summary>
        /// Whether to write the absolute URI in the first line of the request instead of
        /// the relative path (e.g. https://example.com/abc instead of /abc)
        /// </summary>
        public bool AbsoluteUriInFirstLine { get; set; } = false;

        /// <summary>
        /// The HTTP version to use. Defaults to 2.0.
        /// <para>
        /// is chosen depends on <see cref="FetchClient.VersionPolicy"/>: with the default policy
        /// the client offers HTTP/2 via ALPN and falls back to HTTP/1.1 if the server does not support it.
        /// </para>
        /// </summary>
        public Version Version { get; set; } = HttpVersion.Version20;

        /// <summary>
        /// The HTTP method to use.
        /// </summary>
        public HttpMethod Method { get; set; } = HttpMethod.Get;

        /// <summary>
        /// The URI of the remote resource.
        /// </summary>
        public Uri Uri { get; set; }

        /// <summary>
        /// The cookies to send inside the Cookie header of this request.
        /// </summary>
        public CookieStorage Cookies { get; set; } = new();

        /// <summary>
        /// The headers of this request.
        /// </summary>
        public Dictionary<string, string> Headers { get; set; } = new();

        /// <summary>
        /// The content of this request.
        /// </summary>
        public HttpContent? Content { get; set; }

        public HttpRequest(Uri uri)
        {
            Uri = uri;
        }

        public HttpRequest(string uri) : this(new Uri(uri))
        {

        }


        /// <summary>
        /// Gets the raw bytes that will be sent on the network stream.
        /// </summary>
        /// <param name="cancellationToken">The token to cancel the operation</param>
        public async Task<byte[]> GetBytesAsync(CancellationToken cancellationToken = default)
        {
            using var ms = new MemoryStream();
            ms.Write(Encoding.ASCII.GetBytes(BuildFirstLine()));
            ms.Write(Encoding.ASCII.GetBytes(BuildHeaders()));

            if (Content != null)
            {
                ms.Write(await Content.ReadAsByteArrayAsync(cancellationToken));
            }

            return ms.ToArray();
        }

        private static readonly string newLine = "\r\n";

        /// <summary>
        /// Safely adds a header to the dictionary.
        /// </summary>
        public void AddHeader(string name, string value)
        {
            // Make sure Host is written properly otherwise it won't get picked up below
            if (name.Equals("Host", StringComparison.OrdinalIgnoreCase))
            {
                Headers["Host"] = value;
            }
            else
            {
                Headers[name] = value;
            }
        }

        public void AddCookie(string name, string value)
        {
            Cookies.Set(name, value, Uri.Host);
        }

        // Builds the first line, for example
        // GET /resource HTTP/1.1
        private string BuildFirstLine()
        {
            // The HTTP/1.x wire format only knows 1.0 and 1.1. A request that asked for a newer
            // version but ended up on HTTP/1.1 (e.g. the server did not select h2 via ALPN)
            // is serialized as HTTP/1.1.
            var wireVersion = Version.Major >= 2 ? new Version(1, 1) : Version;

            return $"{Method.Method} {(AbsoluteUriInFirstLine ? Uri.AbsoluteUri : Uri.PathAndQuery)} HTTP/{wireVersion}{newLine}";
        }

        // Builds the headers, for example
        // Host: example.com
        // Connection: Close
        private string BuildHeaders()
        {
            // NOTE: Do not use AppendLine because it appends \n instead of \r\n
            // on Unix-like systems.
            var sb = new StringBuilder();

            foreach (var header in CollectHeaders(addConnectionClose: true))
            {
                sb.Append(header.Key)
                  .Append(": ")
                  .Append(header.Value)
                  .Append(newLine);
            }

            // Write the final blank line after all headers
            sb.Append(newLine);

            return sb.ToString();
        }

        /// <summary>
        /// Collects every header that has to be sent with this request (Host, user headers, cookies and
        /// content headers), independently of the protocol that will serialize them.
        /// Empty values are skipped. Protocol handlers are responsible for the final encoding
        /// (HTTP/1.1 text lines, HTTP/2 HPACK, ...).
        /// </summary>
        /// <param name="addConnectionClose">
        /// Adds <c>Connection: Close</c> when no Connection header was set. Only meaningful for HTTP/1.x.
        /// </param>
        internal List<KeyValuePair<string, string>> CollectHeaders(bool addConnectionClose)
        {
            var finalHeaders = new List<KeyValuePair<string, string>>();

            // Add the Host header if not already provided
            // (Authority includes the port only when it is not the default one for the scheme)
            if (!HeaderExists("Host", out _))
            {
                finalHeaders.Add("Host", Uri.Authority);
            }

            // If there is no Connection header, add it
            if (addConnectionClose && !HeaderExists("Connection", out _))
            {
                finalHeaders.Add("Connection", "Close");
            }

            // Add the non-content headers
            foreach (var header in Headers)
            {
                finalHeaders.Add(header);
            }

            // Add the Cookie header if not set manually and container not null
            var cookies = Cookies.GetCookies(Uri);
            if (!HeaderExists("Cookie", out _) && cookies.Count > 0)
            {
                var cookieBuilder = new StringBuilder();

                foreach (Cookie cookie in cookies)
                {
                    cookieBuilder.Append($"{cookie.Name}={cookie.Value}; ");
                }

                // Remove the last ; and space if not empty
                if (cookieBuilder.Length > 2)
                {
                    cookieBuilder.Remove(cookieBuilder.Length - 2, 2);
                }

                finalHeaders.Add("Cookie", cookieBuilder);
            }

            // Add the content headers
            if (Content != null)
            {
                foreach (var header in Content.Headers)
                {
                    // If it was already set, skip
                    if (!HeaderExists(header.Key, out _))
                    {
                        finalHeaders.Add(header.Key, string.Join(' ', header.Value));
                    }
                }

                // Add the Content-Length header if not already present
                if (!finalHeaders.Any(h => h.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)))
                {
                    var contentLength = Content.Headers.ContentLength;

                    if (contentLength.HasValue && contentLength.Value > 0)
                    {
                        finalHeaders.Add("Content-Length", contentLength);
                    }
                }
            }

            finalHeaders.RemoveAll(h => string.IsNullOrEmpty(h.Value));
            return finalHeaders;
        }

        /// <summary>
        /// Whether the serialized request allows the connection to stay open after the exchange.
        /// Only meaningful for HTTP/1.x: <see cref="CollectHeaders"/> adds <c>Connection: Close</c> when the caller
        /// did not set a Connection header.
        /// </summary>
        internal bool RequestsKeepAlive()
        {
            if (HeaderExists("Connection", out var actualName))
            {
                return !Headers[actualName!].Contains("close", StringComparison.OrdinalIgnoreCase);
            }

            return false;
        }

        /// <summary>
        /// Reads the body of this request, or returns null if there is none.
        /// </summary>
        internal async Task<byte[]?> GetBodyBytesAsync(CancellationToken cancellationToken = default)
        {
            if (Content == null)
            {
                return null;
            }

            return await Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Checks whether a header that matches a given <paramref name="name"/> exists. If it exists,
        /// its original name will be written to <paramref name="actualName"/>.
        /// </summary>
        public bool HeaderExists(string name, out string? actualName)
        {
            var key = Headers.Keys.FirstOrDefault(k => k.Equals(name, StringComparison.OrdinalIgnoreCase));
            actualName = key;
            return key != null;
        }

        /// <inheritdoc/>
        public void Dispose() => Content?.Dispose();
    }
}
