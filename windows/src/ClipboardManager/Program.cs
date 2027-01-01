using System;
using System.IO;
using System.Threading;
using System.Windows;
using ClipboardManager.Storage;
using ClipboardManager.UI;
using ClipboardManager.Platform;

namespace ClipboardManager;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        bool demo=Array.IndexOf(args,"--demo")>=0;
        bool background=Array.IndexOf(args,StartupRegistration.Argument)>=0;
        var instance=@"Local\ClipboardManager.Text." + (demo ? "Demo" : "Main");
        using var mutex = new Mutex(true,instance,out bool first);
        if(!first)
        {
            if(background) return 0;
            if(EventWaitHandle.TryOpenExisting(instance+".Show",out var running))
            {
                using(running) running.Set();
                return 0;
            }
            MessageBox.Show("Another version of Stash is running. Exit it from the tray before opening this version.");
            return 2;
        }
        using var show=new EventWaitHandle(false,EventResetMode.AutoReset,instance+".Show");
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var folder = demo ? Directory.CreateTempSubdirectory("HistoryDemo-").FullName :
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"ClipboardManager","data");
        var store = new History(Path.Combine(folder,"history.db"),TimeProvider.System);
        try
        {
            store.Open().GetAwaiter().GetResult();
            if (demo)
            {
                long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                var examples = new (string Text, string Source, int Minutes)[]
                {
                    ("#2563EB", "Figma", 120),
                    ("git rebase -i --onto main feature/search~3", "WindowsTerminal", 60),
                    ("14 Harbour Street, Unit 3, Westhaven", "msedge", 56),
                    ("https://harbourhall.example/rooms/large-meeting-room", "msedge", 19),
                    ("const visible = items.filter(item => {\n    return item.width <= viewport.width;\n});", "Code", 5),
                    ("Thanks for checking the schedule. The new time works for us, so please go ahead and reserve the larger meeting room.", "Outlook", 1)
                };
                foreach (var item in examples)
                    store.Capture(item.Text,item.Source,now-item.Minutes*60000L).GetAwaiter().GetResult();
                store.Save("paused","1").GetAwaiter().GetResult();
            }
            using var popup = new Popup(store,demo ? null : StartupRegistration.CurrentUser());
            app.MainWindow = popup;
            var listener=ThreadPool.RegisterWaitForSingleObject(show,(_,_)=>
                popup.Dispatcher.InvokeAsync(popup.Reveal),null,Timeout.Infinite,false);
            try
            {
                app.Startup+=(_,_)=>popup.Start(background);
                return app.Run();
            }
            finally { listener.Unregister(null); }
        }
        catch (Exception)
        {
            MessageBox.Show("Clipboard could not start or continue. Check the Windows desktop and local database permissions. Existing history has not been reset.");
            return 1;
        }
        finally
        {
            store.DisposeAsync().AsTask().GetAwaiter().GetResult();
            if (demo) { try { Directory.Delete(folder,true); } catch (IOException) { } }
        }
    }
}

