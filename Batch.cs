using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;

namespace DescriptionTranslator
{
    internal sealed class Entry : INotifyPropertyChanged
    {
        public Guid Id { get; private set; }
        public string Name { get; private set; }
        public string Source { get; private set; }
        public string Original { get; private set; }
        public string Preview { get; private set; }
        public bool FromCache { get; private set; }
        public string Error { get; private set; }
        public bool Done { get; private set; }
        public bool Conflict { get; private set; }
        public bool Empty { get { return string.IsNullOrWhiteSpace(Original); } }
        public bool Enabled { get { return !Empty && !Done && !Conflict; } }
        public bool Ready { get { return Enabled && Preview != null && Original != Preview; } }
        public bool Pending { get { return Enabled && Preview == null; } }
        public string Hint { get { return Name + "\n" + Source + "\n" + Id + (Error == null ? "" : "\n" + Error); } }
        public string Label { get { return Done ? "已应用" : Conflict ? "有冲突" : Empty ? "无简介" : Error != null ? "失败" : Ready ? "可应用" : Preview != null ? "无变化" : "待翻译"; } }
        public string Ink { get { return Done || Ready ? "#5CDFBE" : Error != null ? "#FFAB83" : "#9CABBF"; } }
        private bool selected;
        public bool Selected
        {
            get { return selected; }
            set { bool next = Enabled && value; if (next != selected) { selected = next; Changed("Selected"); } }
        }
        private bool? chinese;
        public bool LikelyChinese
        {
            get
            {
                if (!chinese.HasValue)
                {
                    var text = Regex.Replace(Original, "<[^>]*>", "");
                    int han = text.Count(c => c >= '\u3400' && c <= '\u9fff');
                    chinese = han > 0 && han * 2 >= text.Count(char.IsLetter) && !Regex.IsMatch(text, "[ぁ-ヿ가-힣]");
                }
                return chinese.Value;
            }
        }
        public Entry(Guid id, string name, string text, string source)
        {
            Id = id;
            Name = string.IsNullOrWhiteSpace(name) ? "（未命名游戏）" : name;
            Original = text ?? "";
            Source = source == null ? "" : source.Trim();
        }
        public void SetResult(string text, bool fromCache = false)
        {
            FromCache = fromCache;
            Preview = text;
            Error = null;
            Changed("");
        }
        public void Fail(string error, bool conflict)
        {
            Error = error;
            Conflict = conflict;
            if (conflict) Selected = false;
            Changed("");
        }
        public void Finish()
        {
            Done = true;
            Error = null;
            Selected = false;
            Changed("");
        }
        public event PropertyChangedEventHandler PropertyChanged;
        private void Changed(string name)
        {
            var handler = PropertyChanged;
            if (handler != null) handler(this, new PropertyChangedEventArgs(name));
        }
    }

    internal sealed class Secret
    {
        public string Key = "";
        public string Region = "";
    }

    internal sealed class Change
    {
        public Guid Id;
        public string Name, Before, After;
    }

    internal sealed partial class Storage
    {
        private readonly string folder;
        public string Backups { get { return Path.Combine(folder, "Backups"); } }
        public Storage(string folder) { this.folder = folder; }
        private string Credential(string service)
        {
            switch (service)
            {
                case "google-v2": return Path.Combine(folder, "google.key");
                case "azure-v3": return Path.Combine(folder, "azure.key");
                case "deepseek": return Path.Combine(folder, "deepseek.key");
                default: throw new ArgumentException("Unknown credential type.");
            }
        }
        public Secret LoadKey(string service)
        {
            var path = Credential(service);
            return File.Exists(path) ? Read<Secret>(path) : null;
        }
        public void SaveKey(string service, Secret value)
        {
            string path = Credential(service);
            if (value == null) { if (File.Exists(path)) File.Delete(path); }
            else Save(path, value);
        }
        private static readonly byte[] Salt = Encoding.UTF8.GetBytes("DescriptionTranslator.f58f8877.v1");
        private static void Save(string path, object value)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            var json = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(value));
            var bytes = ProtectedData.Protect(json, Salt, DataProtectionScope.CurrentUser);
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    file.Write(bytes, 0, bytes.Length);
                    file.Flush(true);
                }
                if (File.Exists(path)) File.Replace(temp, path, null); else File.Move(temp, path);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
        private static T Read<T>(string path)
        {
            var json = ProtectedData.Unprotect(File.ReadAllBytes(path), Salt, DataProtectionScope.CurrentUser);
            return JsonConvert.DeserializeObject<T>(Encoding.UTF8.GetString(json));
        }
        public string SaveBackup(IEnumerable<Entry> rows)
        {
            string path = Path.Combine(Backups, DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss-fff") + "_" + Guid.NewGuid().ToString("N").Substring(0, 6) + ".pdt");
            Save(path, rows.Select(r => new Change { Id = r.Id, Name = r.Name, Before = r.Original, After = r.Preview }).ToList());
            return path;
        }
        public List<Entry> RestoreRows(string path, ILibrary library)
        {
            var changes = Read<List<Change>>(path);
            if (changes == null || changes.Count == 0 || changes.Any(c => c == null || c.Id == Guid.Empty ||
                string.IsNullOrWhiteSpace(c.Before) || string.IsNullOrWhiteSpace(c.After))) throw new InvalidDataException();
            return changes.Select(c => {
                var row = new Entry(c.Id, c.Name, c.After, "备份  ·  " + Path.GetFileNameWithoutExtension(path));
                row.SetResult(c.Before);
                if (library.Read(c.Id) != c.After) row.Fail("当前简介与备份中的写入值不一致，或游戏已删除。已禁止覆盖。", true);
                return row;
            }).ToList();
        }
    }

    internal sealed class Batch
    {
        public int Written, Conflicts, Failed;
        public string Backup;
        public static Batch Apply(ILibrary library, Storage storage, IEnumerable<Entry> selection)
        {
            var result = new Batch();
            var rows = new List<Entry>();
            foreach (var row in selection.Where(r => r.Selected && r.Ready))
            {
                if (library.Read(row.Id) == row.Original) rows.Add(row);
                else result.Skip(row);
            }
            if (rows.Count == 0) return result;
            // No write until the entire recovery file is durable. Check again at each write.
            result.Backup = storage.SaveBackup(rows);
            using (library.Buffer())
            {
                foreach (var row in rows)
                {
                    try
                    {
                        if (library.Replace(row.Id, row.Original, row.Preview))
                        {
                            row.Finish();
                            result.Written++;
                        }
                        else result.Skip(row);
                    }
                    catch
                    {
                        row.Fail("Playnite 写入失败。请核对当前简介，必要时从备份恢复。", true);
                        result.Failed++;
                    }
                }
            }
            return result;
        }
        private void Skip(Entry row)
        {
            row.Fail("游戏已被删除或简介自预览后有改动，为避免覆盖已跳过。请重新打开窗口。", true);
            Conflicts++;
        }
    }
}
