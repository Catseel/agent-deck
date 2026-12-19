using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace AgentDeck
{
    static class ProjectDirectory
    {
        static int browsing;

        public static string Browse(string initial, bool storage = false)
        {
            Json.Require(Interlocked.Exchange(ref browsing, 1) == 0, "已有文件夹选择窗口");
            string selected = "";
            Exception error = null;
            try
            {
                var thread = new Thread(() => {
                    try
                    {
                        using (var dialog = new FolderBrowserDialog {
                            Description = storage ? "选择 Agent Producer 专用空目录" : "选择本地项目文件夹或 Git 仓库根目录", ShowNewFolderButton = storage,
                            SelectedPath = Directory.Exists(initial) ? initial : ""
                        })
                        using (var owner = new Form { TopMost = true, ShowInTaskbar = false, Opacity = 0 })
                        {
                            owner.Show();
                            if (dialog.ShowDialog(owner) == DialogResult.OK) selected = dialog.SelectedPath;
                        }
                    }
                    catch (Exception ex) { error = ex; }
                });
                thread.SetApartmentState(ApartmentState.STA);
                thread.IsBackground = true;
                thread.Start();
                thread.Join();
                if (error != null) throw error;
                return selected;
            }
            finally { Interlocked.Exchange(ref browsing, 0); }
        }

        public static string Verify(string value, CancellationToken token)
        {
            var path = (value ?? "").Trim().Trim('"');
            Json.Require(path.Length >= 3 && path[1] == ':' && (path[2] == '\\' || path[2] == '/') && Directory.Exists(path),
                "项目目录不存在，请选择本机的项目文件夹");
            token.ThrowIfCancellationRequested();
            path = Path.GetFullPath(path).TrimEnd('\\');
            Json.Require(path.Length > 2, "请选择具体的项目文件夹，不能选择整个磁盘");
            return path;
        }
    }

    public sealed class ProviderConfig
    {
        public string address, model, encrypted;
    }

    sealed class Provider
    {
        public readonly string Id, Name, BaseUrl;
        public readonly string[] Suggestions;
        public bool Claude { get { return Id == "claude"; } }
        public bool Local { get { return Id == "local"; } }
        public string Route { get { return Claude ? "/messages" : "/chat/completions"; } }

        Provider(string id, string name, string address, params string[] models)
        {
            Id = id;
            Name = name;
            BaseUrl = address;
            Suggestions = models;
        }

        public static readonly Provider[] All = {
            new Provider("local", "本地模型", "http://127.0.0.1:11434/v1"),
            new Provider("claude", "Claude", "https://api.anthropic.com/v1", "claude-sonnet-5-5", "claude-sonnet-4-6"),
            new Provider("deepseek", "DeepSeek", "https://api.deepseek.com", "deepseek-flash", "deepseek-v4-pro"),
            new Provider("glm", "GLM", "https://open.bigmodel.cn/api/paas/v4", "glm-5.4", "glm-5.3-flash"),
            new Provider("kimi", "Kimi", "https://api.moonshot.cn/v1", "kimi-k3.1-pro", "kimi-k2.5"),
            new Provider("gemini", "Gemini", "https://generativelanguage.googleapis.com/v1beta/openai", "gemini-3.8-flash", "gemini-3.7-flash")
        };

        public static Provider Find(string id)
        {
            var provider = All.FirstOrDefault(p => p.Id == id);
            Json.Require(provider != null, "不支持的模型服务商");
            return provider;
        }

        public ProviderConfig Default()
        {
            return new ProviderConfig { address = BaseUrl, model = Suggestions.FirstOrDefault() ?? "" };
        }

        public void Validate(ProviderConfig value)
        {
            Uri url;
            Json.Require(value.address != null && value.address.Length <= 512 &&
                Uri.TryCreate(value.address, UriKind.Absolute, out url) &&
                (Local ? (url.Scheme == "http" || url.Scheme == "https") &&
                     (url.Host == "127.0.0.1" || url.Host == "localhost" || url.Host == "[::1]") :
                     url.Scheme == "https" || (url.Scheme == "http" && url.Host == "127.0.0.1")) &&
                String.IsNullOrEmpty(url.Query + url.Fragment + url.UserInfo) && !value.address.Contains("\\") &&
                !value.address.Any(ch => Char.IsWhiteSpace(ch) || Char.IsControl(ch)) &&
                !value.address.EndsWith(Route, StringComparison.OrdinalIgnoreCase) &&
                !value.address.EndsWith("/models", StringComparison.OrdinalIgnoreCase),
                Local ? "请填写本机基础地址，如 http://127.0.0.1:11434/v1。仅支持 127.0.0.1、localhost 或 [::1]，不要附加接口名、参数或凭据。" :
                "请填写 HTTPS 基础地址，不含凭据、参数和接口后缀。本地调试仅支持 http://127.0.0.1");
            Json.Require(!String.IsNullOrWhiteSpace(value.model) && value.model.Length <= 128 &&
                !value.model.Any(Char.IsControl), "请填写有效的模型 ID");
        }
    }

    // The UI and team export never receive the ciphertext or the decrypted key.
    sealed class LocalProviders
    {
        readonly string home;
        readonly Dictionary<string,ProviderConfig> configs = new Dictionary<string,ProviderConfig>();

        public LocalProviders(string home)
        {
            this.home = home;
            foreach (var p in Provider.All)
            {
                string file = FileName(p);
                configs[p.Id] = File.Exists(file) ? Json.Read<ProviderConfig>(File.ReadAllText(file)) : p.Default();
            }
        }

        string FileName(Provider p) { return Path.Combine(home, "provider-" + p.Id + ".json"); }
        static byte[] Binding(Provider p, string address) { return Encoding.UTF8.GetBytes(p.Id + "|" + address); }

        public object Views()
        {
            return Provider.All.Select(p => {
                var c = configs[p.Id];
                return new { id = p.Id, name = p.Name, url = p.BaseUrl, route = p.Route,
                    suggestions = p.Suggestions, c.address, c.model, hasKey = !String.IsNullOrEmpty(c.encrypted),
                    configured = p.Local ? !String.IsNullOrWhiteSpace(c.model) : !String.IsNullOrEmpty(c.encrypted) };
            }).ToArray();
        }

        public ProviderConfig Prepare(Provider p, Map request)
        {
            var old = configs[p.Id];
            var config = new ProviderConfig { address = request.Str("address").Trim().TrimEnd('/'), model = request.Str("model").Trim() };
            p.Validate(config);
            string key = request.Str("key").Trim();
            Json.Require(key.Length <= 4096 && key.All(ch => ch >= 33 && ch <= 126), "API Key 含无效字符或过长");
            if (key.Length > 0)
                config.encrypted = Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(key),
                    Binding(p, config.address), DataProtectionScope.CurrentUser));
            else if (!p.Local || (old.address == config.address && !Object.Equals(request.Get("clearKey"), true)))
            {
                Json.Require(old.address == config.address, "修改服务地址时必须重新输入 API Key");
                config.encrypted = old.encrypted;
            }
            Json.Require(p.Local || !String.IsNullOrEmpty(config.encrypted), "请先填写 API Key");
            return config;
        }

        public void Save(Provider p, ProviderConfig config)
        {
            Json.Save(FileName(p), config);
            configs[p.Id] = config;
        }

        public static string Key(Provider p, ProviderConfig config)
        {
            Json.Require(!p.Local || !String.IsNullOrWhiteSpace(config.model), "请先在模型中心配置本地模型");
            p.Validate(config);
            if (p.Local && String.IsNullOrEmpty(config.encrypted)) return "";
            Json.Require(!String.IsNullOrEmpty(config.encrypted), "请先在模型中心配置 " + p.Name);
            try
            {
                return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(config.encrypted),
                    Binding(p, config.address), DataProtectionScope.CurrentUser));
            }
            catch (CryptographicException) { throw new InvalidOperationException(p.Name + " 密钥无法解密，请重新配置"); }
        }

        public ProviderConfig For(Agent a)
        {
            return a.provider == "codex" ? null : configs[a.provider];
        }

        public void Verify(Team team)
        {
            foreach (var id in team.agents.Where(a => a.enabled && a.provider != "codex").Select(a => a.provider).Distinct())
                Key(Provider.Find(id), configs[id]);
        }
    }
}
