using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Windows;
using Playnite.SDK;
using Playnite.SDK.Models;
using Playnite.SDK.Plugins;

[assembly: AssemblyTitle("Description Translator")]
[assembly: AssemblyVersion("1.2.0.0")]

namespace DescriptionTranslator
{
    [LoadPlugin]
    public sealed class Plugin : GenericPlugin
    {
        public override Guid Id { get { return new Guid("f58f8877-8bbc-4ed2-83c7-3bfabb16c4f5"); } }

        public Plugin(IPlayniteAPI api) : base(api)
        {
            Properties = new GenericPluginProperties { HasSettings = false };
        }

        public override IEnumerable<MainMenuItem> GetMainMenuItems(GetMainMenuItemsArgs args)
        {
            yield return new MainMenuItem { Description = "游戏简介批量翻译…", Action = _ => Open(null) };
        }

        public override IEnumerable<GameMenuItem> GetGameMenuItems(GetGameMenuItemsArgs args)
        {
            if (args.Games != null && args.Games.Count > 0)
            {
                yield return new GameMenuItem { Description = "翻译所选游戏简介…", Action = a => Open(a.Games) };
            }
        }

        private void Open(IEnumerable<Game> selection)
        {
            try
            {
                var ids = selection == null ? null : new HashSet<Guid>(selection.Select(g => g.Id));
                var library = new PlayniteLibrary(PlayniteApi.Database);
                var window = new TranslatorWindow(library, new Storage(GetPluginUserDataPath()), ids, null);
                var owner = Application.Current == null ? null : Application.Current.MainWindow;
                window.Show(owner != null && owner.IsVisible ? owner : null);
            }
            catch (Exception ex)
            {
                PlayniteApi.Dialogs.ShowMessage("无法打开简介翻译窗口。\n" + ex.GetBaseException().Message, "游戏简介批量翻译");
            }
        }
    }

    internal interface ILibrary
    {
        IEnumerable<Entry> Scan();
        string Read(Guid id);
        bool Replace(Guid id, string expected, string replacement);
        IDisposable Buffer();
    }

    internal sealed class PlayniteLibrary : ILibrary
    {
        private readonly IGameDatabaseAPI db;
        public PlayniteLibrary(IGameDatabaseAPI db) { this.db = db; }

        public IEnumerable<Entry> Scan()
        {
            // Use the full collection, not the user's current view or installed-game filter.
            foreach (var g in db.Games)
            {
                var source = g.Source;
                yield return new Entry(g.Id, g.Name, g.Description,
                    (source == null ? "" : source.Name) + (g.Hidden ? "  ·  已隐藏" : ""));
            }
        }

        public string Read(Guid id)
        {
            var current = db.Games.Get(id);
            return current == null ? null : current.Description;
        }

        public IDisposable Buffer() { return db.BufferedUpdate(); }

        public bool Replace(Guid id, string expected, string replacement)
        {
            var current = db.Games.Get(id);
            if (current == null || current.Description != expected) return false;
            try
            {
                current.Description = replacement;
                db.Games.Update(current);
                return true;
            }
            catch
            {
                if (current.Description == replacement) current.Description = expected;
                throw;
            }
        }
    }
}
