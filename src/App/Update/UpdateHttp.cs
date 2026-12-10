using System;
using System.Diagnostics;
using System.IO;
using System.Net;

namespace Murmur.App.Update
{
    public sealed class UpdateHttpResponse
    {
        public int Status;
        public string Location;            // redirect target, as sent
        public bool RateLimited;           // 429, or 403 with x-ratelimit-remaining: 0
        public byte[] Body = new byte[0];  // only for 2xx
    }

    // One HTTP GET without following redirects. Injectable so tests never touch the network.
    public interface IUpdateHttp
    {
        // Throws IOException/WebException when the server can't be reached, InvalidDataException
        // when a 2xx body exceeds maxBytes.
        UpdateHttpResponse Get(Uri url, string accept, long maxBytes);
    }

    public sealed class UpdateHttpException : IOException
    {
        public UpdateHttpException(string message, int status, bool rateLimited) : base(message)
        {
            Status = status;
            RateLimited = rateLimited;
        }

        public int Status { get; private set; }
        public bool RateLimited { get; private set; }
    }

    // HTTPS-only GET with Murmur's own redirect policy (the same pattern as ModelDownloader:
    // AllowAutoRedirect off, each hop validated). Requests carry only the User-Agent
    // "Murmur/<version>" and an Accept header: no tokens, cookies or Windows credentials.
    public sealed class UpdateFetcher
    {
        private const int MaxRedirects = 5;
        private static readonly string[] StartHosts = { "api.github.com", "github.com" };
        private static readonly string[] RedirectHosts = { "github.com", "objects.githubusercontent.com", "release-assets.githubusercontent.com" };
        private readonly IUpdateHttp _http;

        public UpdateFetcher(IUpdateHttp http)
        {
            if (http == null) throw new ArgumentNullException("http");
            _http = http;
        }

        public static bool IsAllowedStart(Uri url) { return IsHttpsHost(url, StartHosts); }
        public static bool IsAllowedRedirect(Uri url) { return IsHttpsHost(url, RedirectHosts); }

        private static bool IsHttpsHost(Uri url, string[] hosts)
        {
            if (url == null || !url.IsAbsoluteUri || url.Scheme != Uri.UriSchemeHttps || !url.IsDefaultPort) return false;
            if (!String.IsNullOrEmpty(url.UserInfo)) return false;
            foreach (string host in hosts)
                if (String.Equals(url.Host, host, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        public byte[] Get(string url, string accept, long maxBytes)
        {
            Uri current;
            if (!Uri.TryCreate(url, UriKind.Absolute, out current) || !IsAllowedStart(current))
                throw new InvalidDataException("Refusing to download from " + SafeHost(current) + ".");
            for (int hop = 0; ; hop++)
            {
                UpdateHttpResponse response = _http.Get(current, accept, maxBytes);
                if (response.Status >= 200 && response.Status < 300)
                {
                    if (response.Body == null || response.Body.LongLength > maxBytes) throw new InvalidDataException("The download is larger than expected.");
                    return response.Body;
                }
                if (IsRedirect(response.Status))
                {
                    Uri next;
                    if (hop >= MaxRedirects || String.IsNullOrEmpty(response.Location) || !Uri.TryCreate(current, response.Location, out next))
                        throw new InvalidDataException("GitHub returned an invalid redirect.");
                    if (!IsAllowedRedirect(next)) throw new InvalidDataException("Refusing a redirect to " + SafeHost(next) + ".");
                    current = next;
                    continue;
                }
                if (response.RateLimited)
                    throw new UpdateHttpException("GitHub's rate limit was reached. Murmur will try again later.", response.Status, true);
                throw new UpdateHttpException("GitHub returned HTTP " + response.Status + ".", response.Status, false);
            }
        }

        private static string SafeHost(Uri url)
        {
            return url == null ? "an invalid address" : (url.Scheme + "://" + url.Host);
        }

        internal static bool IsRedirect(int status)
        {
            return status == 301 || status == 302 || status == 303 || status == 307 || status == 308;
        }
    }

    public sealed class WebUpdateHttp : IUpdateHttp
    {
        private const SecurityProtocolType Tls13 = (SecurityProtocolType)12288;
        private const int TimeoutMs = 30000;                                // per request and per read
        public static readonly TimeSpan Deadline = TimeSpan.FromMinutes(5);  // whole body
        private readonly string _userAgent;

        public WebUpdateHttp(string version)
        {
            _userAgent = "Murmur/" + (String.IsNullOrEmpty(version) ? "dev" : version);
        }

        public UpdateHttpResponse Get(Uri url, string accept, long maxBytes)
        {
            if (url.Scheme != Uri.UriSchemeHttps) throw new InvalidDataException("Updates use HTTPS only.");
            EnableModernTls();
            HttpWebRequest request = (HttpWebRequest)WebRequest.Create(url);
            request.AllowAutoRedirect = false;
            request.UseDefaultCredentials = false;
            request.Credentials = null;
            request.PreAuthenticate = false;
            request.CookieContainer = null;
            request.Timeout = TimeoutMs;
            request.ReadWriteTimeout = TimeoutMs;
            request.AutomaticDecompression = DecompressionMethods.None;
            request.UserAgent = _userAgent;
            request.Accept = accept;
            if (url.Host == "api.github.com") request.Headers["X-GitHub-Api-Version"] = "2022-11-28";
            HttpWebResponse response;
            try { response = (HttpWebResponse)request.GetResponse(); }
            catch (WebException error)
            {
                response = error.Response as HttpWebResponse;
                if (response == null) throw;
            }
            using (response)
            {
                UpdateHttpResponse result = new UpdateHttpResponse();
                result.Status = (int)response.StatusCode;
                result.Location = response.Headers[HttpResponseHeader.Location];
                result.RateLimited = result.Status == 429 || (result.Status == 403 && response.Headers["x-ratelimit-remaining"] == "0");
                if (result.Status < 200 || result.Status >= 300) return result;
                if (response.ContentLength > maxBytes) throw new InvalidDataException("The download is larger than expected.");
                Stopwatch clock = Stopwatch.StartNew();
                using (Stream body = response.GetResponseStream())
                    result.Body = ReadBody(body, maxBytes, Deadline, delegate { return clock.Elapsed; });
                return result;
            }
        }

        // A slow server can't hold a download open forever: each read times out after 30 s and the
        // whole body must arrive within `deadline`.
        internal static byte[] ReadBody(Stream body, long maxBytes, TimeSpan deadline, Func<TimeSpan> elapsed)
        {
            using (MemoryStream copy = new MemoryStream())
            {
                byte[] buffer = new byte[65536];
                int read;
                while ((read = body.Read(buffer, 0, buffer.Length)) > 0)
                {
                    if (copy.Length + read > maxBytes) throw new InvalidDataException("The download is larger than expected.");
                    copy.Write(buffer, 0, read);
                    if (elapsed() > deadline) throw new IOException("The download took too long.");
                }
                return copy.ToArray();
            }
        }

        private static void EnableModernTls()
        {
            const SecurityProtocolType modern = SecurityProtocolType.Tls12 | Tls13;
            if (ServicePointManager.SecurityProtocol == modern) return;
            try { ServicePointManager.SecurityProtocol = modern; }
            catch (NotSupportedException) { ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12; }
        }
    }
}
