using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace DescriptionTranslator
{
    internal sealed class TranslatorWindow
    {
        internal readonly Window View;
        private readonly ILibrary library;
        private readonly Storage storage;
        private readonly bool restore;
        private readonly ListBox games;
        private readonly ComboBox provider, target, filter, dsModel, dsStyle;
        private readonly TextBox dsCustom;
        private readonly CheckBox all, remember, raw;
        private readonly TextBox search, region;
        private readonly PasswordBox key;
        private readonly Button preview, apply;
        private readonly ProgressBar progress;
        private List<Entry> rows, visible;
        private bool massChange, loadingKey, hasWritten, customPreview;
        private CancellationTokenSource active;
        private int index = -1;
        private readonly Secret[] secrets = new Secret[5];
        private readonly bool[] persist = new bool[5];
        private readonly string[] services = { "谷歌翻译 · 免密钥", "微软翻译 · 免密钥", "谷歌翻译 · 官方", "微软翻译 · 官方", "DeepSeek · 官方" };
        private readonly string[] serviceIds = { "google-web", "bing-web", "google-v2", "azure-v3", "deepseek" };
        private bool IsDeepSeek { get { return index == 4; } }
        private bool Cloud { get { return index == 2 || index == 3 || IsDeepSeek; } }
        private DeepSeekProfile CurrentProfile()
        {
            return new DeepSeekProfile(dsModel.SelectedIndex, dsStyle.SelectedIndex, dsCustom.Text, Language);
        }
        private bool Force { get { return Find<CheckBox>("Force").IsChecked == true; } }
        private Preferences options;
        private readonly string[] filters = { "全部游戏", "已勾选", "疑似非中文", "待翻译", "可应用", "失败或冲突", "无简介", "已应用" };
        private readonly DispatcherTimer debounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(160) };
        private T Find<T>(string name) where T : class { return (T)View.FindName(name); }
        private void Text(string name, string value)
        {
            var block = Find<TextBlock>(name);
            block.Text = value;
            block.ToolTip = value;
        }
        private void Display(string name, bool show) { Find<UIElement>(name).Visibility = show ? Visibility.Visible : Visibility.Collapsed; }
        private void Info(string message) { MessageBox.Show(View, message, View.Title, MessageBoxButton.OK, MessageBoxImage.Information); }
        private bool Ask(string message)
        {
            return MessageBox.Show(View, message, View.Title, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;
        }
        private Language Language { get { return (Language)target.SelectedItem; } }

        public TranslatorWindow(ILibrary library, Storage storage, HashSet<Guid> ids, List<Entry> recovery)
        {
            this.library = library;
            this.storage = storage;
            restore = recovery != null;
            using (var stream = typeof(TranslatorWindow).Assembly.GetManifestResourceStream("DescriptionTranslator.Window.xaml"))
                View = (Window)XamlReader.Load(stream);
            var area = SystemParameters.WorkArea;
            View.MinWidth = Math.Min(View.MinWidth, area.Width);
            View.MinHeight = Math.Min(View.MinHeight, area.Height);
            View.Width = Math.Min(View.Width, area.Width);
            View.Height = Math.Min(View.Height, area.Height);
            games = Find<ListBox>("Games");
            provider = Find<ComboBox>("Provider");
            target = Find<ComboBox>("Target");
            filter = Find<ComboBox>("Filter");
            all = Find<CheckBox>("All");
            remember = Find<CheckBox>("Remember");
            raw = Find<CheckBox>("Raw");
            search = Find<TextBox>("Search");
            region = Find<TextBox>("Region");
            key = Find<PasswordBox>("Key");
            preview = Find<Button>("Preview");
            apply = Find<Button>("Apply");
            progress = Find<ProgressBar>("Progress");
            dsModel = Find<ComboBox>("DsModel");
            dsStyle = Find<ComboBox>("DsStyle");
            dsCustom = Find<TextBox>("DsCustom");
            dsModel.ItemsSource = DeepSeekProfile.ModelNames;
            dsModel.SelectedIndex = 0;
            dsStyle.ItemsSource = DeepSeekProfile.Styles;
            dsStyle.SelectedIndex = 0;
            provider.ItemsSource = services;
            provider.SelectedIndex = 0;
            target.ItemsSource = Language.All;
            target.SelectedIndex = 0;
            filter.ItemsSource = restore ? new[] { filters[0], filters[1], filters[4], filters[5], filters[7] } : filters;
            filter.SelectedIndex = 0;
            if (restore)
            {
                View.Title = "从备份恢复简介";
                Text("Heading", View.Title);
                Text("BeforeLabel", "备份中的写入值");
                Text("AfterLabel", "将恢复为");
                Display("Options", false);
                Display("Settings", false);
                Display("Force", false);
                Display("History", false);
                Display("Preview", false);
            }
            bool configError = false;
            try { options = storage.LoadPreferences(); }
            catch { options = new Preferences { Cache = false }; configError = true; }
            Find<ComboBox>("Lifetime").ItemsSource = new[] { "永久", "7 天", "30 天", "90 天", "365 天" };
            Find<Button>("Settings").Click += delegate { EditSettings(options); };
            Find<Button>("Defaults").Click += delegate { EditSettings(new Preferences()); };
            Find<Button>("SaveSettings").Click += delegate { SaveSettings(); };
            Find<Button>("CancelSettings").Click += delegate { HideSettings(); };
            Find<Button>("ClearCache").Click += delegate {
                if (!Ask("确定立即清空所有翻译服务的本地缓存？此操作无法撤销。现有预览、密钥、原文备份和游戏库不会受到影响。")) return;
                try { storage.ClearCache(); } catch { Info("部分缓存未能清除，请检查目录权限或文件占用。"); }
                CacheStatistics();
            };
            Find<Button>("Folder").Click += delegate {
                try { Directory.CreateDirectory(storage.CacheDir); System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(storage.CacheDir) { UseShellExecute = true }); }
                catch { Info("无法打开缓存目录：\n" + storage.CacheDir); }
            };
            Find<CheckBox>("Force").Click += delegate { Counts(); };
            SetRows(recovery ?? library.Scan().ToList(), ids);
            SwitchProvider();
            search.TextChanged += delegate { Display("SearchHint", search.Text.Length == 0); debounce.Stop(); debounce.Start(); };
            debounce.Tick += delegate { Refresh(); };
            filter.SelectionChanged += delegate { Refresh(); };
            games.SelectionChanged += delegate { Details(); };
            raw.Click += delegate { Details(); };
            all.Click += delegate { Select(visible, visible.Any(r => r.Enabled && !r.Selected)); };
            Find<Button>("Clear").Click += delegate { Select(rows, false); };
            provider.SelectionChanged += delegate { SwitchProvider(); ResetPreviews(); };
            target.SelectionChanged += delegate { ResetPreviews(); };
            dsModel.SelectionChanged += delegate { if (IsDeepSeek) ResetPreviews(); };
            dsStyle.SelectionChanged += delegate {
                Display("DsCustomPanel", IsDeepSeek && dsStyle.SelectedIndex == 3);
                if (IsDeepSeek) ResetPreviews();
            };
            dsCustom.TextChanged += delegate { if (customPreview) ResetPreviews(); };
            Find<Button>("DsBalance").Click += async delegate { await CheckBalance(); };
            remember.Unchecked += delegate {
                if (loadingKey || !Cloud) return;
                try { storage.SaveKey(serviceIds[index], null); persist[index] = false; }
                catch { Info("无法删除密钥文件，请检查插件数据目录的写入权限。\n" + Path.GetDirectoryName(storage.Backups)); }
            };
            Find<Button>("Help").Click += delegate { Info(
                "谷歌免密钥：使用非官方网页接口，受网络、限流和接口变更影响。请求通过 HTTPS 发送，正文位于查询参数中。\n\n" +
                "微软免密钥：使用 Bing 翻译网页表单，可能遇到限流或网页验证。不要求 Azure 密钥，不会自动切换服务。\n\n" +
                "默认将成功译文加密存到本地。可以在“缓存与频率”调整保存时间、请求间隔和批间休息。缓存命中不联网；勾选“强制重译”可忽略旧结果。\n\n" +
                "谷歌官方：启用 Google Cloud Translation API（Basic v2），填写 API 密钥。\n\n" +
                "微软官方：填写 Azure Translator 资源密钥。多服务或区域资源还需填写区域代码（如 eastasia），全球单服务资源可留空。\n\n" +
                "DeepSeek 官方：使用开放平台 API 密钥；默认 Flash、游戏本地化、非思考模式。验证密钥只查询余额。发送简介和自定义翻译要求后按 Token 计费。模型或风格更改后分别缓存。\n\n" +
                "只有确认生成预览才会向所选服务发送简介文本。官方服务可能计费。勾选“记住密钥”后，确认联网翻译或成功查询 DeepSeek 余额时会用 Windows 当前账户加密保存。切换服务或语言会清空尚未应用的预览。\n\n" +
                "应用时先自动备份，可用“从备份恢复”选择批次。备份保留在：\n" + storage.Backups); };
            Find<Button>("History").Click += delegate { try { Recover(); } catch { Info("无法访问备份目录。\n" + storage.Backups); } };
            Find<Button>("Close").Click += delegate { View.Close(); };
            preview.Click += async delegate {
                if (active != null) { Cancel(); return; }
                try { await Generate(); }
                catch { Info("生成预览时发生错误，请检查服务配置后重试。未写入游戏库。"); }
            };
            apply.Click += delegate { Write(); };
            View.Closing += (s, e) => { if (active != null) { e.Cancel = true; Cancel(); } };
            View.Closed += delegate { debounce.Stop(); key.Clear(); Array.Clear(secrets, 0, secrets.Length); };
            Refresh();
            Text("Status", restore ? "只允许恢复当前简介与备份写入值一致的游戏。" : configError ? "无法读取设置。本次已停用缓存，请打开“缓存与频率”重新保存。" : "勾选游戏后生成预览。只有确认应用才会修改游戏库。");
        }

        private void ServiceInfo()
        {
            string description = "缓存" + (options.Cache ? "已启用" : "已关闭") + "  ·  间隔 " + options.Interval + " 毫秒" +
                (options.BatchSize == 0 ? "  ·  不分批" : "  ·  每 " + options.BatchSize + " 篇休息 " + options.Pause + " 秒");
            Text("FreeInfo", (index == 1 ? "微软 Bing" : "谷歌") + "网页翻译，无需密钥。非官方接入，可能限流。\n" + description);
            Find<Button>("Settings").ToolTip = description;
        }

        private void CacheStatistics()
        {
            try { Text("Statistics", storage.Statistics()); }
            catch { Text("Statistics", "无法读取缓存目录"); }
        }

        private void EditSettings(Preferences value)
        {
            Find<CheckBox>("KeepCache").IsChecked = value.Cache;
            Find<ComboBox>("Lifetime").SelectedIndex = Array.IndexOf(Preferences.Lifetimes, value.Days);
            Find<TextBox>("Interval").Text = value.Interval.ToString();
            Find<TextBox>("BatchSize").Text = value.BatchSize.ToString();
            Find<TextBox>("Pause").Text = value.Pause.ToString();
            Find<Grid>("Main").IsEnabled = false;
            Display("PreferencesPanel", true);
            CacheStatistics();
            Find<CheckBox>("KeepCache").Focus();
        }

        private void HideSettings()
        {
            Display("PreferencesPanel", false);
            Find<Grid>("Main").IsEnabled = true;
            Find<Button>("Settings").Focus();
        }

        private void SaveSettings()
        {
            int life = Find<ComboBox>("Lifetime").SelectedIndex;
            var value = new Preferences { Cache = Find<CheckBox>("KeepCache").IsChecked == true };
            if (life < 0 || !int.TryParse(Find<TextBox>("Interval").Text, out value.Interval) ||
                !int.TryParse(Find<TextBox>("BatchSize").Text, out value.BatchSize) ||
                !int.TryParse(Find<TextBox>("Pause").Text, out value.Pause) || !value.Valid())
            {
                Info("请按标注范围填写整数。间隔 500–60000 毫秒，每批 0–10000 篇，休息 1–3600 秒。");
                return;
            }
            value.Days = Preferences.Lifetimes[life];
            try { storage.SavePreferences(value); }
            catch { Info("无法保存设置，请检查插件数据目录的权限。"); return; }
            options = value;
            HideSettings();
            ServiceInfo();
            Text("Status", "缓存与频率设置已保存。" + (options.Cache ? "" : "已停用缓存读写，磁盘上已有缓存未删除。"));
        }

        public void Show(Window owner)
        {
            if (owner != null) View.Owner = owner;
            else View.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            View.ShowDialog();
        }

        private void SetRows(List<Entry> items, HashSet<Guid> ids)
        {
            rows = items.OrderByDescending(x => ids != null && ids.Contains(x.Id)).ThenBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
            foreach (var r in rows)
            {
                r.Selected = ids != null && ids.Contains(r.Id);
                r.PropertyChanged += (s, e) => {
                    if (massChange || e.PropertyName != "Selected") return;
                    var clicked = (Entry)s;
                    if (clicked.Selected && visible.Contains(clicked)) games.SelectedItem = clicked;
                    if (filter.SelectedIndex == 1) View.Dispatcher.BeginInvoke(new Action(Refresh), DispatcherPriority.Background);
                    else Counts();
                };
            }
            Text("Summary", restore ? (rows.Count + " 款游戏  /  " + rows.Count(r => r.Conflict) + " 个冲突") :
                ("游戏库 " + rows.Count + " 款  /  有简介 " + rows.Count(r => !r.Empty) + " 款"));
        }

        private void SwitchProvider()
        {
            if (Cloud)
            {
                secrets[index] = new Secret { Key = key.Password, Region = region.Text };
                persist[index] = remember.IsChecked == true;
            }
            index = provider.SelectedIndex;
            Display("Cloud", Cloud);
            Display("FreeInfo", !Cloud);
            Display("Azure", index == 3);
            Display("DeepSeekOptions", IsDeepSeek);
            Display("DsCustomPanel", IsDeepSeek && dsStyle.SelectedIndex == 3);
            ServiceInfo();
            loadingKey = true;
            try
            {
                if (Cloud && secrets[index] == null)
                {
                    try { secrets[index] = storage.LoadKey(serviceIds[index]); persist[index] = secrets[index] != null; }
                    catch { Text("Status", "已保存密钥无法解密，请重新输入。"); }
                }
                var current = secrets[index] ?? new Secret();
                key.Password = current.Key;
                region.Text = current.Region;
                remember.IsChecked = persist[index];
            }
            finally { loadingKey = false; }
        }

        private void ResetPreviews()
        {
            customPreview = false;
            foreach (var r in rows.Where(r => r.Enabled && (r.Preview != null || r.Error != null))) r.SetResult(null);
            Refresh();
            Text("Status", "当前服务：" + services[index] + (IsDeepSeek ? " · " + CurrentProfile().Summary : "") + "  →  " + Language.Name + "。请重新生成预览。");
        }

        private bool Matches(Entry r)
        {
            var query = search.Text.Trim();
            if (query.Length > 0 && r.Name.IndexOf(query, StringComparison.CurrentCultureIgnoreCase) < 0 && r.Source.IndexOf(query, StringComparison.CurrentCultureIgnoreCase) < 0) return false;
            var f = filter.SelectedItem as string;
            if (f == filters[1]) return r.Selected;
            if (f == filters[2]) return r.Enabled && !r.LikelyChinese;
            if (f == filters[3]) return r.Pending;
            if (f == filters[4]) return r.Ready;
            if (f == filters[5]) return r.Error != null;
            if (f == filters[6]) return r.Empty;
            if (f == filters[7]) return r.Done;
            return true;
        }

        private void Refresh()
        {
            debounce.Stop();
            var old = games.SelectedItem as Entry;
            visible = rows.Where(Matches).ToList();
            games.ItemsSource = visible;
            games.SelectedItem = old != null && visible.Contains(old) ? old : visible.FirstOrDefault();
            Display("NoGames", visible.Count == 0);
            Counts();
            Details();
        }

        private void Select(IEnumerable<Entry> entries, bool value)
        {
            massChange = true;
            try { foreach (var r in entries) r.Selected = value; }
            finally { massChange = false; }
            if (filter.SelectedIndex == 1) Refresh(); else Counts();
        }

        private void Counts()
        {
            int count = visible.Count(r => r.Enabled), selected = visible.Count(r => r.Selected);
            int total = rows.Count(r => r.Selected), ready = rows.Count(r => r.Selected && r.Ready);
            int pending = Force ? total : rows.Count(r => r.Selected && r.Pending);
            all.IsEnabled = count > 0;
            all.IsChecked = selected == 0 ? false : selected == count ? true : (bool?)null;
            Text("Count", "  " + visible.Count + " 款");
            Text("Selection", "已勾选 " + total + " 款" + (total > selected ? "（筛选外 " + (total - selected) + "）" : "") + "   ·   可应用 " + ready + " 款");
            if (active == null)
            {
                preview.Content = pending == 0 ? "生成预览" : (Force ? "重新翻译 (" : "生成预览 (") + pending + ")";
                preview.IsEnabled = pending > 0 && !restore;
                apply.Content = (restore ? "确认恢复" : "确认应用") + " (" + ready + ")";
                apply.IsEnabled = ready > 0;
            }
        }

        private string DisplayText(string source)
        {
            if (raw.IsChecked == true || !source.Contains("<")) return source;
            try { var text = new Description(source, 4500).Readable; return text.Length == 0 ? source : text; }
            catch { return source; }
        }

        private void Details()
        {
            var row = games.SelectedItem as Entry;
            Text("Title", row == null ? "请选择游戏" : row.Name);
            string meta = row == null ? "" : string.Join("   ·   ", new[] { row.Source, row.Original.Length + " 字符", row.Label, row.FromCache ? "本地缓存" : null, row.Error }.Where(s => !string.IsNullOrWhiteSpace(s)));
            Text("Meta", meta);
            var before = Find<TextBox>("Before");
            var after = Find<TextBox>("After");
            before.Text = row == null ? "" : row.Empty ? "此游戏暂无简介。" : DisplayText(row.Original);
            after.Text = row == null || row.Empty ? "" : row.Preview != null ? DisplayText(row.Preview) : row.Error ?? "勾选游戏并点击“生成预览”，即可在这里对照译文。";
            after.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(row != null && row.Preview != null ? "#E6EDF6" : row != null && row.Error != null ? "#FFAB83" : "#9CABBF"));
            if (!restore) Text("AfterLabel", row != null && row.Done ? "已应用的译文" : "译文预览  ·  " + Language.Name);
            before.ScrollToHome(); after.ScrollToHome();
        }

        private void Cancel()
        {
            active.Cancel();
            preview.IsEnabled = false;
            Text("Status", "正在取消，已完成的预览会保留…");
        }

        private void Busy(bool busy)
        {
            foreach (string name in new[] { "Options", "History", "Picker", "Close", "Force", "Settings" }) Find<UIElement>(name).IsEnabled = !busy;
            Display("Progress", busy);
            apply.IsEnabled = false;
            if (busy) { preview.Content = "取消翻译"; preview.IsEnabled = true; }
        }

        private async Task CheckBalance()
        {
            if (!IsDeepSeek || active != null) return;
            var secret = new Secret { Key = key.Password.Trim() };
            if (!DeepSeek.KeyIsValid(secret.Key)) { Info("请先填写 DeepSeek 官方 API 密钥，不含 Bearer 前缀。"); return; }
            active = new CancellationTokenSource();
            Busy(true);
            preview.Content = "取消查询";
            progress.IsIndeterminate = true;
            Text("Status", "正在查询 DeepSeek 账户余额，不发送游戏简介…");
            string result;
            try
            {
                var api = (DeepSeek)CreateEngine(secret, Language.Google);
                result = await api.Balance(active.Token);
                if (remember.IsChecked == true)
                {
                    try { storage.SaveKey(serviceIds[index], secret); }
                    catch { result += "\n\n已连接，但无法保存密钥。请检查数据目录的权限。"; }
                }
            }
            catch (OperationCanceledException) { result = null; }
            catch (TranslationError ex) { result = ex.Message; }
            catch { result = "余额查询未完成。请检查密钥和网络后重试。"; }
            finally
            {
                active.Dispose(); active = null;
                progress.IsIndeterminate = false;
                Busy(false); Counts();
            }
            Text("Status", result == null ? "已取消余额查询。" : "余额查询结束，未提交游戏简介。");
            if (result != null) Info(result);
        }

        private OnlineTranslator CreateEngine(Secret secret, string language)
        {
            OnlineTranslator engine;
            switch (index)
            {
                case 0: engine = new GoogleWeb(language); break;
                case 1: engine = new MicrosoftWeb(language); break;
                case 2: engine = new GoogleCloud(language, secret.Key); break;
                case 3: engine = new MicrosoftCloud(language, secret.Key, secret.Region); break;
                case 4: engine = new DeepSeek(language, secret.Key, CurrentProfile()); break;
                default: throw new InvalidOperationException();
            }
            engine.Gate = RequestGate.For(serviceIds[index]);
            engine.Interval = options.Interval;
            return engine;
        }

        private async Task Generate()
        {
            Refresh();
            bool force = Force;
            var plan = rows.Where(r => r.Selected && (force || r.Pending)).ToList();
            if (plan.Count == 0) return;
            var language = index == 1 || index == 3 ? Language.Microsoft : Language.Google;
            var profile = IsDeepSeek ? CurrentProfile() : null;
            if (IsDeepSeek && dsStyle.SelectedIndex == 3 && string.IsNullOrWhiteSpace(dsCustom.Text))
            {
                Info("请输入自定义翻译要求，或改选其他翻译风格。");
                dsCustom.Focus(); return;
            }
            customPreview = IsDeepSeek && dsStyle.SelectedIndex == 3;
            string service = profile == null ? serviceIds[index] : profile.CacheId;
            var secret = new Secret { Key = key.Password.Trim(), Region = region.Text.Trim() };
            active = new CancellationTokenSource();
            var token = active.Token;
            Busy(true);
            progress.Maximum = plan.Count; progress.Value = 0;
            int ok = 0, failed = 0, same = 0, hits = 0, processed = 0, unsaved = 0;
            string reason = null;
            OnlineTranslator engine = null;
            try
            {
                Text("Status", "正在检查本地缓存和重复简介…");
                var jobs = await Task.Run(() => PreviewJob.Prepare(plan, storage, options, service, language, force, token), token);
                token.ThrowIfCancellationRequested();
                foreach (var job in jobs.Where(j => j.CachedText != null))
                {
                    foreach (var row in job.Rows) row.SetResult(job.CachedText, true);
                    hits += job.Rows.Count;
                }
                progress.Value = hits;
                var remote = jobs.Where(j => j.CachedText == null).ToList();
                if (remote.Count > 0)
                {
                    if (IsDeepSeek && !DeepSeek.KeyIsValid(secret.Key))
                    {
                        Info("已从缓存加载 " + hits + " 款。剩余游戏需要 DeepSeek 官方 API 密钥，请勿包含 Bearer 前缀。尚未发送请求。");
                        reason = "缺少有效密钥，未联网。";
                    }
                    else if (Cloud && string.IsNullOrWhiteSpace(secret.Key))
                    {
                        Info("已从缓存加载 " + hits + " 款。剩余游戏需要所选官方服务的 API 密钥，尚未发送请求。");
                        reason = "缺少密钥，未联网。";
                    }
                    else
                    {
                        string estimate = "";
                        if (profile != null)
                        {
                            Text("Status", "正在本地估算 DeepSeek 用量…");
                            estimate = await Task.Run(() => profile.Estimate(remote, token), token);
                            token.ThrowIfCancellationRequested();
                            if (dsStyle.SelectedIndex == 3) estimate += "自定义翻译要求也会随请求发送。\n";
                        }
                        int hidden = remote.SelectMany(j => j.Rows).Except(visible).Count();
                        string prompt = "本地缓存命中 " + hits + " 款。将向「" + services[index] + "」发送 " + (plan.Count - hits) + " 款游戏的简介" +
                            (hidden > 0 ? "（含筛选外 " + hidden + " 款）" : "") + "，翻译为" + Language.Name + "。\n\n" +
                            "去重后 " + remote.Count + " 篇，原文约 " + remote.Sum(j => (long)j.Original.Length).ToString("N0") + " 字符（含标记，非计费依据）。" +
                            (Cloud ? "会消耗 API 额度，可能计费。" : "网页接口可能限流。") + "\n" +
                            estimate + (force ? "已选择强制重译，会替换勾选项的旧预览。\n" : "") +
                            (options.Cache ? "成功译文将加密存入本地缓存。" : "已停用本地缓存。") + "\n\n本次只生成预览，不修改游戏库。继续联网翻译吗？";
                        if (!Ask(prompt)) reason = "已取消联网。";
                        else if (Cloud && remember.IsChecked == true)
                        {
                            try { storage.SaveKey(serviceIds[index], secret); }
                            catch { reason = "密钥保存失败，未联网。"; Info("无法加密保存密钥，请检查权限或取消“记住密钥”。"); }
                        }
                    }
                    if (reason == null)
                    {
                        engine = CreateEngine(secret, language);
                        if (force) foreach (var row in plan) row.SetResult(null);
                        Find<CheckBox>("Force").IsChecked = false;
                        int completed = 0;
                        foreach (var job in remote)
                        {
                            token.ThrowIfCancellationRequested();
                            if (options.RestBefore(completed))
                            {
                                for (int seconds = options.Pause; seconds > 0; seconds--)
                                {
                                    Text("Status", "已处理 " + completed + " / " + remote.Count + " 篇，批间休息还剩 " + seconds + " 秒。可随时取消。");
                                    await Task.Delay(1000, token);
                                }
                            }
                            var row = job.Rows[0];
                            Text("Status", "翻译 " + (completed + 1) + " / " + remote.Count + " 篇   ·   缓存命中 " + hits + " 款   ·   " + row.Name);
                            if (visible.Contains(row)) { games.SelectedItem = row; games.ScrollIntoView(row); }
                            try
                            {
                                var result = await Task.Run(() => job.Translate(engine, storage, options, token), token);
                                foreach (var item in job.Rows) item.SetResult(result);
                                if (row.Ready) ok += job.Rows.Count; else same += job.Rows.Count;
                                if (job.SaveFailed) unsaved++;
                            }
                            catch (OperationCanceledException) { throw; }
                            catch (TranslationError ex)
                            {
                                failed += job.Rows.Count;
                                foreach (var item in job.Rows) item.Fail(ex.Message, false);
                                if (ex.Stop) reason = ex.Message;
                            }
                            catch
                            {
                                failed += job.Rows.Count;
                                foreach (var item in job.Rows) item.Fail("无法解析简介或服务响应。请核对原文或切换服务。", false);
                                if (IsDeepSeek) reason = "DeepSeek 返回异常，已停止以免重复计费。";
                                else if (failed >= 3 && ok == 0) reason = "多次解析失败，已停止。";
                            }
                            completed++;
                            processed += job.Rows.Count;
                            progress.Value = hits + processed;
                            if (games.SelectedItem == row) Details();
                            if (reason != null) break;
                        }
                    }
                }
            }
            catch (OperationCanceledException) { reason = "已取消。"; }
            finally
            {
                var session = engine as IDisposable;
                if (session != null) session.Dispose();
                active.Dispose(); active = null;
                Busy(false);
                Refresh();
                if (plan.Any(r => r.Ready) && !visible.Any(r => r.Ready && r.Selected))
                {
                    search.Clear();
                    filter.SelectedIndex = 1;
                    Refresh();
                }
                var first = visible.FirstOrDefault(r => r.Selected && r.Ready) ?? visible.FirstOrDefault(r => r.Selected && r.Error != null);
                if (first != null) { games.SelectedItem = first; games.ScrollIntoView(first); }
            }
            var ds = engine as DeepSeek;
            string usage = ds == null || ds.UsageReports == 0 ? "" : " 已报告 Token：输入 " + ds.InputTokens.ToString("N0") + " / 输出 " + ds.OutputTokens.ToString("N0") + "。";
            Text("Status", (reason ?? (hits == plan.Count ? "全部来自本地，未联网。" : "预览完成。")) + " 缓存 " + hits + "，新译文 " + ok + "，无变化 " + same + "，失败 " + failed + "。尚未写入。" + usage);
            if (unsaved > 0) Info(unsaved + " 篇译文未能保存到缓存，仍可预览和应用。请检查插件数据目录。\n" + storage.CacheDir);
        }

        private void Write()
        {
            if (active != null) return;
            Refresh();
            var plan = rows.Where(r => r.Selected && r.Ready).ToList();
            if (plan.Count == 0) return;
            int outside = plan.Count - visible.Count(r => r.Selected && r.Ready);
            string action = restore ? "恢复" : "应用";
            if (!Ask("确认" + action + "已勾选的 " + plan.Count + " 款游戏的简介？" +
                (outside > 0 ? "\n注意：其中有 " + outside + " 款不在当前筛选结果中。" : "") +
                "\n\n只更新简介。失败、无变化、未生成预览或已有外部修改的游戏将跳过。写入前会先保存本地备份。")) return;
            massChange = true;
            try
            {
                var result = Batch.Apply(library, storage, plan);
                hasWritten |= result.Written > 0;
                string report = "已" + action + " " + result.Written + " 款，冲突跳过 " + result.Conflicts + " 款，写入失败 " + result.Failed + " 款。";
                Text("Status", report);
                Info(report + (result.Backup == null ? "" : "\n\n备份：\n" + result.Backup));
            }
            catch (Exception ex)
            {
                hasWritten |= plan.Any(r => r.Done);
                Info("操作已停止，请核对写入状态。备份未成功时不会开始写入。\n" + ex.GetBaseException().Message + "\n\n备份目录：\n" + storage.Backups);
            }
            finally { massChange = false; Refresh(); }
        }

        private void Recover()
        {
            if (!Directory.Exists(storage.Backups) || !Directory.EnumerateFiles(storage.Backups, "*.pdt").Any()) { Info("还没有备份。首次应用译文时会自动生成。"); return; }
            var picker = new OpenFileDialog { Title = "选择要恢复的批次", Filter = "简介翻译备份|*.pdt", InitialDirectory = storage.Backups, Multiselect = false, CheckFileExists = true };
            if (picker.ShowDialog(View) != true) return;
            try
            {
                var child = new TranslatorWindow(library, storage, null, storage.RestoreRows(picker.FileName, library));
                child.Show(View);
                if (child.hasWritten)
                {
                    foreach (var r in rows.Where(r => r.Enabled && r.Original != library.Read(r.Id)))
                        r.Fail("简介已变更，请重新打开插件后翻译。", true);
                    Refresh();
                    Text("Status", "已执行恢复。请重新打开插件查看最新游戏库。");
                }
            }
            catch { Info("无法读取备份。请选择当前 Windows 账户生成且未损坏的 .pdt 文件。"); }
        }
    }
}
