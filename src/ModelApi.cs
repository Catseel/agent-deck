using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace AgentDeck
{
    static class ModelApi
    {
        // Keep API keys on this side of the relay. Never include provider error bodies in UI logs.
        static readonly HttpClient Client = new HttpClient(new HttpClientHandler {
            AllowAutoRedirect = false, UseCookies = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        }) { Timeout = Timeout.InfiniteTimeSpan, MaxResponseContentBufferSize = 16000000 };

        static ModelApi()
        {
            // Framework csc targets the older runtime defaults. Let Windows negotiate TLS.
            ServicePointManager.SecurityProtocol = (SecurityProtocolType)0;
        }

        public static Map Send(Provider p, ProviderConfig config, Map body, CancellationToken token)
        {
            var key = LocalProviders.Key(p, config);
            using (var request = new HttpRequestMessage(HttpMethod.Post, config.address + p.Route))
            {
                if (p.Claude)
                {
                    request.Headers.Add("x-api-key", key);
                    request.Headers.Add("anthropic-version", "2023-06-01");
                }
                else request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + key);
                request.Content = new StringContent(Json.Encode(body), Encoding.UTF8, "application/json");
                try
                {
                    using (var response = Client.SendAsync(request, token).GetAwaiter().GetResult())
                    {
                        int status = (int)response.StatusCode;
                        string hint = status == 401 || status == 403 ? "请检查 API Key、区域和模型权限" :
                            status == 429 ? "服务限流或额度不足" : "请检查基础地址、模型 ID 和接口兼容性";
                        Json.Require(response.IsSuccessStatusCode, p.Name + " HTTP " + status + " · " + hint);
                        var text = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                        Map result;
                        try { result = Json.Read<Map>(text); }
                        catch (Exception) { throw new InvalidOperationException(p.Name + " 返回了无效的 JSON"); }
                        Json.Require(result != null && result.Get("error") == null, p.Name + " 返回错误，请检查模型和凭据");
                        return result;
                    }
                }
                catch (HttpRequestException) { throw new InvalidOperationException(p.Name + " 连接失败，请检查网络和服务地址"); }
            }
        }

        public static IEnumerable<Map> Items(object value)
        {
            var list = value as IList;
            return list == null ? Enumerable.Empty<Map>() : list.OfType<Map>();
        }

        public static Map Message(Map response)
        {
            return Items(response.Get("choices")).FirstOrDefault().Child("message");
        }

        public static object Test(Provider provider, ProviderConfig config, CancellationToken stop)
        {
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(45));
                var payload = new Map {
                    {"model", config.model}, {"stream", false}, {"max_tokens", 256},
                    {"messages", new[] { new { role = "user", content = "Reply with OK only." } }}
                };
                try
                {
                    var response = Send(provider, config, payload, timeout.Token);
                    var text = provider.Claude ? Items(response.Get("content")).FirstOrDefault(m => m.Str("type") == "text").Str("text") :
                        Message(response).Str("content");
                    Json.Require(!String.IsNullOrWhiteSpace(text), provider.Name + " 未返回文本，请检查模型是否支持对话");
                    return new { ok = true, model = config.model };
                }
                catch (OperationCanceledException) { throw new TimeoutException("模型测试超时"); }
            }
        }

        public static object Usage(Map raw, bool claude)
        {
            if (raw == null) return null;
            long cached = Convert.ToInt64(claude ? raw.Get("cache_read_input_tokens") :
                raw.Child("prompt_tokens_details").Get("cached_tokens") ?? raw.Get("prompt_cache_hit_tokens"));
            long input = Convert.ToInt64(raw.Get(claude ? "input_tokens" : "prompt_tokens"));
            long output = Convert.ToInt64(raw.Get(claude ? "output_tokens" : "completion_tokens"));
            if (claude) input += cached + Convert.ToInt64(raw.Get("cache_creation_input_tokens"));
            long total = Math.Max(input + output, Convert.ToInt64(raw.Get("total_tokens")));
            if (total == 0) return null;
            return new { input_tokens = input, output_tokens = total - input, total_tokens = total,
                input_tokens_details = new { cached_tokens = cached } };
        }
    }
}
