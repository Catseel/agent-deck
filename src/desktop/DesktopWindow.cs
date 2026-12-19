using System;
using System.Drawing;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace AgentDeck
{
    sealed class DesktopWindow : Form
    {
        const string Origin = "https://agentdeck.invalid";
        const string Headers = "Cache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\nReferrer-Policy: no-referrer\r\n" +
            "Content-Security-Policy: default-src 'self'; img-src 'self' data:; object-src 'none'; frame-src 'self'; " +
            "frame-ancestors 'none'; base-uri 'none'; form-action 'none'; worker-src 'none'\r\n";
        readonly string session = Guid.NewGuid().ToString("N");
        readonly ConsoleHost host;
        readonly string profile;
        readonly WebView2 view = new WebView2();
        CoreWebView2Environment environment;
        bool closing;

        internal DesktopWindow(ConsoleHost host, string home, string loader)
        {
            this.host = host;
            profile = Path.Combine(home, "WebView2");
            CoreWebView2Environment.SetLoaderDllFolderPath(loader);
            Text = "Agent Producer (AP)";
            Icon = Icon.ExtractAssociatedIcon(typeof(DesktopApp).Assembly.Location);
            BackColor = Color.FromArgb(246, 247, 251);
            StartPosition = FormStartPosition.CenterScreen;
            var area = Screen.FromPoint(Cursor.Position).WorkingArea;
            float scale;
            using (var graphics = CreateGraphics()) scale = graphics.DpiX / 96f;
            MinimumSize = new Size(Math.Min(area.Width, (int)(800 * scale)), Math.Min(area.Height, (int)(560 * scale)));
            Size = new Size(Math.Min(area.Width - 32, (int)(1420 * scale)), Math.Min(area.Height - 30, (int)(970 * scale)));
            view.Dock = DockStyle.Fill;
            view.DefaultBackgroundColor = BackColor;
            view.AllowExternalDrop = false;
            Controls.Add(view);
        }

        protected override async void OnShown(EventArgs e)
        {
            base.OnShown(e);
            try
            {
                environment = await CoreWebView2Environment.CreateAsync(null, profile);
                if (closing) return;
                await view.EnsureCoreWebView2Async(environment);
                if (closing) return;
                var core = view.CoreWebView2;
                ApplyMemoryTarget();
                var settings = core.Settings;
                settings.AreDevToolsEnabled = false;
                settings.AreDefaultContextMenusEnabled = false;
                settings.AreHostObjectsAllowed = false;
                settings.IsWebMessageEnabled = false;
                settings.IsGeneralAutofillEnabled = false;
                settings.IsPasswordAutosaveEnabled = false;
                settings.IsStatusBarEnabled = false;
                settings.IsSwipeNavigationEnabled = false;
                core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
                core.WebResourceRequested += Serve;
                core.NewWindowRequested += (s, a) => {
                    a.Handled = true;
                    if (!a.IsUserInitiated || !System.Text.RegularExpressions.Regex.IsMatch(a.Uri ?? "",
                        @"\Ahttps://github\.com/[A-Za-z0-9-]+/[A-Za-z0-9_.-]+/pull/[1-9]\d*#issuecomment-[1-9]\d*\z")) return;
                    try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(a.Uri) { UseShellExecute = true }); }
                    catch (System.ComponentModel.Win32Exception) { MessageBox.Show(this, "无法打开浏览器，请复制评论链接。", Text); }
                };
                core.PermissionRequested += (s, a) => a.State = CoreWebView2PermissionState.Deny;
                core.FrameNavigationStarting += (s, a) => {
                    if (!a.Uri.StartsWith(Origin + "/plugin-view/", StringComparison.Ordinal) ||
                        host.PluginFrame(a.Uri.Substring((Origin + "/plugin-view/").Length)) == null) a.Cancel = true;
                };
                core.NavigationStarting += (s, a) => {
                    if (a.Uri != Origin + "/" && a.Uri != Origin + "/#" + session) a.Cancel = true;
                };
                core.DownloadStarting += SaveExport;
                core.Navigate(Origin + "/#" + session);
                view.Focus();
            }
            catch (Exception ex)
            {
                if (closing) return;
                MessageBox.Show(this, "无法启动界面，请检查 Microsoft Edge WebView2 运行时。\n" + ex.GetBaseException().Message,
                    Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
                Close();
            }
        }

        void ApplyMemoryTarget()
        {
            try
            {
                view.CoreWebView2.MemoryUsageTargetLevel = host.LowMemory
                    ? CoreWebView2MemoryUsageTargetLevel.Low : CoreWebView2MemoryUsageTargetLevel.Normal;
            }
            // Older WebView2 runtimes still benefit from the scheduler and paging limits.
            catch (NotImplementedException) { }
            catch (NotSupportedException) { }
            catch (System.Runtime.InteropServices.COMException) { }
        }

        CoreWebView2WebResourceResponse Response(int status, string mime, byte[] body)
        {
            return environment.CreateWebResourceResponse(new MemoryStream(body, false), status,
                status == 200 ? "OK" : "Rejected", Headers + "Content-Type: " + mime + "; charset=utf-8\r\n");
        }

        CoreWebView2WebResourceResponse Asset(string path)
        {
            const string prefix = "/plugin-view/";
            if (path.StartsWith(prefix, StringComparison.Ordinal))
            {
                var p = host.PluginFrame(path.Substring(prefix.Length));
                if (p == null) return Response(403, "text/plain", new byte[0]);
                string nonce = Guid.NewGuid().ToString("N");
                string policy = "default-src 'none'; sandbox allow-scripts; frame-ancestors 'self'; base-uri 'none'; " +
                    "object-src 'none'; form-action 'none'; connect-src 'none'; img-src data: blob:; style-src 'unsafe-inline'; " +
                    "script-src 'nonce-" + nonce + "'";
                string script = "<script nonce=\"" + nonce + "\">";
                string page = "<!doctype html><html lang=\"zh-CN\"><head><meta charset=\"utf-8\">" +
                    "<meta name=\"viewport\" content=\"width=device-width,initial-scale=1\"><style>" +
                    p.css + "</style></head><body>" + script + Encoding.UTF8.GetString(DesktopApp.Resource("plugin-api.js")) +
                    "</script>" + p.html + script + System.Text.RegularExpressions.Regex.Replace(p.script, "(?i)</script", "<\\/script") +
                    "</script></body></html>";
                return environment.CreateWebResourceResponse(new MemoryStream(Encoding.UTF8.GetBytes(page)), 200, "OK",
                    "Content-Type: text/html; charset=utf-8\r\nCache-Control: no-store\r\nReferrer-Policy: no-referrer\r\n" +
                    "X-Content-Type-Options: nosniff\r\nContent-Security-Policy: " + policy + "\r\n");
            }
            switch (path)
            {
                case "/":
                    string html = Encoding.UTF8.GetString(DesktopApp.Resource("index.html"));
                    html = html.Replace("</head>", "<link rel=\"stylesheet\" href=\"/desktop.css\"></head>");
                    return Response(200, "text/html", Encoding.UTF8.GetBytes(html));
                case "/app.js":
                case "/plugins.js":
                case "/deck.js":
                case "/replies.js":
                case "/models.js":
                    return Response(200, "text/javascript", DesktopApp.Resource(path.Substring(1)));
                case "/style.css":
                case "/local.css":
                case "/deck.css":
                case "/replies.css":
                case "/desktop.css":
                    return Response(200, "text/css", DesktopApp.Resource(path.Substring(1)));
                default:
                    return Response(404, "text/plain", new byte[0]);
            }
        }

        static string Body(Stream input, string route)
        {
            if (input == null) return "{}";
            using (var data = new MemoryStream())
            {
                if (input.CanSeek) input.Position = 0;
                var buffer = new byte[8192];
                int read;
                while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                {
                    var limit = route == "/plugin-attach" ? 23000000 : route == "/plugin-save" ? 9000000 :
                        route == "/plugin-install" || route == "/plugin-preview" ? 2500000 : 1048576;
                    Json.Require(data.Length + read <= limit, "请求内容过大");
                    data.Write(buffer, 0, read);
                }
                return Encoding.UTF8.GetString(data.ToArray());
            }
        }

        // Serve a synthetic origin entirely in-process. No URL reservation, network fallback,
        // filesystem mapping or script-accessible .NET object is needed.
        async void Serve(object sender, CoreWebView2WebResourceRequestedEventArgs e)
        {
            var deferral = e.GetDeferral();
            try
            {
                var req = e.Request;
                if (!req.Uri.StartsWith(Origin + "/", StringComparison.Ordinal))
                {
                    e.Response = Response(403, "text/plain", new byte[0]);
                    return;
                }
                string route = new Uri(req.Uri).AbsolutePath;
                if (req.Method == "GET")
                {
                    e.Response = Asset(route);
                    return;
                }
                if (req.Method != "POST" || !req.Headers.Contains("X-Deck") ||
                    req.Headers.GetHeader("X-Deck") != session ||
                    (req.Headers.Contains("Origin") && req.Headers.GetHeader("Origin") != Origin))
                {
                    e.Response = Response(403, "text/plain", new byte[0]);
                    return;
                }
                string data = Body(req.Content, route);
                var json = await Task.Run(() => host.Handle(route, data));
                if (!closing && route == "/performance") ApplyMemoryTarget();
                if (!closing) e.Response = Response(200, "application/json", Encoding.UTF8.GetBytes(json));
            }
            catch (Exception ex)
            {
                if (!closing) e.Response = Response(400, "application/json", Encoding.UTF8.GetBytes(Json.Encode(new { error = ex.Message })));
            }
            finally { if (!closing) deferral.Complete(); }
        }

        void SaveExport(object sender, CoreWebView2DownloadStartingEventArgs args)
        {
            args.Handled = true;
            if (!args.DownloadOperation.Uri.StartsWith("blob:" + Origin + "/", StringComparison.Ordinal))
            {
                args.Cancel = true;
                return;
            }
            // Run the modal dialog outside WebView2's callback to avoid a nested message loop.
            var deferral = args.GetDeferral();
            BeginInvoke((Action)(() => {
                try
                {
                    var name = Path.GetFileName(args.ResultFilePath);
                    var config = name == "agent-producer.json";
                    using (var dialog = new SaveFileDialog { Title = config ? "导出团队配置" : "另存插件附件", FileName = name,
                        Filter = config ? "团队配置 (*.json)|*.json" : "附件 (*.*)|*.*", OverwritePrompt = true })
                    {
                        if (dialog.ShowDialog(this) == DialogResult.OK) args.ResultFilePath = dialog.FileName;
                        else args.Cancel = true;
                    }
                }
                finally { deferral.Complete(); }
            }));
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (host.Busy && e.CloseReason == CloseReason.UserClosing &&
                MessageBox.Show(this, "退出会停止当前任务。要退出吗？\n选择“否”将最小化窗口并继续运行。",
                    Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            {
                e.Cancel = true;
                WindowState = FormWindowState.Minimized;
            }
            base.OnFormClosing(e);
            closing = !e.Cancel;
        }
    }
}
