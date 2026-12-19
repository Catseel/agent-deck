using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Threading;
using System.Windows.Forms;

namespace AgentDeck
{
    static class DesktopApp
    {
        [STAThread]
        public static void Main(string[] args)
        {
            try
            {
                using (var storage = Storage.Open(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)))
                    Start(args, storage);
            }
            catch (Exception error)
            {
                MessageBox.Show("桌面版启动失败\n" + error.GetBaseException().Message, "Agent Producer", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        static void Start(string[] args, Storage storage)
        {
            var profile = DesktopProfile.Resolve(args, storage.Root);
            bool first;
            using (var show = new EventWaitHandle(false, EventResetMode.AutoReset, profile.EventName, out first))
            {
                if (!first) { show.Set(); return; }
                Directory.CreateDirectory(profile.Home);
                var loader = PrepareRuntime(profile.Home);
                Run(profile, loader, show);
            }
        }

        internal static byte[] Resource(string name)
        {
            using (var stream = typeof(DesktopApp).Assembly.GetManifestResourceStream(name))
            using (var buffer = new MemoryStream())
            {
                if (stream == null) throw new FileNotFoundException("缺少内置资源", name);
                stream.CopyTo(buffer);
                return buffer.ToArray();
            }
        }

        internal static string PrepareRuntime(string home)
        {
            // The managed SDK stays embedded. WebView2's native loader needs a filesystem path.
            // Resolve each assembly once. The control and the host must share the same Core types.
            var core = new Lazy<Assembly>(() => Assembly.Load(Resource("Microsoft.Web.WebView2.Core.dll")));
            var forms = new Lazy<Assembly>(() => Assembly.Load(Resource("Microsoft.Web.WebView2.WinForms.dll")));
            AppDomain.CurrentDomain.AssemblyResolve += (sender, e) => {
                var name = new AssemblyName(e.Name).Name;
                if (name == "Microsoft.Web.WebView2.Core") return core.Value;
                if (name == "Microsoft.Web.WebView2.WinForms") return forms.Value;
                return null;
            };
            var bytes = Resource("WebView2Loader.dll");
            string hash;
            using (var sha = SHA256.Create()) hash = BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "");
            var folder = Path.Combine(home, "runtime", hash.Substring(0, 16));
            Directory.CreateDirectory(folder);
            var file = Path.Combine(folder, "WebView2Loader.dll");
            if (!File.Exists(file))
            {
                string staging = file + ".tmp";
                File.WriteAllBytes(staging, bytes);
                File.Move(staging, file);
            }
            if (!File.ReadAllBytes(file).SequenceEqual(bytes))
                throw new InvalidDataException("WebView2 加载器校验失败，请检查文件\n" + file);
            return folder;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void Run(DesktopProfile profile, string loader, EventWaitHandle show)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            using (var host = new ConsoleHost(profile.Home, profile.Project))
            {
                if (profile.Project.Length > 0) host.PinProject(profile.Project);
                using (var window = new DesktopWindow(host, profile.Home, loader))
                using (var timer = new System.Windows.Forms.Timer { Interval = 400 })
                {
                    if (profile.Project.Length > 0) window.Text = "Agent Producer · " + profile.Name;
                    timer.Tick += (s, e) => {
                        if (!show.WaitOne(0)) return;
                        if (window.WindowState == FormWindowState.Minimized) window.WindowState = FormWindowState.Normal;
                        window.Activate();
                    };
                    timer.Start();
                    Application.Run(window);
                }
            }
        }
    }
}
