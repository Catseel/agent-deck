using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace AgentDeck
{
    sealed class EnvironmentTools
    {
        readonly SetupState s;
        readonly string root, project;
        string node;
        readonly Action<string> log;
        readonly CancellationToken token;
        readonly string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string shared { get { return Storage.Current == null ? local : Storage.Current.Root; } }
        readonly Dictionary<string,string> variables = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);

        public EnvironmentTools(SetupState state, string directory, Action<string> progress, CancellationToken cancel, string projectRoot = null)
        {
            s = state;
            root = directory;
            project = projectRoot;
            log = progress;
            token = cancel;
        }

        string Run(string cwd, string exe, params string[] args)
        {
            token.ThrowIfCancellationRequested();
            using (var p = Processes.StartWith(variables, exe, cwd, args))
            using (token.Register(() => Processes.Kill(p)))
            {
                p.StandardInput.Close();
                var output = p.StandardOutput.ReadToEndAsync();
                var error = p.StandardError.ReadToEndAsync();
                if (!p.WaitForExit(600000)) { Processes.Kill(p); throw new TimeoutException("依赖准备超时，请检查网络或本机缓存"); }
                token.ThrowIfCancellationRequested();
                if (p.ExitCode != 0)
                {
                    var reason = (error.Result + "\n" + output.Result).Split('\n')
                        .FirstOrDefault(x => Regex.IsMatch(x, "error|错误|ERR_|失败", RegexOptions.IgnoreCase)) ?? "请检查版本、缓存和网络";
                    reason = Regex.Replace(reason, @"https?://\S+|(?i)(token|password|secret|key)\s*[:=]\s*\S+", "[隐藏]");
                    throw new InvalidOperationException(Path.GetFileName(exe) + " 退出码 " + p.ExitCode + " · " + Json.Clip(reason, 260));
                }
                return output.Result.Trim();
            }
        }

        internal static bool CacheIntact(SetupState state, string source, string local, string projectRoot = null)
        {
            if (state.projects.Length != 0 && state.sdk == null) return false;
            if (state.sdk != null)
            {
                var choices = new List<string> { Path.Combine(local, "AgentDeckTools", "dotnet-10"),
                    Environment.GetEnvironmentVariable("DOTNET_ROOT"), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet") };
                try { choices.Add(Path.GetDirectoryName(Processes.Find("dotnet.exe"))); } catch (FileNotFoundException) {}
                if (!choices.Contains(state.dotnetRoot, StringComparer.OrdinalIgnoreCase) || String.IsNullOrEmpty(state.dotnetRoot)
                    || !Regex.IsMatch(state.sdk, @"\A10\.0\.\d+\z") || !File.Exists(Path.Combine(state.dotnetRoot, "sdk", state.sdk, "MSBuild.dll"))
                    || !Directory.Exists(state.nuget) || state.packages.Any(p => p.Contains("..") || Path.IsPathRooted(p)
                        || !File.Exists(Path.Combine(state.nuget, p, ".nupkg.metadata")))) return false;
            }
            else if (state.dotnetRoot != null) return false;
            if (state.frontend == null) return state.bin == null && state.cli == null;
            if ((state.frontend != "." && state.frontend != "frontend") ||
                !Regex.IsMatch(state.pnpm ?? "", @"\A\d+\.\d+\.\d+\z")) return false;
            return ProjectScan.PnpmCandidates(state.pnpm, local, projectRoot).Contains(state.cli, StringComparer.OrdinalIgnoreCase)
                && !String.IsNullOrEmpty(state.bin) && Path.GetFullPath(state.bin).StartsWith(source + "\\", StringComparison.OrdinalIgnoreCase)
                && File.Exists(Path.Combine(state.bin, "pnpm.cmd")) && (state.storeOnly ? Directory.Exists(Path.Combine(local, "pnpm", "store")) :
                    Directory.Exists(state.modules) && state.commands.All(x => File.Exists(Path.Combine(state.modules, ".bin", x + ".cmd"))));
        }

        // Older profiles recorded top-level test assets only. Locally cached SDK/design
        // packages of referenced projects can seed the new store without another download.
        string[] LocalFeeds()
        {
            var sources = new List<string> { s.nuget };
            var storage = Storage.Current;
            if (storage != null && storage.Custom)
            {
                foreach (var old in storage.Options.previous)
                    sources.Add(Path.Combine(old, "nuget", "packages"));
                sources.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages"));
            }
            return sources.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }

        void Variables()
        {
            var path = new List<string>();
            if (Storage.Current != null && Storage.Current.Custom)
            {
                var temp = Path.Combine(shared, "temp");
                Directory.CreateDirectory(temp);
                variables["TEMP"] = variables["TMP"] = temp;
                variables["npm_config_cache"] = Path.Combine(shared, "npm-cache");
                variables["npm_config_store_dir"] = Path.Combine(shared, "pnpm", "store");
                variables["DOTNET_CLI_HOME"] = Path.Combine(shared, "cli");
            }
            if (s.dotnetRoot != null)
            {
                path.Add(s.dotnetRoot);
                variables["DOTNET_ROOT"] = s.dotnetRoot;
                variables["DOTNET_ROOT_X64"] = s.dotnetRoot;
                variables["DOTNET_NOLOGO"] = "1";
                variables["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
                variables["DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE"] = "true";
                // Windows sandboxed MSBuild workers cannot always establish their IPC channels.
                // Keep project builds in-process. Agent-level parallelism stays independent.
                variables["BuildInParallel"] = "false";
                variables["RestoreBuildInParallel"] = "false";
                variables["MSBUILDDISABLENODEREUSE"] = "1";
                variables["MSBUILDUSESERVER"] = "0";
                variables["UseSharedCompilation"] = "false";
                variables["NUGET_PACKAGES"] = s.nuget;
                if (s.offline) variables["RestoreSources"] = String.Join(";", LocalFeeds());
            }
            if (s.bin != null)
            {
                path.Add(s.bin);
                variables["npm_config_manage_package_manager_versions"] = "false";
            }
            if (node != null)
            {
                path.Add(Path.GetDirectoryName(node));
                variables["AGENTDECK_NODE"] = node;
            }
            path.Add(Environment.GetEnvironmentVariable("PATH"));
            variables["PATH"] = String.Join(";", path);
        }

        bool HasSdk(string dir)
        {
            return !String.IsNullOrEmpty(dir) && File.Exists(Path.Combine(dir, "dotnet.exe"))
                && Directory.Exists(Path.Combine(dir, "sdk"))
                && Directory.EnumerateDirectories(Path.Combine(dir, "sdk"), "10.*").Any(x => File.Exists(Path.Combine(x, "MSBuild.dll")));
        }

        void Sdk()
        {
            var target = Path.Combine(shared, "AgentDeckTools", "dotnet-10");
            var choices = new List<string> { target, Environment.GetEnvironmentVariable("DOTNET_ROOT"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet") };
            try { choices.Add(Path.GetDirectoryName(Processes.Find("dotnet.exe"))); }
            catch (FileNotFoundException) {}
            s.dotnetRoot = choices.FirstOrDefault(HasSdk);
            if (s.dotnetRoot != null) return;
            log("正在获取微软 .NET 10 SDK，并校验 SHA-512");
            var stage = target + "-" + Guid.NewGuid().ToString("N").Substring(0, 6);
            Directory.CreateDirectory(stage);
            string zip = stage + ".zip";
            using (var web = new WebClient())
            using (token.Register(web.CancelAsync))
            {
                web.Encoding = Encoding.UTF8;
                var index = Json.Read<Map>(web.DownloadStringTaskAsync(
                    "https://dotnetcli.blob.core.windows.net/dotnet/release-metadata/10.0/releases.json").GetAwaiter().GetResult());
                var latest = index.Str("latest-sdk");
                Json.Require(Regex.IsMatch(latest, @"^10\.0\.\d+$"), "无法确定稳定版 .NET 10 SDK");
                var sdk = ((System.Collections.IEnumerable)index["releases"]).Cast<Map>().Select(x => x.Child("sdk")).First(x => x.Str("version") == latest);
                var entry = ((System.Collections.IEnumerable)sdk["files"]).Cast<Map>().Single(x => x.Str("rid") == "win-x64" && x.Str("url").EndsWith(".zip"));
                var uri = new Uri(entry.Str("url"));
                Json.Require(uri.Scheme == "https" && (uri.Host == "builds.dotnet.microsoft.com" ||
                    uri.Host == "dotnetcli.blob.core.windows.net"), "SDK 来源无效");
                token.ThrowIfCancellationRequested();
                web.DownloadFileTaskAsync(uri, zip).GetAwaiter().GetResult();
                using (var sha = SHA512.Create())
                using (var stream = File.OpenRead(zip))
                    Json.Require(String.Equals(entry.Str("hash"), BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", ""),
                        StringComparison.OrdinalIgnoreCase), ".NET SDK 下载校验失败");
                token.ThrowIfCancellationRequested();
                ZipFile.ExtractToDirectory(zip, stage);
                Json.Require(HasSdk(stage), "SDK 文件不完整");
                if (!HasSdk(target)) Directory.Move(stage, target);
                File.Delete(zip);
            }
            s.dotnetRoot = target;
        }

        void Restore(string source)
        {
            log("检查 .NET 10 SDK 与 NuGet 缓存");
            Sdk();
            s.nuget = Storage.Current != null && Storage.Current.Custom ? Path.Combine(shared, "nuget", "packages") :
                Environment.GetEnvironmentVariable("NUGET_PACKAGES");
            if (String.IsNullOrEmpty(s.nuget)) s.nuget = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
            s.nuget = Path.GetFullPath(s.nuget);
            Variables();
            variables["DOTNET_CLI_HOME"] = Path.Combine(root, "cli");
            var exe = Path.Combine(s.dotnetRoot, "dotnet.exe");
            var version = Run(source, exe, "--version").Split('\n').Last().Trim();
            Json.Require(version.StartsWith("10."), "未选中 .NET 10 SDK，请检查 global.json");
            s.sdk = version;
            var feeds = LocalFeeds();
            bool offline = feeds.Length > 0;
            foreach (var project in s.projects)
            {
                log("还原 " + Path.GetFileName(project) + " · .NET " + version);
                var args = new List<string> { "restore", Path.GetFullPath(Path.Combine(source, project)), "--disable-build-servers", "--verbosity", "quiet" };
                if (offline)
                {
                    try { Run(source, exe, args.Concat(feeds.SelectMany(feed => new[] { "--source", feed })).ToArray()); continue; }
                    catch (InvalidOperationException) { log("NuGet 缓存不全，尝试按仓库配置补齐"); offline = false; }
                }
                Run(source, exe, args.ToArray());
            }
            s.offline = offline;
            CapturePackages(source);
        }

        internal void CapturePackages(string source)
        {
            // Capture only restore receipts, never a machine-specific obj tree or build outputs.
            var packages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var manifests = Processes.Git(source, token, "ls-files", "-z", "--", "*.csproj")
                .Split(new[] { '\0' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var project in manifests.Union(s.projects, StringComparer.OrdinalIgnoreCase))
            {
                string assets = Path.Combine(source, Path.GetDirectoryName(project), "obj", "project.assets.json");
                if (!File.Exists(assets)) continue;
                var libraries = Json.Read<Map>(File.ReadAllText(assets)).Child("libraries");
                if (libraries == null) continue;
                foreach (var lib in libraries.Values.OfType<Map>().Where(x => x.Str("type") == "package"))
                {
                    var name = lib.Str("path");
                    if (Regex.IsMatch(name, @"\A[\w.-]+/[\w.+-]+\z") && !name.Contains("..")
                        && File.Exists(Path.Combine(s.nuget, name, ".nupkg.metadata"))) packages.Add(name);
                }
            }
            s.packages = packages.ToArray();
        }

        bool Matches(string exe, string version, params string[] args)
        {
            try { return Run(root, exe, args) == version; }
            catch (InvalidOperationException) { return false; }
            catch (System.ComponentModel.Win32Exception) { return false; }
        }

        string SelectNode(string requirement)
        {
            foreach (var candidate in ProjectScan.NodeCandidates(shared, project))
            {
                string version;
                try { version = Run(root, candidate, "--version"); }
                catch (InvalidOperationException) { continue; }
                catch (System.ComponentModel.Win32Exception) { continue; }
                if (!Regex.IsMatch(version, @"^v\d+\.\d+\.\d+$") ||
                    ProjectScan.MatchesNode(version.Substring(1), requirement) == false) continue;
                s.node = version;
                return candidate;
            }
            Json.Require(ProjectScan.MatchesNode(PortableNode.Version, requirement) != false,
                "本机和可下载的 Node.js 版本均不满足项目要求 " + requirement);
            var installed = PortableNode.Ensure(shared, token, log);
            s.node = "v" + PortableNode.Version;
            Json.Require(Matches(installed, s.node, "--version"), "Node.js 安装后版本校验失败");
            return installed;
        }

        string Pnpm(string version)
        {
            foreach (var path in ProjectScan.PnpmCandidates(version, shared, project))
                if (Matches(node, version, path, "--version")) return path;

            var tools = Path.Combine(shared, "AgentDeckTools", "pnpm", version);
            var installer = node;
            const string npmCli = @"node_modules\npm\bin\npm-cli.js";
            if (!File.Exists(Path.Combine(Path.GetDirectoryName(installer), npmCli)))
                installer = PortableNode.Ensure(shared, token, log);
            var npm = Path.Combine(Path.GetDirectoryName(installer), npmCli);
            log("从 npm 获取项目指定的 pnpm " + version);
            Directory.CreateDirectory(tools);
            Run(root, installer, npm, "install", "--prefix", tools, "--no-fund", "--no-audit", "--ignore-scripts", "--prefer-offline", "pnpm@" + version);
            var result = Path.Combine(tools, @"node_modules\pnpm\bin\pnpm.cjs");
            Json.Require(Matches(node, version, result, "--version"), "pnpm 版本校验失败，请核对 Node.js 与 pnpm 的兼容性");
            return result;
        }

        internal static void Launcher(string bin)
        {
            Directory.CreateDirectory(bin);
            File.WriteAllText(Path.Combine(bin, "pnpm.cmd"), "@echo off\r\nnode \"%AGENTDECK_PNPM%\" %*\r\n", Encoding.ASCII);
        }

        void Frontend(string source)
        {
            var dir = Path.Combine(source, s.frontend);
            var pkg = Json.Read<Map>(File.ReadAllText(Path.Combine(dir, "package.json")));
            var match = Regex.Match(pkg.Str("packageManager"), @"\Apnpm@(\d+\.\d+\.\d+)(?:\+sha\d+\.[a-fA-F0-9]+)?\z");
            Json.Require(match.Success, "请在 package.json 的 packageManager 固定 pnpm 版本");
            s.pnpm = match.Groups[1].Value;
            log("检查 Node.js 和项目指定的 pnpm " + s.pnpm);
            node = SelectNode(pkg.Child("engines").Str("node"));
            var slot = Path.Combine(root, "p-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            s.bin = Path.Combine(slot, "bin");
            Directory.CreateDirectory(s.bin);
            Variables();
            var cli = Pnpm(s.pnpm);
            Launcher(s.bin);
            s.cli = cli;
            log("版本已验证 · Node " + s.node + " · pnpm " + s.pnpm);
            var dep = Path.Combine(slot, "deps");
            Directory.CreateDirectory(dep);
            foreach (var name in new[] { "package.json", "pnpm-lock.yaml", "pnpm-workspace.yaml" })
            {
                var original = Path.Combine(dir, name);
                if (File.Exists(original)) File.Copy(original, Path.Combine(dep, name));
            }
            try { PrepareTools(dep, node, cli, pkg); }
            finally
            {
                if (Directory.Exists(Path.Combine(dep, "node_modules"))) GeneratedFiles.Remove(dep, "node_modules");
            }
            s.storeOnly = true;
            s.modules = null;
        }

        void PrepareTools(string dep, string node, string cli, Map pkg)
        {
            var args = InstallArgs(cli);
            try { Run(dep, node, args.Concat(new[] { "--offline" }).ToArray()); }
            catch (InvalidOperationException)
            {
                log("锁定依赖在本地不完整，正在下载缺失的包");
                Run(dep, node, args.Concat(new[] { "--prefer-offline" }).ToArray());
            }
            s.modules = Path.Combine(dep, "node_modules");
            Json.Require(Directory.Exists(s.modules), "pnpm 未生成 node_modules");
            var tools = new List<string>();
            foreach (string tool in new[] { "vitest", "vue-tsc", "vite" })
                if (pkg.Child("devDependencies").Get(tool) != null || pkg.Child("dependencies").Get(tool) != null)
                {
                    Json.Require(File.Exists(Path.Combine(s.modules, ".bin", tool + ".cmd")), "缺少 " + tool);
                    tools.Add(tool);
                }
            s.commands = tools.ToArray();
            VerifyTools(dep, node);
            log(s.commands.Length == 0 ? "已准备前端依赖" : "已准备前端依赖 " + String.Join("、", s.commands));
        }

        string[] InstallArgs(string cli)
        {
            return new[] { cli, "install", "--ignore-scripts", "--ignore-pnpmfile", "--frozen-lockfile",
                "--reporter=append-only", "--package-import-method=copy", "--store-dir", Path.Combine(shared, "pnpm", "store") };
        }

        void VerifyTools(string path, string node)
        {
            foreach (string command in s.commands)
            {
                var entry = command == "vitest" ? "vitest.mjs" : "bin/" + command + ".js";
                Run(path, node, Path.Combine(path, "node_modules", command, entry), "--version");
            }
        }

        // Never share a writable node_modules or directory links between worktrees.
        // In particular git worktree remove can descend into Windows junctions.
        public Dictionary<string,string> Attach(string path, bool check, bool preparing = false)
        {
            if (s.frontend != null)
            {
                node = ProjectScan.NodeCandidates(shared, project).FirstOrDefault(x => Matches(x, s.node, "--version"));
                Json.Require(node != null, "已配置的 Node.js 不可用，请重新安装环境");
                Json.Require(ProjectScan.PnpmCandidates(s.pnpm, shared, project).Contains(s.cli, StringComparer.OrdinalIgnoreCase),
                    "已配置的 pnpm 不可用，请重新安装环境");
            }
            Variables();
            if (s.sdk != null)
            {
                Json.Require(HasSdk(s.dotnetRoot) && Directory.Exists(s.nuget), "SDK 或 NuGet 缓存缺失，请重新初始化");
                if (check) Json.Require(s.packages.All(x => File.Exists(Path.Combine(s.nuget, x, ".nupkg.metadata"))),
                    "NuGet 缓存不完整，请修复依赖");
                if (check) Json.Require(Run(path, Path.Combine(s.dotnetRoot, "dotnet.exe"), "--version").Split('\n').Last().Trim() == s.sdk,
                    "SDK 版本已经变化，请重新初始化");
            }
            if (s.frontend != null)
            {
                variables["AGENTDECK_PNPM"] = s.cli;
                Json.Require(File.Exists(s.cli) && File.Exists(Path.Combine(s.bin, "pnpm.cmd")) && (s.storeOnly ? Directory.Exists(Path.Combine(shared, "pnpm", "store")) :
                    Directory.Exists(s.modules) && s.commands.All(x => File.Exists(Path.Combine(s.modules, ".bin", x + ".cmd")))),
                    "pnpm 或前端依赖缺失，请重新初始化");
                if (check) Json.Require(Run(root, node, s.cli, "--version") == s.pnpm,
                    "Node 或 pnpm 版本已变化，请重新初始化");
                if (preparing) return variables;
                Json.Require(s.frontend == "." || s.frontend == "frontend", "前端位置无效");
                var target = Path.GetFullPath(Path.Combine(path, s.frontend, "node_modules"));
                Json.Require((File.GetAttributes(Path.GetDirectoryName(target)) & FileAttributes.ReparsePoint) == 0,
                    "无法在链接目录中挂载项目环境");
                Json.Require(!Directory.Exists(target) && !File.Exists(target), "依赖目标已存在，未覆盖现有文件");
                var front = Path.GetDirectoryName(target);
                Run(front, node, InstallArgs(s.cli).Concat(new[] { "--offline" }).ToArray());
                Json.Require(s.commands.All(x => File.Exists(Path.Combine(target, ".bin", x + ".cmd"))), "离线依赖不完整，请重新初始化");
                Json.Require(Processes.Git(path, token, "status", "--porcelain", "--untracked-files=normal", "--", target).Length == 0,
                    "请先在仓库 .gitignore 排除 node_modules，避免把依赖提交到任务补丁");
            }
            return variables;
        }

        public void Prepare(string source, bool npmMirror = false)
        {
            if (s.frontend != null)
            {
                if (npmMirror)
                {
                    log("本次前端安装使用 registry.npmmirror.com，系统配置不变");
                    variables["npm_config_registry"] = "https://registry.npmmirror.com/";
                }
                try { Frontend(source); }
                finally { variables.Remove("npm_config_registry"); }
            }
            if (s.projects.Length != 0) Restore(source);
            log("验证隔离工作区、工具版本与依赖");
            Attach(source, true, true);
        }
    }
}
