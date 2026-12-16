using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace DescriptionTranslator
{
    internal interface ITranslator
    {
        int Limit { get; }
        Task<string[]> Request(string[] inputs, CancellationToken token);
    }

    internal sealed class TranslationError : Exception
    {
        public readonly bool Stop;
        public TranslationError(string message, bool stop) : base(message) { Stop = stop; }
    }

    internal sealed class Language
    {
        public readonly string Name, Google, Microsoft;
        private Language(string name, string google, string microsoft = null)
        { Name = name; Google = google; Microsoft = microsoft ?? google; }
        public override string ToString() { return Name; }
        public static readonly Language[] All = {
            new Language("简体中文", "zh-CN", "zh-Hans"), new Language("繁體中文", "zh-TW", "zh-Hant"),
            new Language("英语", "en"), new Language("日语", "ja"), new Language("韩语", "ko"),
            new Language("法语", "fr"), new Language("德语", "de"), new Language("西班牙语", "es"),
            new Language("意大利语", "it"), new Language("葡萄牙语", "pt"), new Language("俄语", "ru"),
            new Language("越南语", "vi"), new Language("泰语", "th"), new Language("印尼语", "id"),
            new Language("波兰语", "pl"), new Language("荷兰语", "nl"), new Language("乌克兰语", "uk"),
            new Language("土耳其语", "tr"), new Language("阿拉伯语", "ar"), new Language("瑞典语", "sv")
        };
    }

    internal abstract class OnlineTranslator : ITranslator
    {
        // Use the Windows proxy, no redirects (especially when a request carries a key).
        private static readonly HttpClient Shared = NewClient(false);
        protected static HttpClient NewClient(bool sessionCookies, int timeoutSeconds = 32)
        {
            var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = sessionCookies,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate };
            // Some net462 hosts still default to TLS 1.0. Limit the override to our own handler on newer runtimes.
            var property = handler.GetType().GetProperty("SslProtocols");
            if (property != null && property.CanWrite && (int)ServicePointManager.SecurityProtocol != 0 &&
                (ServicePointManager.SecurityProtocol & SecurityProtocolType.Tls12) == 0)
                property.SetValue(handler, System.Security.Authentication.SslProtocols.Tls12, null);
            return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(timeoutSeconds), MaxResponseContentBufferSize = 3000000 };
        }
        protected readonly string Target;
        private readonly HttpClient client;
        internal RequestGate Gate = new RequestGate();
        internal int Interval = 1500;
        protected virtual bool Web { get { return false; } }
        public virtual int Limit { get { return 4500; } }
        protected OnlineTranslator(string target, HttpClient http) { Target = target; client = http ?? Shared; }
        public abstract Task<string[]> Request(string[] inputs, CancellationToken token);

        protected async Task<string[]> MapLines(string full, string[] inputs, CancellationToken token)
        {
            if (inputs.Length == 1) return new[] { full };
            string[] answers = full.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            if (answers.Length == inputs.Length && answers.All(s => !string.IsNullOrWhiteSpace(s))) return answers;
            // If line boundaries disappeared, never guess which HTML node a translation belongs to.
            var separate = new string[inputs.Length];
            for (int i = 0; i < inputs.Length; i++)
                separate[i] = (await Request(new[] { inputs[i] }, token).ConfigureAwait(false))[0];
            return separate;
        }

        protected static HttpRequestMessage Post(string uri, object value)
        {
            return new HttpRequestMessage(HttpMethod.Post, uri) {
                Content = new StringContent(JsonConvert.SerializeObject(value), Encoding.UTF8, "application/json")
            };
        }

        protected async Task<JToken> Send(HttpRequestMessage request, CancellationToken token)
        {
            var text = await Download(request, token).ConfigureAwait(false);
            try { return JToken.Parse(text); }
            catch (JsonException) { throw new TranslationError("翻译服务未返回有效数据。若网页要求验证，请稍后再试或手动切换服务。", true); }
        }

        protected virtual void CheckStatus(int status) { }

        protected async Task<string> Download(HttpRequestMessage request, CancellationToken token)
        {
            using (request)
            {
                await Gate.Enter(Interval, token).ConfigureAwait(false);
                try
                {
                    using (var response = await client.SendAsync(request, token).ConfigureAwait(false))
                    {
                        int status = (int)response.StatusCode;
                        if (!response.IsSuccessStatusCode)
                        {
                            if (status == 429 || (status == 503 && response.Headers.RetryAfter != null))
                                throw Gate.Limited(response.Headers.RetryAfter, status);
                            CheckStatus(status);
                            if (status == 401 || status == 403) throw new TranslationError(Web ?
                                "网页翻译服务拒绝访问，已停止。请稍后再试或手动切换服务。" : "鉴权失败，请检查密钥、区域、服务权限或配额。", true);
                            if (status == 400 && !Web) throw new TranslationError("请求被拒绝 (400)，请核对密钥与语言。", true);
                            throw new TranslationError("服务暂不可用 (HTTP " + status + ")。", Web || status >= 500 || status < 400);
                        }
                        return await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException)
                {
                    token.ThrowIfCancellationRequested();
                    throw new TranslationError("连接超时，请检查网络和系统代理后重试。", true);
                }
                catch (HttpRequestException) { throw new TranslationError("无法连接翻译服务，请检查网络和系统代理。", true); }
                finally { Gate.Exit(); }
            }
        }
    }

    internal sealed class GoogleWeb : OnlineTranslator
    {
        public override int Limit { get { return 560; } }
        public GoogleWeb(string target, HttpClient http = null) : base(target, http) { }
        protected override bool Web { get { return true; } }

        public override async Task<string[]> Request(string[] inputs, CancellationToken token)
        {
            string url = "https://translate.googleapis.com/translate_a/single?client=gtx&sl=auto&dt=t&tl=" +
                Uri.EscapeDataString(Target) + "&q=" + Uri.EscapeDataString(string.Join("\n", inputs));
            var root = await Send(new HttpRequestMessage(HttpMethod.Get, url), token).ConfigureAwait(false) as JArray;
            var segments = root == null ? null : root.First as JArray;
            if (segments == null || segments.Count == 0 || segments.Any(t => !(t is JArray) || t.First == null || t.First.Type != JTokenType.String))
                throw new TranslationError("谷歌网页接口响应异常，请稍后重试或换用官方服务。", true);
            string full = string.Concat(segments.Select(t => (string)t.First)).Trim();
            return await MapLines(full, inputs, token).ConfigureAwait(false);
        }
    }

    internal sealed class GoogleCloud : OnlineTranslator
    {
        private readonly string key;
        public GoogleCloud(string target, string key, HttpClient http = null) : base(target, http) { this.key = key; }
        public override async Task<string[]> Request(string[] inputs, CancellationToken token)
        {
            var request = Post("https://translation.googleapis.com/language/translate/v2", new { q = inputs, target = Target, format = "text" });
            request.Headers.Add("X-Goog-Api-Key", key);
            var root = await Send(request, token).ConfigureAwait(false);
            var results = root.SelectToken("data.translations") as JArray;
            if (results == null) throw new TranslationError("谷歌没有返回有效译文。", true);
            return results.Select(t => WebUtility.HtmlDecode((string)t["translatedText"])).ToArray();
        }
    }

    internal sealed class MicrosoftCloud : OnlineTranslator
    {
        private readonly string key, region;
        public MicrosoftCloud(string target, string key, string region, HttpClient http = null) : base(target, http)
        { this.key = key; this.region = region; }
        public override async Task<string[]> Request(string[] inputs, CancellationToken token)
        {
            var request = Post("https://api.cognitive.microsofttranslator.com/translate?api-version=3.0&textType=plain&to=" +
                Uri.EscapeDataString(Target), inputs.Select(s => new { Text = s }).ToArray());
            request.Headers.Add("Ocp-Apim-Subscription-Key", key);
            if (!string.IsNullOrWhiteSpace(region) && !region.Equals("global", StringComparison.OrdinalIgnoreCase))
                request.Headers.Add("Ocp-Apim-Subscription-Region", region);
            var results = await Send(request, token).ConfigureAwait(false) as JArray;
            if (results == null) throw new TranslationError("微软没有返回有效译文。", true);
            return results.Select(t => (string)t.SelectToken("translations[0].text")).ToArray();
        }
    }
}
