using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace DescriptionTranslator
{
    // Keep all markup local. Rebuild from original slices instead of serializing an HTML DOM.
    internal sealed class Description
    {
        private sealed class Part
        {
            public string Raw;
            public string Text;
            public string Output;
        }

        private readonly List<Part> parts = new List<Part>();
        private readonly bool html;
        private static readonly Regex Tags = new Regex(
            @"<!--.*?-->|<![a-z][^>]*>|<(?<end>/?)(?<name>[a-z][\w:.-]*)(?=\s|/?>)(?:[^<>""']|""[^""]*""|'[^']*')*>",
            RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        private static readonly Regex Lines = new Regex(@"[^\r\n]+|\r\n?|\n");
        private static readonly Regex Exclude = new Regex(@"\btranslate\s*=\s*['""]?no\b|\bnotranslate\b", RegexOptions.IgnoreCase);
        private static readonly HashSet<string> Ignore = new HashSet<string>("script style pre code svg math textarea noscript iframe template head".Split(' '));
        private static readonly HashSet<string> VoidTags = new HashSet<string>("area base br col embed hr img input link meta param source track wbr".Split(' '));
        private static readonly HashSet<string> Blocks = new HashSet<string>("br p h1 h2 h3 h4 h5 h6 div li tr hr ul ol blockquote section".Split(' '));
        public int Characters { get { return parts.Sum(x => x.Text == null ? 0 : x.Text.Length); } }
        public string Readable { get; private set; }

        public Description(string source, int limit)
        {
            source = source ?? "";
            var visible = new StringBuilder();
            var tags = Tags.Matches(source);
            html = tags.Count != 0;
            string blocked = null;
            int depth = 0, pos = 0;
            foreach (Match match in tags)
            {
                var fragment = source.Substring(pos, match.Index - pos);
                if (blocked == null) AddText(fragment, limit, visible); else Literal(fragment);
                Literal(match.Value);
                pos = match.Index + match.Length;
                string tag = match.Groups["name"].Value.ToLowerInvariant();
                bool close = match.Groups["end"].Length > 0;
                bool standalone = VoidTags.Contains(tag) || match.Value.EndsWith("/>");
                if (blocked != null)
                {
                    if (tag == blocked && !standalone && (depth += close ? -1 : 1) == 0) blocked = null;
                }
                else if (tag.Length > 0 && !close && !standalone && (Ignore.Contains(tag) || Exclude.IsMatch(match.Value)))
                {
                    blocked = tag;
                    depth = 1;
                }
                else if (Blocks.Contains(tag) && visible.Length > 0 && visible[visible.Length - 1] != '\n') visible.AppendLine();
            }
            if (blocked == null) AddText(source.Substring(pos), limit, visible); else Literal(source.Substring(pos));
            Readable = visible.ToString().Trim();
        }

        private void Literal(string s) { if (s.Length > 0) parts.Add(new Part { Raw = s }); }

        private void AddText(string fragment, int limit, StringBuilder visible)
        {
            visible.Append(html ? WebUtility.HtmlDecode(fragment) : fragment);
            foreach (Match line in Lines.Matches(fragment))
            {
                var raw = line.Value;
                var clean = raw.Trim();
                string text = html ? WebUtility.HtmlDecode(clean) : clean;
                if (!text.Any(char.IsLetterOrDigit) || Regex.IsMatch(text, @"^(?:https?://|www\.)\S+$", RegexOptions.IgnoreCase))
                {
                    Literal(raw);
                    continue;
                }
                int start = raw.Length - raw.TrimStart().Length;
                Literal(raw.Substring(0, start));
                int i = 0;
                while (i < text.Length)
                {
                    int end = Math.Min(text.Length, i + limit);
                    if (end < text.Length)
                    {
                        int j = end;
                        while (j > i + limit / 2 && !char.IsWhiteSpace(text[j - 1]) && ".!?。！？；".IndexOf(text[j - 1]) < 0) j--;
                        if (j > i + limit / 2) end = j;
                        if (char.IsHighSurrogate(text[end - 1])) end--;
                    }
                    string chunk = text.Substring(i, end - i);
                    string value = chunk.Trim();
                    if (value.Length == 0) Literal(chunk);
                    else
                    {
                        int offset = chunk.Length - chunk.TrimStart().Length;
                        Literal(chunk.Substring(0, offset));
                        string original = text.Length <= limit && text == value ? clean : (html ? WebUtility.HtmlEncode(value) : value);
                        parts.Add(new Part { Raw = original, Text = value });
                        Literal(chunk.Substring(offset + value.Length));
                    }
                    i = end;
                }
                Literal(raw.Substring(start + clean.Length));
            }
        }

        private IEnumerable<List<Part>> Batches(int limit)
        {
            var batch = new List<Part>();
            int size = 0;
            foreach (var part in parts.Where(p => p.Text != null))
            {
                if (batch.Count > 0 && (size + part.Text.Length + 1 > limit || batch.Count == 32))
                {
                    yield return batch;
                    batch = new List<Part>();
                    size = 0;
                }
                batch.Add(part);
                size += part.Text.Length + 1;
            }
            if (batch.Count > 0) yield return batch;
        }

        internal IEnumerable<string[]> RequestTexts(int limit)
        {
            return Batches(limit).Select(batch => batch.Select(p => p.Text).ToArray());
        }

        public async Task<string> Translate(ITranslator translator, CancellationToken token)
        {
            foreach (var batch in Batches(translator.Limit)) await Fill(batch, translator, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return string.Concat(parts.Select(p => p.Output ?? p.Raw));
        }

        private async Task Fill(List<Part> batch, ITranslator translator, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var values = await translator.Request(batch.Select(p => p.Text).ToArray(), token).ConfigureAwait(false);
            if (values == null || values.Length != batch.Count || values.Any(string.IsNullOrWhiteSpace))
                throw new TranslationError("译文缺失或分段数不符，未使用不完整的结果。", false);
            for (int i = 0; i < batch.Count; i++)
            {
                var value = values[i].Trim();
                if (value == batch[i].Text) batch[i].Output = batch[i].Raw;
                else batch[i].Output = html || value.Contains("<") ? WebUtility.HtmlEncode(value) : value;
            }
        }
    }
}
