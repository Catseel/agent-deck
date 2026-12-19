using System;
using System.IO;
using System.Diagnostics;
using System.Drawing;
using System.Threading;
using System.Windows.Forms;

namespace AgentDeck
{
    static class Program
    {
        [STAThread]
        public static void Main(string[] args)
        {
            bool headless = args.Length == 2 && args[0] == "--headless";
            var home = headless ? Path.GetFullPath(args[1]) : "";
            Storage storage = null;
            try
            {
                if (!headless)
                {
                    storage = Storage.Open(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
                    home = Path.Combine(storage.Root, "AgentDeckStudioWeb");
                }
                bool created;
                using (var signal = new EventWaitHandle(false, EventResetMode.AutoReset,
                    headless ? null : @"Local\AgentDeck.StudioWeb.Show", out created))
                {
                    if (!created) { signal.Set(); return; }
                    var initialProject = args.Length == 2 && args[0] == "--project" ? args[1] : "";
                    using (var host = new ConsoleHost(home, initialProject))
                    using (var page = new LocalPage(host))
                    {
                        if (headless)
                        {
                            File.WriteAllText(Path.Combine(home, "endpoint.txt"), page.Url);
                            while (!File.Exists(Path.Combine(home, "stop"))) Thread.Sleep(200);
                            return;
                        }
                        Application.EnableVisualStyles();
                        using (var tray = new NotifyIcon { Icon = SystemIcons.Application, Text = "Agent Producer · 协作台", Visible = true })
                        using (var timer = new System.Windows.Forms.Timer { Interval = 500 })
                        {
                            EventHandler open = (s, e) => Process.Start(new ProcessStartInfo(page.Url) { UseShellExecute = true });
                            tray.DoubleClick += open;
                            tray.ContextMenu = new ContextMenu();
                            tray.ContextMenu.MenuItems.Add("打开协作台", open);
                            tray.ContextMenu.MenuItems.Add("退出", (s, e) => {
                                if (!host.Busy || MessageBox.Show("退出会停止当前任务，确定退出？", "Agent Producer",
                                    MessageBoxButtons.YesNo) == DialogResult.Yes) Application.Exit();
                            });
                            timer.Tick += (s, e) => { if (signal.WaitOne(0)) open(s, e); };
                            timer.Start();
                            open(null, null);
                            Application.Run();
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                if (headless) File.WriteAllText(Path.Combine(home, "error.txt"), ex.ToString());
                else MessageBox.Show(ex.Message, "Agent Producer");
            }
            finally { if (storage != null) storage.Dispose(); }
        }
    }
}
