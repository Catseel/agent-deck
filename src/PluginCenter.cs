using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace AgentDeck
{
    // Keep the protocol version separate from the optional publisher's release.
    sealed partial class PluginPack
    {
        internal string Raw, Fingerprint;
        internal Version Release;
        internal PluginUpdates Updates = new PluginUpdates();
        internal bool Checking;
        string Label { get { return Release == null ? Fingerprint.Substring(0, 10) : Release.ToString(); } }
        internal object Summary { get { return new {
            name, description, capabilities, release = Label, fingerprint = Fingerprint
        }; } }
        internal object Info { get { return new {
            id, name, description, version, capabilities, enabled = Enabled,
            release = Label, fingerprint = Fingerprint, source = Updates.Source,
            autoCheck = Updates.Auto, checking = Checking, checkedAt = Updates.CheckedAt,
            updateError = Updates.Error, available = Updates.Available == null ? null : Updates.Available.Summary,
            previous = Updates.Previous == null ? null : Updates.Previous.Summary
        }; } }

        void Identify(string json, Map obj)
        {
            var release = obj.Str("release");
            if (obj.ContainsKey("release"))
            {
                Json.Require(Regex.IsMatch(release, @"\A(?:0|[1-9][0-9]{0,8})(?:\.(?:0|[1-9][0-9]{0,8})){2}\z"),
                    "插件发布版本需要使用三段数字，例如 1.0.0");
                Release = new Version(release);
            }
            Raw = json;
            // Stable across JSON formatting, property order and reordered permissions.
            var identity = Json.Encode(new { kind, id, version, release, name, description,
                capabilities = capabilities.OrderBy(c => c, StringComparer.Ordinal).ToArray(), html, css, script });
            using (var sha = SHA256.Create())
                Fingerprint = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(identity))).Replace("-", "").ToLowerInvariant();
        }

        internal PluginPack Candidate(string raw)
        {
            var next = Parse(raw);
            Json.Require(next.id == id, "主线插件标识与已安装插件不一致");
            if (Fingerprint == next.Fingerprint) return null;
            if (Release != null)
            {
                Json.Require(next.Release != null, "主线包缺少发布版本，已保留本机版本");
                Json.Require(next.Release.CompareTo(Release) != 0, "同一版本的内容有变化，请维护者递增版本号");
                Json.Require(next.Release.CompareTo(Release) > 0, "主线版本早于本机版本，已阻止降级");
            }
            return next;
        }

        internal void RestoreUpdates(Map row)
        {
            var meta = row.Child("updates");
            if (meta == null) return;
            try
            {
                var u = new PluginUpdates { Source = meta.Str("source"), CheckedAt = meta.Str("checkedAt"),
                    Auto = Object.Equals(meta.Get("autoCheck"), true), Error = meta.Str("error") };
                if (meta.Str("previous") != "")
                {
                    u.Previous = Parse(meta.Str("previous"));
                    Json.Require(u.Previous.id == id && u.Previous.Fingerprint == meta.Str("previousHash"), "回退包校验失败");
                }
                if (meta.Str("available") != "")
                {
                    u.Available = Candidate(meta.Str("available"));
                    Json.Require(u.Source != "" && u.Available != null && u.Available.Fingerprint == meta.Str("availableHash"),
                        "新版本校验失败");
                }
                Updates = u;
            }
            catch (Exception)
            {
                // A bad staged download must never make an installed plugin disappear.
                Updates = new PluginUpdates { Error = "更新记录损坏，已保留现有插件，请重新绑定更新源" };
            }
        }
    }

    sealed class PluginUpdates
    {
        internal string Source = "", CheckedAt = "", Error = "";
        internal bool Auto;
        internal PluginPack Available, Previous;
        internal PluginUpdates Copy() { return (PluginUpdates)MemberwiseClone(); }
        internal void ClearCheck() { Available = null; CheckedAt = Error = ""; }
        internal object Stored { get { return new {
            source = Source, autoCheck = Auto, checkedAt = CheckedAt, error = Error,
            previous = Previous == null ? null : Previous.Raw,
            previousHash = Previous == null ? null : Previous.Fingerprint,
            available = Available == null ? null : Available.Raw,
            availableHash = Available == null ? null : Available.Fingerprint
        }; } }

        internal bool Due(DateTime now)
        {
            DateTime last;
            if (!DateTime.TryParseExact(CheckedAt, "o", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out last))
                return true;
            return now < last || (now - last).TotalHours >= (Error == "" ? 6 : 1);
        }
    }

    sealed partial class ConsoleHost
    {
        internal Func<string,string,CancellationToken,string> PluginFetch = PluginSource.Fetch;
        Timer pluginTimer;
        int checkingPlugins;

        // One atomic file holds executable versions and metadata. User records,
        // attachments, histories and the team are never replaced during an update.
        void PersistPlugin(PluginPack pack, bool enabled, PluginUpdates updates, bool revoke)
        {
            var path = PluginFile(PluginHome(pack.id), "installed.json");
            var data = Json.Encode(new { package = pack.Raw, enabled, updates = updates.Stored });
            WritePluginFile(path, data);
            if (revoke) pack.Session = null;
            pack.Enabled = enabled;
            pack.Updates = updates;
            plugins[pack.id] = pack;
        }

        PluginPack Installed(string id)
        {
            PluginPack p;
            Json.Require(pinned != null && project == pinned, "请从绑定项目的窗口使用插件中心");
            Json.Require(plugins.TryGetValue(id, out p), "项目未安装此插件");
            return p;
        }

        void StartPluginTimer()
        {
            if (pluginTimer == null)
                pluginTimer = new Timer(_ => CheckDuePlugins(), null, 1500, 60000);
        }

        internal void CheckDuePlugins()
        {
            if (Interlocked.Exchange(ref checkingPlugins, 1) != 0) return;
            try
            {
                string[] ids;
                lock (gate) ids = plugins.Keys.ToArray();
                foreach (string id in ids)
                {
                    if (shutdown.IsCancellationRequested) break;
                    try { RefreshPlugin(id, true); }
                    catch (Exception) { lock (gate) warning = "插件自动检查未完成，请在插件中心手动检查"; }
                }
            }
            finally { Interlocked.Exchange(ref checkingPlugins, 0); }
        }

        void RefreshPlugin(string id, bool automatic)
        {
            PluginPack p;
            string repo, projectPath;
            lock (gate)
            {
                p = Installed(id);
                var u = p.Updates;
                if (automatic && (!p.Enabled || !u.Auto || p.Checking || !u.Due(DateTime.UtcNow))) return;
                Json.Require(!p.Checking, "正在检查此插件");
                Json.Require(u.Source != "", "请先绑定更新源");
                repo = u.Source;
                projectPath = pinned;
                p.Checking = true;
            }
            // No lock while Git or GitHub is running. Never follow an origin change
            // without an explicit new subscription to the new owner/repository.
            PluginPack next = null;
            string error = "";
            try
            {
                var active = PluginSource.Repository(projectPath, shutdown.Token);
                Json.Require(String.Equals(repo, active, StringComparison.OrdinalIgnoreCase),
                    "项目远端已更改，请确认并重新绑定更新源");
                var raw = PluginFetch(repo, id, shutdown.Token);
                next = p.Candidate(raw);
            }
            catch (TimeoutException) { error = "检查更新超时，请稍后重试"; }
            catch (InvalidOperationException ex) { error = Json.Clip(ex.Message, 240); }
            catch (Exception) { error = "检查失败，请核对主线包、网络和 GitHub CLI 登录状态"; }

            lock (gate)
            {
                p.Checking = false;
                PluginPack current;
                if (shutdown.IsCancellationRequested || !plugins.TryGetValue(id, out current) ||
                    current != p || p.Updates.Source != repo || (automatic && (!p.Enabled || !p.Updates.Auto))) return;
                var u = p.Updates.Copy();
                u.Available = next;
                u.Error = error;
                u.CheckedAt = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
                PersistPlugin(p, p.Enabled, u, false);
            }
        }

        string ManagePlugin(string route, Map req)
        {
            var id = req.Str("id");
            if (route == "/plugin-refresh")
            {
                RefreshPlugin(id, false);
                return "{}";
            }
            if (route == "/plugin-origin" || route == "/plugin-subscribe")
            {
                string path;
                lock (gate) { Installed(id); path = pinned; }
                var source = PluginSource.Repository(path, shutdown.Token);
                if (route == "/plugin-subscribe")
                {
                    lock (gate)
                    {
                        var p = Installed(id);
                        Json.Require(!p.Checking && pinned == path && req.Str("source") == source,
                            "更新源已变化或检查尚未完成，请重新确认");
                        var u = p.Updates.Copy();
                        if (source != u.Source) u.ClearCheck();
                        u.Source = source;
                        u.Auto = true;
                        PersistPlugin(p, p.Enabled, u, false);
                    }
                }
                return Json.Encode(new { source });
            }
            // Recheck the local remote, without downloading again. A cached candidate
            // must not follow the project to a different repository.
            string verifiedSource = null;
            if (route == "/plugin-upgrade")
            {
                string path;
                lock (gate) { Installed(id); path = pinned; }
                verifiedSource = PluginSource.Repository(path, shutdown.Token);
            }
            lock (gate)
            {
                var p = Installed(id);
                var u = p.Updates.Copy();
                if (route == "/plugin-auto")
                {
                    Json.Require(u.Source != "" && req.Get("enabled") is bool, "请先绑定更新源并指定检查偏好");
                    u.Auto = (bool)req["enabled"];
                    PersistPlugin(p, p.Enabled, u, false);
                    return "{}";
                }
                Json.Require(!Busy && !p.Checking, "请等待当前任务或检查完成");
                Json.Require(route == "/plugin-rollback" || String.Equals(u.Source, verifiedSource, StringComparison.OrdinalIgnoreCase),
                    "项目远端已更改，请重新检查并确认来源");
                var target = route == "/plugin-rollback" ? u.Previous : u.Available;
                Json.Require(target != null && p.Fingerprint == req.Str("current") &&
                    target.Fingerprint == req.Str("fingerprint"), "版本已变化，请刷新后重新确认");
                Json.Require(!target.capabilities.Except(p.capabilities).Any() ||
                    Object.Equals(req.Get("approve"), true), "请确认插件新增的权限");
                u.Previous = PluginPack.Parse(p.Raw);
                u.Available = null;
                if (route == "/plugin-rollback") u.ClearCheck();
                PersistPlugin(PluginPack.Parse(target.Raw), p.Enabled, u, true);
                return "{}";
            }
        }
    }
}
