using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace DescriptionTranslator
{
    // Public Bing Translator form. Its anonymous session never shares cookies or keys with other services.
    internal sealed class MicrosoftWeb : OnlineTranslator, IDisposable
    {
        private const string Origin = "https://www.bing.com";
        private const string FormUri = Origin + "/translator";
        private readonly HttpClient owned;
        private string group, formId, formKey, formToken;
        private int counter;
        private DateTime refresh;
        public override int Limit { get { return 950; } }
        protected override bool Web { get { return true; } }

        public MicrosoftWeb(string target) : this(target, NewClient(true), true) { }
        internal MicrosoftWeb(string target, HttpClient http, bool own = false) : base(target, http)
        { owned = own ? http : null; }
        public void Dispose() { if (owned != null) owned.Dispose(); }

        private async Task OpenForm(CancellationToken token)
        {
            var html = await Download(new HttpRequestMessage(HttpMethod.Get, FormUri), token).ConfigureAwait(false);
            group = Regex.Match(html, "IG:\\s*\"([0-9a-fA-F]{16,64})\"").Groups[1].Value;
            formId = Regex.Match(html, "data-iid=\"(translator\\.[\\w.]+)\"").Groups[1].Value;
            var fields = Regex.Match(html, @"params_AbusePreventionHelper\s*=\s*\[\s*(\d+)\s*,\s*""([^""\r\n]+)""");
            if (!fields.Success || group.Length == 0 || formId.Length == 0)
                throw new TranslationError("未能打开微软 Bing 翻译表单，可能需要网页验证或页面已变化。已停止。", true);
            formKey = fields.Groups[1].Value;
            formToken = fields.Groups[2].Value;
            counter = 0;
            refresh = DateTime.UtcNow.AddMinutes(8);
        }

        public override async Task<string[]> Request(string[] inputs, CancellationToken token)
        {
            if (DateTime.UtcNow >= refresh) await OpenForm(token).ConfigureAwait(false);
            string endpoint = Origin + "/ttranslatev3?isVertical=1&IG=" + group + "&IID=" + formId + "." + (++counter);
            var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
            request.Headers.Referrer = new Uri(FormUri);
            request.Headers.Add("Origin", Origin);
            request.Content = new FormUrlEncodedContent(new Dictionary<string, string> {
                { "fromLang", "auto-detect" }, { "to", Target }, { "text", string.Join("\n", inputs) },
                { "key", formKey }, { "token", formToken }
            });
            var data = await Send(request, token).ConfigureAwait(false);
            if ((string)data.SelectToken("statusCode") == "429") throw Gate.Limited(null, 429);
            var rows = data as JArray;
            var translation = rows == null || rows.Count != 1 ? null : rows[0].SelectToken("translations[0]") as JObject;
            if (translation == null || !string.Equals((string)translation["to"], Target, StringComparison.OrdinalIgnoreCase) ||
                translation["text"] == null || translation["text"].Type != JTokenType.String || string.IsNullOrWhiteSpace((string)translation["text"]))
                throw new TranslationError("微软 Bing 未返回对应语言的完整译文，可能需要验证或暂时不可用。已停止。", true);
            return await MapLines(((string)translation["text"]).Trim(), inputs, token).ConfigureAwait(false);
        }
    }
}
