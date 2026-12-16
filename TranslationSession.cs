using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace DescriptionTranslator
{
    internal sealed class Preferences
    {
        public bool Cache = true;
        public int Days = 0, Interval = 1500, BatchSize = 20, Pause = 30;
        public static readonly int[] Lifetimes = { 0, 7, 30, 90, 365 };
        public bool Valid()
        {
            return Lifetimes.Contains(Days) && Interval >= 500 && Interval <= 60000 &&
                BatchSize >= 0 && BatchSize <= 10000 && Pause >= 1 && Pause <= 3600;
        }
        public bool RestBefore(int completed)
        {
            return BatchSize > 0 && completed > 0 && completed % BatchSize == 0;
        }
    }

    // Every wire request passes through this gate, including the form GET and per-line fallbacks.
    internal sealed class RequestGate
    {
        private readonly SemaphoreSlim mutex = new SemaphoreSlim(1, 1);
        private readonly Stopwatch sinceLast = new Stopwatch();
        private DateTimeOffset until = DateTimeOffset.MinValue;
        private static readonly Dictionary<string, RequestGate> Gates = new Dictionary<string, RequestGate>();
        public static RequestGate For(string id)
        {
            lock (Gates)
            {
                if (!Gates.ContainsKey(id)) Gates[id] = new RequestGate();
                return Gates[id];
            }
        }
        public async Task Enter(int milliseconds, CancellationToken token)
        {
            await mutex.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var left = until - DateTimeOffset.UtcNow;
                if (left > TimeSpan.Zero) throw new TranslationError("该服务仍在限流，请至少等待 " + Math.Ceiling(left.TotalSeconds) + " 秒再试。", true);
                if (sinceLast.IsRunning)
                {
                    long delay;
                    while ((delay = milliseconds - sinceLast.ElapsedMilliseconds) > 0)
                        await Task.Delay((int)delay, token).ConfigureAwait(false);
                }
                token.ThrowIfCancellationRequested();
            }
            catch { mutex.Release(); throw; }
        }
        public void Exit() { sinceLast.Restart(); mutex.Release(); }
        public TranslationError Limited(RetryConditionHeaderValue header, int status)
        {
            var now = DateTimeOffset.UtcNow;
            var deadline = now.AddSeconds(60);
            if (header != null && header.Date.HasValue && header.Date.Value > deadline) deadline = header.Date.Value;
            if (header != null && header.Delta.HasValue && header.Delta.Value > deadline - now)
                deadline = header.Delta.Value >= DateTimeOffset.MaxValue - now ? DateTimeOffset.MaxValue : now + header.Delta.Value;
            until = deadline;
            return new TranslationError("服务限流或暂不可用 (" + status + ")，已停止。请至少等待 " + Math.Ceiling((deadline - now).TotalSeconds) + " 秒。", true);
        }
    }

    internal sealed partial class Storage
    {
        private string Config { get { return Path.Combine(folder, "preferences.dat"); } }
        public string CacheDir { get { return Path.Combine(folder, "Cache"); } }
        public Preferences LoadPreferences()
        {
            var settings = File.Exists(Config) ? Read<Preferences>(Config) : new Preferences();
            if (settings == null || !settings.Valid()) throw new InvalidDataException();
            return settings;
        }
        public void SavePreferences(Preferences settings)
        {
            if (!settings.Valid()) throw new ArgumentOutOfRangeException();
            Save(Config, settings);
        }
        public static string CacheKey(string provider, string target, string original)
        {
            using (var sha = SHA256.Create())
            {
                byte[] data = Encoding.UTF8.GetBytes("v1\0" + provider + "\0" + target + "\0" + original);
                return BitConverter.ToString(sha.ComputeHash(data)).Replace("-", "");
            }
        }
        private sealed class Cached
        {
            public string Fingerprint, Value;
            public DateTime Created;
        }
        private string CacheFile(string id)
        {
            if (!Regex.IsMatch(id, @"\A[0-9A-F]{64}\z")) throw new ArgumentException();
            return Path.Combine(CacheDir, id + ".dtc");
        }
        public string Lookup(string id, int maxDays)
        {
            var path = CacheFile(id);
            if (!File.Exists(path)) return null;
            try
            {
                var entry = Read<Cached>(path);
                if (entry == null || entry.Fingerprint != id || string.IsNullOrWhiteSpace(entry.Value) ||
                    (maxDays > 0 && entry.Created < DateTime.UtcNow.AddDays(-maxDays))) return null;
                return entry.Value;
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
            catch (CryptographicException) { return null; }
            catch (Newtonsoft.Json.JsonException) { return null; }
        }
        public void Remember(string id, string text)
        {
            if (string.IsNullOrWhiteSpace(text)) throw new InvalidDataException();
            Save(CacheFile(id), new Cached { Fingerprint = id, Created = DateTime.UtcNow, Value = text });
        }
        private IEnumerable<FileInfo> CacheFiles()
        {
            if (!Directory.Exists(CacheDir)) yield break;
            var folderInfo = new DirectoryInfo(CacheDir);
            if ((folderInfo.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException();
            foreach (var info in folderInfo.EnumerateFiles("*.dtc", SearchOption.TopDirectoryOnly))
                if (Regex.IsMatch(info.Name, @"\A[0-9A-F]{64}\.dtc\z") && (info.Attributes & FileAttributes.ReparsePoint) == 0) yield return info;
        }
        public string Statistics()
        {
            long bytes = 0; int count = 0;
            foreach (var info in CacheFiles()) { bytes += info.Length; count++; }
            return count.ToString("N0") + " 条   ·   " + (bytes < 1048576 ? (bytes / 1024.0).ToString("0.#") + " KB" : (bytes / 1048576.0).ToString("0.##") + " MB");
        }
        public void ClearCache() { foreach (var info in CacheFiles()) info.Delete(); }
    }

    // One job per exact original. No game identity or API credential belongs in the cache key.
    internal sealed class PreviewJob
    {
        public List<Entry> Rows;
        public string Id, CachedText;
        public bool SaveFailed;
        public string Original { get { return Rows[0].Original; } }
        public static List<PreviewJob> Prepare(List<Entry> plan, Storage store, Preferences options, string service, string language, bool force, CancellationToken token)
        {
            var jobs = new List<PreviewJob>();
            foreach (var group in plan.GroupBy(r => r.Original, StringComparer.Ordinal))
            {
                token.ThrowIfCancellationRequested();
                string id = Storage.CacheKey(service, language, group.Key);
                jobs.Add(new PreviewJob { Rows = group.ToList(), Id = id,
                    CachedText = options.Cache && !force ? store.Lookup(id, options.Days) : null });
            }
            return jobs;
        }
        public async Task<string> Translate(ITranslator engine, Storage store, Preferences options, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (CachedText != null) return CachedText;
            var doc = new Description(Original, engine.Limit);
            var value = await doc.Translate(engine, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(value)) throw new TranslationError("没有可用译文。", false);
            if (options.Cache && doc.Characters > 0)
            {
                try { store.Remember(Id, value); }
                catch { SaveFailed = true; }
            }
            return value;
        }
    }
}
