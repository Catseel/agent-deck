using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace AgentDeck
{
    // Executable project UI is an explicit import, separate from both team configuration
    // and the source tree. No paths, executables, native modules or credentials in this API.
    sealed partial class PluginPack
    {
        public string kind, id, name, description, html, css, script;
        public string[] capabilities;
        public int version;
        internal bool Enabled;
        internal string Session;
        static readonly string[] Valid = { "storage", "tasks", "attachments", "checks", "board", "copy" };

        public static PluginPack Parse(string json)
        {
            Json.Require(Encoding.UTF8.GetByteCount(json) <= 1048576, "插件包超过 1 MB");
            var obj = Json.Read<Map>(json);
            var keys = new[] { "kind","version","id","name","description","capabilities","html","css","script" };
            Json.Require(obj != null && obj.Count == keys.Length + (obj.ContainsKey("release") ? 1 : 0) && keys.All(k => obj.ContainsKey(k)) &&
                obj.Str("kind") == "agent-producer.plugin" && Object.Equals(obj.Get("version"), 1), "不支持此插件格式");
            var id = obj.Str("id");
            Json.Require(Regex.IsMatch(id, @"\A[a-z][a-z0-9-]{1,47}\z"), "插件 ID 无效");
            var caps = obj.Get("capabilities") as IList;
            Json.Require(caps != null && caps.Count <= Valid.Length && caps.Cast<object>().All(c => Valid.Contains(c as string))
                && caps.Cast<string>().Distinct().Count() == caps.Count, "插件权限无效或重复");
            var pack = new PluginPack {
                id = id, name = obj.Str("name").Trim(), description = obj.Str("description").Trim(),
                version = 1, kind = obj.Str("kind"), html = obj.Str("html"), css = obj.Str("css"), script = obj.Str("script"),
                capabilities = caps.Cast<string>().ToArray(), Enabled = true
            };
            Json.Require(pack.name.Length > 0 && pack.name.Length <= 48 && !pack.name.Any(Char.IsControl)
                && pack.description.Length <= 600 && pack.html.Length > 0 && pack.script.Length > 0 &&
                obj.Get("css") is string && obj.Get("description") is string, "请检查插件名称、描述和页面内容");
            pack.Identify(json, obj);
            return pack;
        }
    }

    sealed partial class ConsoleHost
    {
        readonly Dictionary<string, PluginPack> plugins = new Dictionary<string, PluginPack>();
        string PluginRoot { get { return Path.Combine(home, "plugins"); } }

        static string PluginFolder(string root, string name)
        {
            GeneratedFiles.Plain(root);
            var path = Path.Combine(root, name);
            Directory.CreateDirectory(path);
            GeneratedFiles.Plain(path);
            return path;
        }

        static string PluginFile(string root, string name)
        {
            GeneratedFiles.Plain(root);
            var path = Path.Combine(root, name);
            if (File.Exists(path)) Json.Require((File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0, "插件目录不支持文件链接");
            return path;
        }

        static void WritePluginFile(string path, string data)
        {
            var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var output = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var writer = new StreamWriter(output, new UTF8Encoding(false))) writer.Write(data);
                if (File.Exists(path)) File.Replace(tmp, path, null); else File.Move(tmp, path);
            }
            finally { if (File.Exists(tmp)) File.Delete(tmp); }
        }

        void LoadPlugins()
        {
            plugins.Clear();
            if (!Directory.Exists(PluginRoot)) return;
            try
            {
                GeneratedFiles.Plain(PluginRoot);
                foreach (var dir in Directory.EnumerateDirectories(PluginRoot, "app-*").Take(64))
                {
                    try
                    {
                        var file = PluginFile(dir, "installed.json");
                        if (!File.Exists(file)) continue;
                        Json.Require(new FileInfo(file).Length <= 25165824, "包过大");
                        var row = Json.Read<Map>(File.ReadAllText(file));
                        var pack = PluginPack.Parse(row.Str("package"));
                        Json.Require(Path.GetFileName(dir) == "app-" + pack.id, "插件目录不匹配");
                        pack.Enabled = Object.Equals(row.Get("enabled"), true);
                        pack.RestoreUpdates(row);
                        plugins.Add(pack.id, pack);
                    }
                    catch (Exception) { warning = "有插件无法读取，请核对插件文件后重新导入。"; }
                }
            }
            catch (Exception) { warning = "插件目录不可用，请核对本机存储。"; }
        }

        string PluginHome(string id)
        {
            return PluginFolder(PluginFolder(home, "plugins"), "app-" + id);
        }

        void SetPlugin(PluginPack pack, bool enabled)
        {
            Json.Require(!Busy && (plugins.ContainsKey(pack.id) || plugins.Count < 32), "请等待当前任务结束，单个项目最多安装 32 个插件");
            PluginPack prior;
            plugins.TryGetValue(pack.id, out prior);
            var updates = prior == null ? new PluginUpdates() : prior.Updates.Copy();
            if (prior != null && prior.Fingerprint != pack.Fingerprint)
            {
                updates.Previous = PluginPack.Parse(prior.Raw);
                updates.ClearCheck();
            }
            PersistPlugin(pack, enabled, updates, true);
        }

        internal PluginPack PluginFrame(string session)
        {
            lock (gate) return pinned == null || String.IsNullOrEmpty(session) ? null :
                plugins.Values.SingleOrDefault(p => p.Enabled && p.Session == session);
        }

        static string Attachment(string dir, string route, Map data)
        {
            var folder = PluginFolder(dir, "attachments");
            if (route == "/plugin-attach")
            {
                var bytes = Convert.FromBase64String(data.Str("base64"));
                var name = data.Str("name");
                Json.Require(bytes.Length > 0 && bytes.Length <= 16777216 && name.Length > 0 && name.Length <= 160 &&
                    name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && !name.Any(Char.IsControl) &&
                    Regex.IsMatch(name, @"\.(png|jpg|jpeg|webp|gif|pdf|txt|md|docx?|xlsx?|pptx?|csv|json|zip|mp4|mov|mp3)$", RegexOptions.IgnoreCase),
                    "请选择 16 MB 以内的常用图片、文档、压缩包或媒体文件");
                var key = Guid.NewGuid().ToString("N");
                var meta = Json.Encode(new { id = key, name, size = bytes.Length });
                using (var s = new FileStream(PluginFile(folder, key + ".bin"), FileMode.CreateNew)) s.Write(bytes, 0, bytes.Length);
                WritePluginFile(PluginFile(folder, key + ".json"), meta);
                return meta;
            }
            string id = data.Str("id");
            Json.Require(Regex.IsMatch(id, @"\A[a-f0-9]{32}\z"), "附件编号无效");
            var path = PluginFile(folder, id + ".bin");
            var desc = PluginFile(folder, id + ".json");
            Json.Require(File.Exists(path) && File.Exists(desc) && new FileInfo(path).Length <= 16777216, "附件不存在或过大");
            string label = Json.Read<Map>(File.ReadAllText(desc)).Str("name");
            if (route == "/plugin-extract") return Json.Encode(new { text = PluginText.Extract(label, File.ReadAllBytes(path)) });
            return Json.Encode(new { name = label, base64 = Convert.ToBase64String(File.ReadAllBytes(path)) });
        }

        static string Capability(string route)
        {
            switch (route)
            {
                case "/plugin-save": case "/plugin-load": return "storage";
                case "/plugin-attach": case "/plugin-download": case "/plugin-extract": return "attachments";
                case "/plugin-task": case "/plugin-runs": return "tasks";
                case "/plugin-check": return "checks";
                case "/plugin-board": return "board";
                default: throw new InvalidOperationException("未知的插件请求");
            }
        }

        string PluginRequest(string route, string body)
        {
            var req = Json.Read<Map>(body);
            if (route == "/plugin-origin" || route == "/plugin-subscribe" || route == "/plugin-refresh" ||
                route == "/plugin-auto" || route == "/plugin-upgrade" || route == "/plugin-rollback")
                return ManagePlugin(route, req);
            string repo;
            var data = req.Child("data") ?? new Map();
            lock (gate)
            {
                Json.Require(pinned != null, "仅绑定项目的窗口可使用插件");
                if (route == "/plugin-preview" || route == "/plugin-install")
                {
                    var pack = PluginPack.Parse(req.Str("package"));
                    if (route == "/plugin-preview") return Json.Encode(pack.Info);
                    SetPlugin(pack, true);
                    return "{}";
                }
                PluginPack selected;
                Json.Require(plugins.TryGetValue(req.Str("id"), out selected), "该项目没有安装此插件");
                if (route == "/plugin-toggle") { SetPlugin(selected, !selected.Enabled); return "{}"; }
                Json.Require(selected.Enabled, "插件已停用");
                if (route == "/plugin-open")
                {
                    selected.Session = Guid.NewGuid().ToString("N");
                    return Json.Encode(new { session = selected.Session });
                }
                Json.Require(selected.Session != null && selected.Session == req.Str("session") &&
                    selected.capabilities.Contains(Capability(route)), "插件会话已关闭或未授权此功能");
                if (route == "/plugin-task") return PluginTask(selected.id, data);
                if (route == "/plugin-runs") return PluginRuns(selected.id);
                var dir = PluginHome(selected.id);
                if (route == "/plugin-attach" || route == "/plugin-download" || route == "/plugin-extract") return Attachment(dir, route, data);
                if (route == "/plugin-load" || route == "/plugin-save")
                {
                    var file = PluginFile(dir, "records.json");
                    var prior = File.Exists(file) ? Json.Read<Map>(File.ReadAllText(file)) : null;
                    if (route == "/plugin-load") return Json.Encode(prior ?? new Map { { "revision", "" }, { "value", new Map() } });
                    Json.Require(data.Str("revision") == (prior == null ? "" : prior.Str("revision")), "资料已更新，请重新载入插件后再保存");
                    var payload = data.Child("value");
                    Json.Require(payload != null, "插件资料必须为对象");
                    var revision = Guid.NewGuid().ToString("N");
                    var text = Json.Encode(new { revision, value = payload });
                    Json.Require(Encoding.UTF8.GetByteCount(text) <= 8388608, "插件记录超过 8 MB，请将附件分开保存");
                    WritePluginFile(file, text);
                    return Json.Encode(new { revision });
                }
                repo = pinned;
                if (route == "/plugin-check")
                {
                    Json.Require(!Busy, "请等待当前任务完成后再检查");
                    managing = true;
                }
            }
            if (route == "/plugin-board") return PluginTools.Board(repo, shutdown.Token);
            try { return PluginTools.Check(home, repo, data.Str("name"), shutdown.Token); }
            finally { lock (gate) managing = false; }
        }
    }
}
