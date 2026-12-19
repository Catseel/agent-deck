using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;

namespace AgentDeck
{
    sealed class Storage : IDisposable
    {
        public sealed class Settings
        {
            public string root = "", pending = "", error = "";
            public bool automatic = true;
            public string[] previous = new string[0];
        }

        readonly string local, config;
        readonly FileStream lease;
        public static Storage Current { get; private set; }
        public string Root { get; private set; }
        public bool Custom { get { return !Same(local, Root); } }

        static bool Same(string a, string b) { return String.Equals(a, b, StringComparison.OrdinalIgnoreCase); }
        static bool Under(string path, string parent)
        {
            return Same(path, parent) || path.StartsWith(parent + "\\", StringComparison.OrdinalIgnoreCase);
        }

        Settings Read() { return File.Exists(config) ? Json.Read<Settings>(File.ReadAllText(config)) : new Settings(); }
        public Settings Options { get { return Read(); } }

        // Multiple project windows may share a root. Migrate only before the first window opens.
        static T Serialized<T>(Func<T> fn)
        {
            using (var mutex = new Mutex(false, @"Local\AgentDeck.Storage.Change"))
            {
                try { mutex.WaitOne(); } catch (AbandonedMutexException) {}
                try { return fn(); } finally { mutex.ReleaseMutex(); }
            }
        }

        public static Storage Open(string local)
        {
            return Serialized(() => {
                Json.Require(Current == null, "数据目录已打开");
                return Current = new Storage(Path.GetFullPath(local).TrimEnd('\\'));
            });
        }

        Storage(string local)
        {
            this.local = local;
            config = Path.Combine(local, "AgentDeckStorage.json");
            var options = Read();
            Root = options.root == "" ? local : options.root;
            GeneratedFiles.Plain(Root);
            if (Custom) Json.Require(File.Exists(Path.Combine(Root, ".agentdeck")), "存储盘不可用或缺少目录标记，请重新连接");
            string file = Path.Combine(local, "AgentDeckStorage.lock");
            if (!File.Exists(file)) File.WriteAllText(file, "");
            if (!String.IsNullOrEmpty(options.pending))
            {
                FileStream exclusive = null;
                try { exclusive = File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None); }
                catch (IOException) { /* Another window still owns the existing location. */ }
                if (exclusive != null) using (exclusive)
                {
                    var target = options.pending;
                    try
                    {
                        Validate(target, "");
                        Migrate(target);
                        options.previous = options.previous.Concat(new[] { Root }).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                        options.root = target;
                        options.error = "";
                    }
                    catch (Exception ex) { options.error = "未切换数据目录，仍使用原位置 · " + Json.Clip(ex.Message, 300); }
                    options.pending = "";
                    Json.Save(config, options);
                    Root = options.root == "" ? local : options.root;
                }
            }
            lease = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        }

        void Validate(string target, string project)
        {
            Json.Require(Regex.IsMatch(target, @"\A[A-Za-z]:\\.+") && !target.Substring(2).Contains(":")
                && new DriveInfo(Path.GetPathRoot(target)).DriveType == DriveType.Fixed, "请选择本机固定磁盘上的专用空目录");
            Json.Require(!Under(target, local) && !Under(local, target) && !Under(target, Root) && !Under(Root, target)
                && (String.IsNullOrEmpty(project) || (!Under(target, project) && !Under(project, target))), "数据目录不能与项目或现有数据目录重叠");
            var dir = new DirectoryInfo(target);
            for (var p = dir; p != null; p = p.Parent)
            {
                if (!p.Exists) continue;
                Json.Require((p.Attributes & FileAttributes.ReparsePoint) == 0 && !Directory.Exists(Path.Combine(p.FullName, ".git"))
                    && !File.Exists(Path.Combine(p.FullName, ".git")), "数据目录不能位于链接或 Git 仓库中");
            }
            Json.Require(!File.Exists(target) && (!dir.Exists || !dir.EnumerateFileSystemInfos().Any()), "请选择全新或空的专用目录");
        }

        public void Save(string requested, string project, bool automatic)
        {
            Serialized(() => {
                var settings = Read();
                var path = requested.Trim().Trim('"').Replace('/', '\\').TrimEnd('\\');
                Json.Require(Regex.IsMatch(path, @"\A[A-Za-z]:\\.+"), "请填写本机绝对路径");
                path = Path.GetFullPath(path).TrimEnd('\\');
                if (!Same(path, Root)) Validate(path, project);
                settings.pending = Same(path, Root) ? "" : path;
                settings.automatic = automatic;
                settings.error = "";
                Json.Save(config, settings);
                return true;
            });
        }

        static void Copy(string source, string target)
        {
            if (!Directory.Exists(source)) return;
            GeneratedFiles.Plain(source);
            Directory.CreateDirectory(target);
            foreach (var file in new DirectoryInfo(source).EnumerateFileSystemInfos())
            {
                Json.Require((file.Attributes & FileAttributes.ReparsePoint) == 0, "不能迁移链接 " + file.Name);
                var dest = Path.Combine(target, file.Name);
                if (file is DirectoryInfo) Copy(file.FullName, dest);
                else File.Copy(file.FullName, dest);
            }
        }

