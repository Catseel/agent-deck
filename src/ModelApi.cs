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
        // Keep both model discovery and prompts on this machine, including with an HTTP proxy set.
        static readonly HttpClient Loopback = new HttpClient(new HttpClientHandler {
            AllowAutoRedirect = false, UseCookies = false, UseProxy = false,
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
            bool discover = body == null;
            Json.Require(!discover || p.Local, "仅支持读取本机模型列表");
            using (var request = new HttpRequestMessage(discover ? HttpMethod.Get : HttpMethod.Post,
                config.address + (discover ? "/models" : p.Route)))
            {
                if (p.Claude)
                {
                    request.Headers.Add("x-api-key", key);
                    request.Headers.Add("anthropic-version", "2023-06-01");
                }
                else if (key.Length > 0) request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + key);
                if (!discover) request.Content = new StringContent(Json.Encode(body), Encoding.UTF8, "application/json");
                try
                {
                    using (var response = (p.Local ? Loopback : Client).SendAsync(request, token).GetAwaiter().GetResult())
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
                catch (HttpRequestException)
                {
                    throw new InvalidOperationException(p.Local ? "请启动本机模型服务并检查端口和基础地址" :
                        p.Name + " 连接失败，请检查网络和服务地址");
                }
            }
        }

        public static object Models(Provider provider, ProviderConfig config, CancellationToken stop)
        {
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(12));
                try
                {
                    var response = Send(provider, config, null, timeout.Token);
                    Json.Require(response.Get("data") is IList, "当前服务未返回 OpenAI 兼容的模型列表");
                    return new { models = Items(response.Get("data")).Select(m => m.Str("id").Trim())
                        .Where(id => id.Length > 0 && id.Length <= 128 && !id.Any(Char.IsControl))
                        .Distinct(StringComparer.Ordinal).Take(512).ToArray() };
                }
                catch (OperationCanceledException) { throw new TimeoutException("读取本地模型列表超时"); }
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

        public static object Test(Provider provider, ProviderConfig config, CancellationToken stop, Action<Map> usage = null)
        {
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(provider.Local ? 120 : 45));
                var payload = new Map {
                    {"model", config.model}, {"stream", false}, {"max_tokens", 256},
                    {"messages", new[] { new { role = "user", content = "Reply with OK only." } }}
                };
                try
                {
                    var response = Send(provider, config, payload, timeout.Token);
                    var recorded = Usage(response.Child("usage"), provider.Claude);
                    var totals = recorded == null ? null : recorded.Totals();
                    if (usage != null) usage(totals);
                    var text = provider.Claude ? Items(response.Get("content")).FirstOrDefault(m => m.Str("type") == "text").Str("text") :
                        Message(response).Str("content");
                    Json.Require(!String.IsNullOrWhiteSpace(text), provider.Name + " 未返回文本，请检查模型是否支持对话");
                    return new { ok = true, model = config.model, usage = totals };
                }
                catch (OperationCanceledException) { throw new TimeoutException("模型测试超时"); }
            }
        }

        internal class ModelTokens
        {
            public long Input, Output, Cached, Total;
            public bool Partial;

            public Map Totals()
            {
                return new Map { { "inputTokens", Input }, { "outputTokens", Output }, { "cachedInputTokens", Cached },
                    { "totalTokens", Total }, { "partial", Partial } };
            }

            public object Wire()
            {
                return new { input_tokens = Input, output_tokens = Output, total_tokens = Total,
                    input_tokens_details = new { cached_tokens = Cached } };
            }
        }

        public static ModelTokens Usage(Map raw, bool claude)
        {
            if (raw == null) return null;
            var inputValue = raw.Get("prompt_tokens") ?? raw.Get("input_tokens");
            var outputValue = raw.Get("completion_tokens") ?? raw.Get("output_tokens");
            long cached = Count(claude ? raw.Get("cache_read_input_tokens") :
                raw.Child("prompt_tokens_details").Get("cached_tokens") ?? raw.Child("input_tokens_details").Get("cached_tokens")
                ?? raw.Get("prompt_cache_hit_tokens"));
            long input = Count(inputValue), output = Count(outputValue);
            if (claude) input += cached + Count(raw.Get("cache_creation_input_tokens"));
            long total = Math.Max(input + output, Count(raw.Get("total_tokens")));
            if (total == 0) return null;
            // A server reporting only total_tokens gives us no input/output breakdown.
            return new ModelTokens { Input = input, Output = output, Total = total, Cached = Math.Min(input, cached),
                Partial = inputValue == null || outputValue == null || total != input + output };
        }

        static long Count(object value)
        {
            long count;
            return Int64.TryParse(Convert.ToString(value), out count) && count >= 0 && count <= Int32.MaxValue ? count : 0;
        }
    }
}
