using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.Remoting.Messaging;
using System.Runtime.Remoting.Proxies;
using Playnite.SDK;
using Playnite.SDK.Models;
using Playnite.SDK.Plugins;

// Run the shipped binary against the installed SDK interfaces and an in-memory game collection.
internal class SdkSmoke : RealProxy
{
    private readonly Func<string, object[], object> call;
    private SdkSmoke(Type type, Func<string, object[], object> handler) : base(type) { call = handler; }
    private static T Mock<T>(Func<string, object[], object> f) { return (T)new SdkSmoke(typeof(T), f).GetTransparentProxy(); }
    public override IMessage Invoke(IMessage message)
    {
        var method = (IMethodCallMessage)message;
        try { return new ReturnMessage(method.MethodName == "GetType" ? GetProxiedType() : call(method.MethodName, method.Args), null, 0, method.LogicalCallContext, method); }
        catch (Exception ex) { return new ReturnMessage(ex, method); }
    }
    private static void Require(bool value) { if (!value) throw new Exception("SDK check failed"); }
    [STAThread]
    public static int Main()
    {
        try
        {
            var game = new Game("Sample") { Id = Guid.NewGuid(), Description = "Original" };
            var list = new List<Game> { game, new Game("Hidden") { Id = Guid.NewGuid(), Description = "Text", Hidden = true } };
            int written = 0;
            var items = Mock<IItemCollection<Game>>((method, args) => {
                if (method == "GetEnumerator") return list.GetEnumerator();
                if (method == "Get") return list.FirstOrDefault(g => g.Id == (Guid)args[0]);
                if (method == "Update") { Require(args[0] == game); written++; return null; }
                throw new Exception(method);
            });
            var db = Mock<IGameDatabaseAPI>((method, args) => { if (method == "get_Games") return items; throw new Exception(method); });
            var api = Mock<IPlayniteAPI>((method, args) => { if (method == "get_Database") return db; throw new Exception(method); });
            var asm = Assembly.LoadFrom(System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "DescriptionTranslator.dll"));
            var type = asm.GetExportedTypes().Single(t => typeof(GenericPlugin).IsAssignableFrom(t));
            var plugin = (GenericPlugin)type.GetConstructors().Single().Invoke(new object[] { api });
            Require(plugin.Id == new Guid("f58f8877-8bbc-4ed2-83c7-3bfabb16c4f5"));
            Require(plugin.GetMainMenuItems(new GetMainMenuItemsArgs()).Single().Action != null);
            Require(plugin.GetGameMenuItems(new GetGameMenuItemsArgs { Games = list }).Single().Action != null);
            Require(!plugin.GetGameMenuItems(new GetGameMenuItemsArgs { Games = new List<Game>() }).Any());
            var bridge = asm.GetType("DescriptionTranslator.PlayniteLibrary");
            object adapter = bridge.GetConstructors().Single().Invoke(new object[] { db });
            var scanned = (System.Collections.IEnumerable)bridge.GetMethod("Scan").Invoke(adapter, null);
            Require(scanned.Cast<object>().Count() == 2 && written == 0);
            var replace = bridge.GetMethod("Replace");
            Require(!(bool)replace.Invoke(adapter, new object[] {game.Id, "Changed", "Translated"}) && written == 0);
            Require((bool)replace.Invoke(adapter, new object[] {game.Id, "Original", "Translated"}));
            Require(written == 1 && game.Name == "Sample" && game.Description == "Translated" && list[1].Description == "Text");
            Console.WriteLine("PASS  SDK: DLL discovery, constructor, both menus, hidden-game scan, conflict and description-only update");
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }
}