        void CopyProfile(string from, string to, string target)
        {
            if (!Directory.Exists(from)) return;
            GeneratedFiles.Plain(from);
            Directory.CreateDirectory(to);
            foreach (var file in new DirectoryInfo(from).EnumerateFiles("*.json"))
            {
                Json.Require((file.Attributes & FileAttributes.ReparsePoint) == 0, "配置文件不能是链接");
                file.CopyTo(Path.Combine(to, file.Name));
            }
            foreach (var name in new[] { "history", "recovery", "replies", "usage", "backups" })
                Copy(Path.Combine(from, name), Path.Combine(to, name));
            var env = Path.Combine(from, "env");
            if (!Directory.Exists(env)) return;
            GeneratedFiles.Plain(env);
            foreach (var folder in Directory.EnumerateDirectories(env))
            {
                var key = Path.GetFileName(folder);
                if (!Regex.IsMatch(key, @"\A[A-F0-9]{16}\z")) continue;
                GeneratedFiles.Plain(folder);
                var file = Path.Combine(folder, "state.json");
                if (!File.Exists(file)) continue;
                var state = Json.Read<SetupState>(File.ReadAllText(file));
                var dest = Path.Combine(to, "env", key);
                Directory.CreateDirectory(dest);
                if (state.status == "ready")
                {
                    if (state.sdk != null)
                    {
                        var old = Path.Combine(Root, "AgentDeckTools", "dotnet-10");
                        if (Same(state.dotnetRoot, old)) state.dotnetRoot = Path.Combine(target, "AgentDeckTools", "dotnet-10");
                        var packages = Path.Combine(target, "nuget", "packages");
                        Directory.CreateDirectory(packages);
                        foreach (var pkg in state.packages)
                        {
                            Json.Require(Regex.IsMatch(pkg, @"\A[\w.-]+/[\w.+-]+\z") && !pkg.Contains(".."), "无效的包名");
                            var destPkg = Path.Combine(packages, pkg);
                            if (!Directory.Exists(destPkg)) Copy(Path.Combine(state.nuget, pkg), destPkg);
                        }
                        state.nuget = packages;
                    }
                    if (state.frontend != null)
                    {
                        state.bin = Path.Combine(dest, "bin");
                        EnvironmentTools.Launcher(state.bin);
                        state.modules = null;
                        state.storeOnly = true;
                        if (state.cli != null && Under(state.cli, Path.Combine(Root, "AgentDeckTools")))
                            state.cli = Path.Combine(target, state.cli.Substring(Root.Length + 1));
                        else if (Regex.IsMatch(state.pnpm ?? "", @"\A\d+\.\d+\.\d+\z"))
                        {
                            var npm = Path.Combine(local, "pnpm", ".tools", "pnpm", state.pnpm, @"node_modules\pnpm");
                            // Corepack/pnpm-managed versions may be junctions. Keep the system CLI in place.
                            var versionDir = Path.Combine(local, "pnpm", ".tools", "pnpm", state.pnpm);
                            if (Same(state.cli, Path.Combine(npm, @"bin\pnpm.cjs")) && File.Exists(state.cli)
                                && (File.GetAttributes(versionDir) & FileAttributes.ReparsePoint) == 0)
                            {
                                var tool = Path.Combine(target, "AgentDeckTools", "pnpm", state.pnpm, @"node_modules\pnpm");
                                if (!Directory.Exists(tool)) Copy(npm, tool);
                                state.cli = Path.Combine(tool, @"bin\pnpm.cjs");
                            }
                        }
                    }
                }
                Json.Save(Path.Combine(dest, "state.json"), state);
            }
        }

        void Migrate(string target)
        {
            Directory.CreateDirectory(target);
            GeneratedFiles.Plain(target);
            Copy(Path.Combine(Root, "AgentDeckTools"), Path.Combine(target, "AgentDeckTools"));
            // pnpm's projects/ contains junctions to old checkouts, not package data.
            var store = Path.Combine(Root, "pnpm", "store");
            if (Directory.Exists(store))
            {
                GeneratedFiles.Plain(store);
                foreach (var version in Directory.EnumerateDirectories(store))
                {
                    var tag = Path.GetFileName(version);
                    if (!Regex.IsMatch(tag, @"\Av\d+\z")) continue;
                    foreach (var part in new[] { "files", "index" })
                        Copy(Path.Combine(version, part), Path.Combine(target, "pnpm", "store", tag, part));
                }
            }
            foreach (var app in new[] { "AgentDeckStudio", "AgentDeckStudioWeb" })
            {
                var from = Path.Combine(Root, app);
                var to = Path.Combine(target, app);
                CopyProfile(from, to, target);
                var projects = Path.Combine(from, "projects");
                if (!Directory.Exists(projects)) continue;
                GeneratedFiles.Plain(projects);
                foreach (var profile in Directory.EnumerateDirectories(projects))
                {
                    var name = Path.GetFileName(profile);
                    if (Regex.IsMatch(name, @"\A[A-F0-9]{32}\z"))
                        CopyProfile(profile, Path.Combine(to, "projects", name), target);
                }
            }
            File.WriteAllText(Path.Combine(target, ".agentdeck"), "Agent Deck");
        }

        public IEnumerable<string> Homes(string home)
        {
            yield return home;
            if (Same(home, Root) || !Under(home, Root)) yield break;
            var suffix = home.Substring(Root.Length + 1);
            foreach (var old in Read().previous) yield return Path.Combine(old, suffix);
            yield return Path.Combine(local, "AgentDeckDesktop");
            yield return Path.Combine(local, "AgentDeck");
        }

        public void Dispose()
        {
            lease.Dispose();
            Current = null;
        }
    }
}
