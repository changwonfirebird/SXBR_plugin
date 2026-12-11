using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SXBR.Bans;

namespace SXBR.Relay
{
    /// <summary>Stateless REST client for the central server. Every call carries the server key; there is no session.</summary>
    public sealed class RelayClient : IDisposable
    {
        private readonly HttpClient _http;

        public RelayClient(string baseUrl, string serverKey)
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            _http = new HttpClient { BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/"), Timeout = TimeSpan.FromSeconds(20) };
            _http.DefaultRequestHeaders.Add("X-Server-Key", serverKey);
            _http.DefaultRequestHeaders.UserAgent.ParseAdd("SXBR-Plugin/" + SxbrPlugin.PluginVersion);
        }

        public Task<ReportResponse> ReportAsync(ReportRequest request, CancellationToken ct)
            => SendAsync<ReportResponse>(HttpMethod.Post, "v1/plugin/report", request, ct);

        public Task<DeliveryPayloadResponse> GetDeliveryAsync(long id, CancellationToken ct)
            => SendAsync<DeliveryPayloadResponse>(HttpMethod.Get, "v1/plugin/deliveries/" + id, null, ct);

        public Task PostResultAsync(long id, string result, CancellationToken ct)
            => SendAsync<object>(HttpMethod.Post, "v1/plugin/deliveries/" + id + "/result", new DeliveryResultRequest { Result = result }, ct);

        private async Task<T> SendAsync<T>(HttpMethod method, string path, object body, CancellationToken ct) where T : class
        {
            using (var req = new HttpRequestMessage(method, path))
            {
                if (body != null)
                    req.Content = new StringContent(JsonSerializer.Serialize(body, LocalBanStore.Json), Encoding.UTF8, "application/json");
                using (var res = await _http.SendAsync(req, ct).ConfigureAwait(false))
                {
                    var text = res.Content == null ? "" : await res.Content.ReadAsStringAsync().ConfigureAwait(false);
                    if (!res.IsSuccessStatusCode)
                        throw new RelayException((int)res.StatusCode, text);
                    if (res.StatusCode == HttpStatusCode.NoContent || string.IsNullOrWhiteSpace(text) || typeof(T) == typeof(object))
                        return null;
                    return JsonSerializer.Deserialize<T>(text, LocalBanStore.Json);
                }
            }
        }

        public void Dispose() => _http.Dispose();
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
