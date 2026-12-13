using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SXBR.Bans;

namespace SXBR.Relay
{
    /// <summary>
    /// Stateless REST client for the central server. Every call carries the server key and the protocol version; there is no session.
    /// Every response is checked for the server's protocol version (<see cref="ProtocolHeader"/>); a different value throws
    /// <see cref="ProtocolMismatchException"/> before the body is used.
    /// </summary>
    public sealed class RelayClient : IDisposable
    {
        public const string ProtocolHeader = "X-SXBR-Protocol";

        private readonly HttpClient _http;

        public RelayClient(string baseUrl, string serverKey)
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            _http = new HttpClient { BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/"), Timeout = TimeSpan.FromSeconds(20) };
            _http.DefaultRequestHeaders.Add("X-Server-Key", serverKey);
            _http.DefaultRequestHeaders.Add(ProtocolHeader, SxbrPlugin.Protocol.ToString());
            _http.DefaultRequestHeaders.UserAgent.ParseAdd("SXBR-Plugin/" + SxbrPlugin.PluginVersion);
        }

        /// <summary>Side-effect free check made before anything else starts.</summary>
        public Task<ProtocolResponse> ProtocolAsync(CancellationToken ct)
            => SendAsync<ProtocolResponse>(HttpMethod.Get, "v1/plugin/protocol", null, ct);

        public Task<ReportResponse> ReportAsync(ReportRequest request, CancellationToken ct)
            => SendAsync<ReportResponse>(HttpMethod.Post, "v1/plugin/report", request, ct);

        /// <summary>Result of an incoming item: deliveries/{id}/result for DELIVERY, relays/{id}/result for RELAY.</summary>
        public Task PostResultAsync(string type, long id, string result, CancellationToken ct)
            => SendAsync<object>(HttpMethod.Post, "v1/plugin/" + (type == "RELAY" ? "relays/" : "deliveries/") + id + "/result", new DeliveryResultRequest { Result = result }, ct);

        /// <summary>All results of one report in one call (avoids bursts that trip rate limits in front of the central server).</summary>
        public Task<ResultsResponse> PostResultsAsync(List<ResultItem> results, CancellationToken ct)
            => SendAsync<ResultsResponse>(HttpMethod.Post, "v1/plugin/results", new ResultsRequest { Results = results }, ct);

        private async Task<T> SendAsync<T>(HttpMethod method, string path, object body, CancellationToken ct) where T : class
        {
            using (var req = new HttpRequestMessage(method, path))
            {
                if (body != null)
                    req.Content = new StringContent(JsonSerializer.Serialize(body, LocalBanStore.Wire), Encoding.UTF8, "application/json");
                using (var res = await _http.SendAsync(req, ct).ConfigureAwait(false))
                {
                    CheckProtocol(res);
                    var text = res.Content == null ? "" : await res.Content.ReadAsStringAsync().ConfigureAwait(false);
                    if (!res.IsSuccessStatusCode)
                        throw new RelayException((int)res.StatusCode, text);
                    if (res.StatusCode == HttpStatusCode.NoContent || string.IsNullOrWhiteSpace(text) || typeof(T) == typeof(object))
                        return null;
                    return JsonSerializer.Deserialize<T>(text, LocalBanStore.Json);
                }
            }
        }

        /// <summary>
        /// A different value always stops the plugin. A successful response without the header comes from a central server
        /// older than the protocol check, so it stops too. An error response without it (a proxy page, an outage) is an ordinary failure.
        /// </summary>
        private static void CheckProtocol(HttpResponseMessage res)
        {
            string value = null;
            if (res.Headers.TryGetValues(ProtocolHeader, out var values))
                foreach (var v in values) { value = v?.Trim(); break; }
            if (value == null)
            {
                if (res.IsSuccessStatusCode) throw new ProtocolMismatchException(null);
                return;
            }
            if (value != SxbrPlugin.Protocol.ToString()) throw new ProtocolMismatchException(value);
        }

        public void Dispose() => _http.Dispose();
    }

    public sealed class ProtocolMismatchException : Exception
    {
        /// <summary>The central server's protocol version, or null when it sent none.</summary>
        public string ServerProtocol { get; }

        public ProtocolMismatchException(string serverProtocol)
            : base(serverProtocol == null
                ? "The central server did not report a protocol version (it is older than this plugin, protocol " + SxbrPlugin.Protocol + ")."
                : "Protocol version mismatch: the central server uses " + Clip(serverProtocol) + ", this plugin (" + SxbrPlugin.PluginVersion + ") uses " + SxbrPlugin.Protocol + ".")
        {
            ServerProtocol = serverProtocol;
        }

        private static string Clip(string s) => s.Length > 20 ? s.Substring(0, 20) : s;
    }

    public sealed class RelayException : Exception
    {
        public int Status { get; }

        public RelayException(int status, string body)
            : base("HTTP " + status + ": " + (body.Length > 300 ? body.Substring(0, 300) : body))
        {
            Status = status;
        }
    }
}
