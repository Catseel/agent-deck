using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace AgentDeck
{
    public sealed class ScanItem
    {
        public string name, status, version, detail, action;
    }

    // Offline inventory only. Never run an executable, read Git config, or evaluate build scripts.
    public sealed class ProjectScan
    {
        public string path, checkedAt;
        public bool git, truncated;
        public string[] manifests;
        public readonly List<ScanItem> items = new List<ScanItem>();

        static readonly HashSet<string> Ignore = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            "node_modules", "dist", "build", "target", "bin", "obj", "vendor", "coverage", "artifacts",
            "venv", "__pycache__", "miniprogram_npm", "out", "packages-cache", "Pods"
        };
        static readonly HashSet<string> Known = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            "package.json", "package-lock.json", "pnpm-lock.yaml", "pnpm-workspace.yaml", "yarn.lock", "bun.lock",
            "bun.lockb", ".nvmrc", ".node-version", "project.config.json", "project.swan.json", "mini.project.json",
            "global.json", "Directory.Build.props", "pyproject.toml", "requirements.txt", "uv.lock", "poetry.lock",
            "Pipfile", "setup.py", "environment.yml", "go.mod", "go.work", "Cargo.toml", "pom.xml",
            "build.gradle", "build.gradle.kts", "settings.gradle", "settings.gradle.kts", "CMakeLists.txt",
            "Dockerfile", "docker-compose.yml", "docker-compose.yaml", "compose.yaml", "compose.yml", "composer.json",
            "Gemfile", "pubspec.yaml"
        };
        static readonly HashSet<string> DotnetExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            ".csproj", ".vbproj", ".fsproj", ".sln", ".slnx"
        };

        readonly CancellationToken cancel;
        readonly List<string> bins = new List<string>();
        readonly Dictionary<string, List<string>> matches = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        readonly string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string storageRoot;
        long bytesLeft = 4 * 1024 * 1024;
        bool malformed, csharp;

        readonly ToolSearch search;

        ProjectScan(string root, CancellationToken token, string dataRoot, Func<string, EnvironmentVariableTarget, string> environment)
        {
            path = root;
            cancel = token;
            storageRoot = dataRoot ?? local;
            search = new ToolSearch(storageRoot, path, environment);
            bins.AddRange(search.Directories("PATH", "", true));
        }

        public static ProjectScan Inspect(string path, CancellationToken token, string dataRoot = null)
        {
            return Inspect(path, token, dataRoot, null);
        }

        internal static ProjectScan Inspect(string path, CancellationToken token, string dataRoot, Func<string, EnvironmentVariableTarget, string> environment)
        {
            token.ThrowIfCancellationRequested();
            if (String.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
                throw new DirectoryNotFoundException("项目目录不存在或不可访问，请重新选择。");
            var scan = new ProjectScan(new DirectoryInfo(path).FullName, token, dataRoot, environment);
            scan.Walk();
            scan.Summarize();
            scan.checkedAt = DateTime.Now.ToString("o");
            return scan;
        }

        static bool NotLinked(string file)
        {
            try { return (File.GetAttributes(file) & FileAttributes.ReparsePoint) == 0; }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        // Breadth first, so deep dependencies cannot crowd out workspace root manifests.
        void Walk()
        {
            var queue = new Queue<string>();
            var list = new List<string>();
            queue.Enqueue(path);
            var prefix = path.TrimEnd('\\') + "\\";
            int entries = 0, directories = 1;
            while (queue.Count > 0)
            {
                var dir = queue.Dequeue();
                try
                {
                    foreach (var entry in new DirectoryInfo(dir).EnumerateFileSystemInfos())
                    {
                        cancel.ThrowIfCancellationRequested();
                        if (++entries > 16000 || list.Count >= 256) { truncated = true; queue.Clear(); break; }
                        if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                        string name = entry.Name;
                        if (dir == path && name.Equals(".git", StringComparison.OrdinalIgnoreCase)) git = true;
                        var relative = entry.FullName.Substring(prefix.Length).Replace('\\', '/');
                        if ((entry.Attributes & FileAttributes.Directory) != 0)
                        {
                            if (name.StartsWith(".") || Ignore.Contains(name)) continue;
                            if (++directories > 800 || relative.Count(c => c == '/') >= 6) { truncated = true; continue; }
                            queue.Enqueue(entry.FullName);
                        }
                        else if (entry.Extension.Equals(".cs", StringComparison.OrdinalIgnoreCase)) csharp = true;
                        else if (Known.Contains(name) || DotnetExtensions.Contains(entry.Extension))
                        {
                            list.Add(relative);
                            if (!matches.ContainsKey(name)) matches[name] = new List<string>();
                            matches[name].Add(entry.FullName);
                        }
                    }
                }
                catch (IOException) { truncated = true; }
                catch (UnauthorizedAccessException) { truncated = true; }
            }
            manifests = list.ToArray();
        }

        IEnumerable<string> Files(string name)
        {
            List<string> files;
            return matches.TryGetValue(name, out files) ? files : Enumerable.Empty<string>();
        }
        bool Has(params string[] names) { return names.Any(matches.ContainsKey); }
        string Read(string file)
        {
            cancel.ThrowIfCancellationRequested();
            if (file == null) return "";
            try
            {
                if (!NotLinked(file)) { truncated = true; return ""; }
                using (var reader = File.OpenText(file))
                {
                    long size = reader.BaseStream.Length;
                    if (size > 262144 || size > bytesLeft) { truncated = true; return ""; }
                    bytesLeft -= size;
                    var buffer = new char[(int)size];
                    return new string(buffer, 0, reader.ReadBlock(buffer, 0, buffer.Length));
                }
            }
            catch (IOException) { truncated = true; }
            catch (UnauthorizedAccessException) { truncated = true; }
            return "";
        }

        Map Parse(string file)
        {
            try
            {
                var json = new JavaScriptSerializer { RecursionLimit = 32, MaxJsonLength = 262144 };
                var data = json.DeserializeObject(Read(file)) as Map;
                if (data != null) return data;
            }
            catch (ArgumentException) {}
            catch (InvalidOperationException) {}
            malformed = true;
            return new Map();
        }
        static string Field(Map source, string key)
        {
            object value;
            if (source == null || !source.TryGetValue(key, out value)) return "";
            var text = (value as string ?? "").Trim();
            return Regex.IsMatch(text, @"\A[0-9a-zA-Z@~+*^.|<>= -]{1,96}\z") ? text : "";
        }
        static string VersionOf(string file)
        {
            if (file == null) return "";
            try
            {
                string value = FileVersionInfo.GetVersionInfo(file).ProductVersion ?? "";
                return Regex.Match(value, @"\d+(?:\.\d+){1,3}").Value;
            }
            catch (IOException) {}
            catch (UnauthorizedAccessException) {}
            catch (System.ComponentModel.Win32Exception) {}
            return "";
        }

        // Both the read-only inventory and the installer look in the same places. In particular,
        // a desktop process can outlive a change to the user's PATH or PNPM_HOME.
        sealed class ToolSearch
        {
            readonly Func<string, EnvironmentVariableTarget, string> read;
            readonly string project, tools, sharedPnpm;
            const string SemVer = @"\A[0-9]{1,6}\.[0-9]{1,6}\.[0-9]{1,6}\z";

            internal ToolSearch(string dataRoot, string projectRoot = null,
                Func<string, EnvironmentVariableTarget, string> environment = null)
            {
                project = projectRoot == null ? null : Path.GetFullPath(projectRoot).TrimEnd('\\') + "\\";
                read = environment ?? ReadSetting;
                tools = Local(dataRoot, "AgentDeckTools");
                sharedPnpm = Local(dataRoot, "pnpm");
            }

            static string ReadSetting(string name, EnvironmentVariableTarget scope)
            {
                var value = Environment.GetEnvironmentVariable(name, scope);
                if (scope != EnvironmentVariableTarget.Process || !String.IsNullOrWhiteSpace(value)) return value;
                if (name == "APPDATA") return Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
                if (name == "LOCALAPPDATA") return Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (name == "ProgramFiles") return Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
                return value;
            }

            bool InProject(string path)
            {
                return project != null && path.StartsWith(project, StringComparison.OrdinalIgnoreCase);
            }

            bool ToolFile(string path)
            {
                return !InProject(path) && File.Exists(path) && NotLinked(path);
            }

            string Local(string value, string suffix)
            {
                if (String.IsNullOrWhiteSpace(value)) return null;
                var dir = Environment.ExpandEnvironmentVariables(value.Trim().Trim('"'));
                if (!Regex.IsMatch(dir, @"^[a-zA-Z]:[\\/]") || dir.IndexOfAny(Path.GetInvalidPathChars()) >= 0 ||
                    dir.IndexOf(':', 2) >= 0 || dir.IndexOfAny(new[] { '*', '?' }) >= 0) return null;
                try
                {
                    dir = Path.GetFullPath(Path.Combine(dir, suffix)).TrimEnd('\\') + "\\";
                    if (dir.Length > 240 || dir.IndexOf(@"\Microsoft\WindowsApps\", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        dir.IndexOf(@"\node_modules\", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        InProject(dir)) return null;
                    return dir;
                }
                catch (IOException) { return null; }
                catch (ArgumentException) { return null; }
                catch (NotSupportedException) { return null; }
            }

            internal IEnumerable<string> Directories(string name, string suffix = "", bool processOnly = false)
            {
                foreach (var scope in new[] { EnvironmentVariableTarget.Process, EnvironmentVariableTarget.User, EnvironmentVariableTarget.Machine })
                {
                    string value;
                    try { value = read(name, scope); }
                    catch (System.Security.SecurityException) { continue; }
                    catch (UnauthorizedAccessException) { continue; }
                    if (!String.IsNullOrEmpty(value))
                        foreach (var entry in name == "PATH" ? value.Split(';') : new[] { value })
                        {
                            var path = Local(entry, suffix);
                            if (path != null) yield return path;
                        }
                    if (processOnly) yield break;
                }
            }

            // Only descend one level into known caches. Never trust a version-shaped directory
            // name alone: validate the package metadata and CLI file before returning it.
            static IEnumerable<string> Versions(string parent, string version)
            {
                if (parent == null) return new string[0];
                if (!String.IsNullOrEmpty(version))
                    return Regex.IsMatch(version, SemVer) ? new[] { Path.Combine(parent, version) } : new string[0];
                try
                {
                    if (Directory.Exists(parent) && NotLinked(parent))
                        return Directory.EnumerateDirectories(parent).Take(64).Where(d => Regex.IsMatch(Path.GetFileName(d), SemVer))
                            .OrderByDescending(d => new Version(Path.GetFileName(d))).ToArray();
                }
                catch (IOException) {}
                catch (UnauthorizedAccessException) {}
                return new string[0];
            }

            internal IEnumerable<string> Nodes()
            {
                return Directories("PATH").Concat(Directories("ProgramFiles", "nodejs")).Concat(Directories("ProgramFiles(x86)", "nodejs"))
                    .Concat(Directories("LOCALAPPDATA", @"Programs\nodejs")).Concat(Directories("NVM_SYMLINK"))
                    .Concat(Versions(Local(tools, "node"), null))
                    .Select(d => Path.Combine(d, "node.exe")).Distinct(StringComparer.OrdinalIgnoreCase)
                    .Where(ToolFile);
            }

            internal sealed class PnpmTool
            {
                internal string version, cli, source;
            }

            PnpmTool Package(string dir, string source, string expected = null)
            {
                string cli = Path.Combine(dir, @"bin\pnpm.cjs"), manifest = Path.Combine(dir, "package.json");
                if (!ToolFile(cli) || !ToolFile(manifest) || !NotLinked(dir) || !NotLinked(Path.GetDirectoryName(cli))) return null;
                try
                {
                    using (var input = File.OpenText(manifest))
                    {
                        if (input.BaseStream.Length > 262144) return null;
                        var json = new JavaScriptSerializer { RecursionLimit = 32, MaxJsonLength = 262144 };
                        var data = json.DeserializeObject(input.ReadToEnd()) as Map;
                        string version = Field(data, "version");
                        if (Field(data, "name") == "pnpm" && Regex.IsMatch(version, SemVer) && (expected == null || version == expected))
                            return new PnpmTool { version = version, cli = cli, source = source };
                    }
                }
                catch (IOException) {}
                catch (UnauthorizedAccessException) {}
                catch (ArgumentException) {}
                catch (InvalidOperationException) {}
                return null;
            }

            IEnumerable<string> Homes()
            {
                return Directories("PNPM_HOME").Concat(Directories("LOCALAPPDATA", "pnpm"))
                    .Concat(new[] { sharedPnpm }).Where(d => d != null);
            }

            internal IEnumerable<PnpmTool> Pnpm(string version)
            {
                var global = Directories("PATH").Concat(Homes()).Concat(Directories("APPDATA", "npm")).Concat(Directories("NPM_CONFIG_PREFIX"));
                foreach (var prefix in global.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    var pkg = Package(Path.Combine(prefix, @"node_modules\pnpm"), "本机安装");
                    if (pkg != null) { yield return pkg; continue; }
                    var command = new[] { "pnpm.exe", "pnpm.cmd", "pnpm.bat", "pnpm.ps1" }.Select(name => Path.Combine(prefix, name))
                        .FirstOrDefault(ToolFile);
                    if (command != null) yield return new PnpmTool { source = "本机命令", version = VersionOf(command) };
                }

                var managed = Local(tools, "pnpm");
                var caches = Homes().Select(d => Local(d, @".tools\pnpm")).Concat(new[] { managed });
                foreach (var cache in caches.Distinct(StringComparer.OrdinalIgnoreCase))
                    foreach (var release in Versions(cache, version))
                    {
                        var pkg = Package(Path.Combine(release, @"node_modules\pnpm"), cache == managed ? "Agent Producer 工具缓存" : "pnpm 版本缓存", Path.GetFileName(release));
                        if (pkg != null) yield return pkg;
                    }
                var corepack = Directories("COREPACK_HOME", @"v1\pnpm").Concat(Directories("LOCALAPPDATA", @"node\corepack\v1\pnpm"));
                foreach (var cache in corepack.Distinct(StringComparer.OrdinalIgnoreCase))
                    foreach (var release in Versions(cache, version))
                    {
                        var pkg = Package(release, "Corepack 缓存", Path.GetFileName(release));
                        if (pkg != null) yield return pkg;
                    }
            }
        }

        internal static IEnumerable<string> NodeCandidates(string dataRoot, string projectRoot = null)
        {
            return new ToolSearch(dataRoot, projectRoot).Nodes();
        }

        internal static IEnumerable<string> PnpmCandidates(string version, string dataRoot, string projectRoot = null)
        {
            return new ToolSearch(dataRoot, projectRoot).Pnpm(version).Where(p => p.cli != null && p.version == version)
                .Select(p => p.cli).Distinct(StringComparer.OrdinalIgnoreCase);
        }

        void CheckPnpm(string wanted)
        {
            var options = search.Pnpm(wanted).ToList();
            string label = wanted.Length == 0 ? "包管理器" : "项目指定 pnpm@" + wanted;
            var hit = options.FirstOrDefault(p => p.cli != null && (wanted.Length == 0 || p.version == wanted))
                ?? options.FirstOrDefault(p => p.version == wanted) ?? options.FirstOrDefault(p => p.version != "") ?? options.FirstOrDefault();
            if (hit == null) { Add("pnpm", "missing", label + " · 未发现本机命令或匹配缓存", "请安装 pnpm。"); return; }
            var global = options.FirstOrDefault(p => p.version != "");
            string detail = label + " · " + hit.source;
            if (global != null && global.version != hit.version) detail += "（另检测到 " + global.version + "）";
            if (hit.version == "") Add("pnpm", "warn", detail + "，版本未知", "仅找到启动命令，请确认可用版本。");
            else if (wanted != "" && hit.version != wanted) Add("pnpm", "warn", detail + "版本不匹配", "请准备项目指定版本。", hit.version);
            else Add("pnpm", "ok", detail, "", hit.version);
        }

        string Find(string exe)
        {
            cancel.ThrowIfCancellationRequested();
            foreach (var dir in bins)
                foreach (var ext in new [] { ".exe", ".cmd", ".bat" })
                {
                    if (dir.Length > 240) continue;
                    string candidate = Path.Combine(dir, exe + ext);
                    if (File.Exists(candidate)) return candidate;
                }
            return null;
        }
        ScanItem Add(string name, string status, string detail, string action = "", string version = "")
        {
            var item = new ScanItem { name = name, status = status, version = version, detail = detail, action = action };
            items.Add(item);
            return item;
        }
        void Tool(string name, string exe, string hint, bool optional = false)
        {
            var file = Find(exe);
            if (file != null) Add(name, "ok", "已在 PATH 中找到 " + Path.GetFileName(file), "", VersionOf(file));
            else Add(name, optional ? "info" : "missing", "未在 PATH 中找到 " + exe, hint);
        }

        // Covers simple engine floors and pinned versions. Do not certify unsupported semver expressions.
        internal static bool? MatchesNode(string installed, string requirement)
        {
            Version found;
            if (String.IsNullOrWhiteSpace(requirement) || !Version.TryParse(installed, out found)) return null;
            var parts = new[] { found.Major, found.Minor, Math.Max(0, found.Build) };
            bool any = false;
            foreach (var range in requirement.Split(new[] { "||" }, StringSplitOptions.None))
            {
                bool all = true;
                var normalized = Regex.Replace(range.Trim(), @"([<>=])\s+(?=v?\d)", "$1");
                foreach (var bound in Regex.Split(normalized, @"\s+"))
                {
                    var matches = NodeBound(parts, bound);
                    if (matches == null) return null;
                    all &= matches.Value;
                }
                any |= all;
            }
            return any;
        }

        static bool? NodeBound(int[] parts, string bound)
        {
            var match = Regex.Match(bound, @"^(>=|<=|>|<|=)?v?(\d+)(?:\.(\d+))?(?:\.(\d+))?$");
            if (!match.Success) return null;
            int diff = 0;
            for (int i = 0; i < parts.Length; i++)
            {
                var part = match.Groups[i + 2];
                int target;
                if (!part.Success) break;
                if (!Int32.TryParse(part.Value, out target)) return null;
                diff = parts[i].CompareTo(target);
                if (diff != 0) break;
            }
            switch (match.Groups[1].Value)
            {
                case ">=": return diff >= 0;
                case "<=": return diff <= 0;
                case ">": return diff > 0;
                case "<": return diff < 0;
                default: return diff == 0;
            }
        }

        void Node()
        {
            var managers = new Dictionary<string, string>();
            if (Has("pnpm-lock.yaml", "pnpm-workspace.yaml")) managers["pnpm"] = "";
            if (Has("package-lock.json")) managers["npm"] = "";
            if (Has("yarn.lock")) managers["yarn"] = "";
            if (Has("bun.lock", "bun.lockb")) managers["bun"] = "";
            if (!Has("package.json", ".nvmrc", ".node-version") && managers.Count == 0) return;
            var requirements = new HashSet<string>();
            foreach (var file in Files(".nvmrc").Concat(Files(".node-version")))
            {
                var pin = Read(file).Trim();
                if (Regex.IsMatch(pin, @"^v?\d+(?:\.\d+){0,2}$")) requirements.Add(pin);
            }
            int missing = 0;
            foreach (var file in Files("package.json"))
            {
                var data = Parse(file);
                object section;
                if (data.TryGetValue("engines", out section))
                {
                    var range = Field(section as Map, "node");
                    if (range != "") requirements.Add(range);
                }
                object declared;
                var manager = Regex.Match(data.TryGetValue("packageManager", out declared) ? declared as string ?? "" : "",
                    @"^(npm|pnpm|yarn|bun)@(\d{1,6}\.\d{1,6}\.\d{1,6})(?:\+|$)");
                if (manager.Success) managers[manager.Groups[1].Value] = manager.Groups[2].Value;
                bool deps = new [] { "dependencies", "devDependencies" }.Any(k =>
                    data.TryGetValue(k, out section) && section is Map && ((Map)section).Count > 0);
                if (deps && !Directory.Exists(Path.Combine(Path.GetDirectoryName(file), "node_modules"))) missing++;
            }
            var versions = search.Nodes().Select(VersionOf).ToList();
            var version = versions.FirstOrDefault(v => v != "" && requirements.All(r => MatchesNode(v, r) != false))
                ?? versions.FirstOrDefault(v => v != "") ?? "";
            string need = requirements.Count == 0 ? "项目包含 Node.js 清单" : "项目要求 " + String.Join("、", requirements.Take(3));
            bool?[] checks = requirements.Select(r => MatchesNode(version, r)).ToArray();
            if (versions.Count == 0) Add("Node.js", "missing", need, "请安装项目要求的运行时。");
            else if (checks.Contains(false)) Add("Node.js", "warn", need, "当前版本不匹配，请切换版本。", version);
            else if (checks.Contains(null)) Add("Node.js", "warn", need, "复杂版本范围请手动核对。", version);
            else Add("Node.js", "ok", need, "", version);
            if (managers.Count == 0) managers["npm"] = "";
            foreach (var pair in managers)
            {
                if (pair.Key == "pnpm") { CheckPnpm(pair.Value); continue; }
                var tool = Find(pair.Key);
                var pkg = tool == null ? "" : Path.Combine(Path.GetDirectoryName(tool), "node_modules", pair.Key, "package.json");
                string found = File.Exists(pkg) ? Field(Parse(pkg), "version") : VersionOf(tool);
                var wanted = pair.Value;
                var label = wanted == "" ? "包管理器" : "项目指定 " + pair.Key + "@" + wanted;
                if (tool == null) Add(pair.Key, "missing", label, "安装包管理器并加入 PATH。");
                else if (wanted != "" && wanted != found) Add(pair.Key, "warn", label, "请确认包管理器版本。", found);
                else Add(pair.Key, "ok", label + " · 已找到命令", "", found);
            }
            if (missing > 0) Add("前端依赖", "warn", "主项目中有 " + missing + " 个依赖目录未见 node_modules，无法据此判断隔离缓存是否可用。",
                "请查看项目环境状态，或核对工作区共享依赖及 Yarn PnP。");
        }

        void Dotnet()
        {
            if (!Has("global.json", "Directory.Build.props") && !manifests.Any(f => DotnetExtensions.Contains(Path.GetExtension(f))))
            {
                if (csharp)
                {
                    var csc = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), @"Microsoft.NET\Framework64\v4.0.30319\csc.exe");
                    if (File.Exists(csc)) Add("C# 编译器", "ok", "发现 C# 源文件和 .NET Framework 编译器。", "请按项目说明确认构建方式。", VersionOf(csc));
                    else Add("C# 编译器", "info", "发现 C# 源文件，未见独立工程清单。", "请核对项目构建要求。");
                }
                return;
            }
            var dotnet = Find("dotnet");
            var roots = new [] { dotnet == null ? null : Path.GetDirectoryName(dotnet),
                Environment.GetEnvironmentVariable("DOTNET_ROOT"), Path.Combine(storageRoot, "AgentDeckTools", "dotnet-10"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet") };
            var sdks = new HashSet<string>();
            foreach (var root in roots.Where(r => !String.IsNullOrEmpty(r) && Regex.IsMatch(r, @"^[a-zA-Z]:[\\/]")))
            {
                try
                {
                    string dir = Path.Combine(root, "sdk");
                    if (!Directory.Exists(dir)) continue;
                    foreach (var sdk in Directory.EnumerateDirectories(dir).Take(64))
                        if (File.Exists(Path.Combine(sdk, "MSBuild.dll"))) sdks.Add(Path.GetFileName(sdk));
                }
                catch (IOException) { truncated = true; }
                catch (UnauthorizedAccessException) { truncated = true; }
            }
            var targets = new HashSet<string>();
            foreach (var file in matches.Where(x => x.Key.EndsWith("proj", StringComparison.OrdinalIgnoreCase) ||
                x.Key.Equals("Directory.Build.props", StringComparison.OrdinalIgnoreCase)).SelectMany(x => x.Value).Take(24))
            {
                foreach (Match match in Regex.Matches(Read(file), @"<TargetFrameworks?>\s*([a-zA-Z0-9.;-]{1,100})\s*<", RegexOptions.IgnoreCase))
                    foreach (var target in match.Groups[1].Value.Split(';')) targets.Add(target);
            }
            var pinned = Files("global.json").FirstOrDefault();
            string wanted = "";
            object sdkInfo;
            if (pinned != null && Parse(pinned).TryGetValue("sdk", out sdkInfo)) wanted = Field(sdkInfo as Map, "version");
            string need = wanted == "" ? "已识别 .NET 工程" : "global.json 指定 " + wanted;
            if (targets.Count > 0) need += " · 目标 " + String.Join("、", targets.Take(3));
            if (sdks.Count == 0) Add(".NET SDK", "missing", need, "请安装对应 SDK，仅有运行时不足以构建。");
            else if (wanted != "" && !sdks.Contains(wanted)) Add(".NET SDK", "warn", need, "请核对 rollForward 兼容策略。", String.Join("、", sdks.Take(3)));
            else Add(".NET SDK", "ok", need + " · 检查本机和协作台工具目录", "", String.Join("、", sdks.Take(3)));
        }

        void Summarize()
        {
            cancel.ThrowIfCancellationRequested();
            Tool("Git", "git", "安装 Git for Windows 并加入 PATH。");
            if (!git) Add("普通目录", "info", "未发现 .git，任务将以本地 Git 创建隔离源码快照。", "已有 Git 项目请选择仓库根目录。");
            Node();
            Dotnet();
            if (Has("pyproject.toml", "requirements.txt", "setup.py", "Pipfile", "uv.lock", "poetry.lock", "environment.yml"))
            {
                var venv = new[] { ".venv", "venv" }.Select(dir => Path.Combine(path, dir)).FirstOrDefault(dir =>
                    Directory.Exists(dir) && NotLinked(dir) && NotLinked(Path.Combine(dir, "Scripts")) &&
                    File.Exists(Path.Combine(dir, @"Scripts\python.exe")) && NotLinked(Path.Combine(dir, @"Scripts\python.exe")));
                var python = venv == null ? Find("python") ?? Find("python3") : Path.Combine(venv, @"Scripts\python.exe");
                var home = Path.Combine(local, "Python");
                if (python == null || python.StartsWith(home + "\\bin\\", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        if (Directory.Exists(home))
                            python = Directory.EnumerateDirectories(home, "pythoncore-*").Take(20).Select(d => Path.Combine(d, "python.exe")).FirstOrDefault(File.Exists);
                    }
                    catch (IOException) { truncated = true; }
                    catch (UnauthorizedAccessException) { truncated = true; }
                }
                if (python == null) Add("Python", "missing", "未找到 Python 解释器", "检查 Python 安装与 PATH。");
                else Add("Python", "ok", venv == null ? "已找到本机解释器" : "已识别项目虚拟环境", "", VersionOf(python));
                if (Has("uv.lock")) Tool("uv", "uv", "安装 uv 后按 uv.lock 同步环境。");
                if (Has("poetry.lock")) Tool("Poetry", "poetry", "安装 Poetry 后按锁文件准备虚拟环境。");
            }
            if (Has("go.mod", "go.work")) Tool("Go", "go", "安装 go.mod 对应版本的 Go 工具链。");
            if (Has("Cargo.toml")) Tool("Rust / Cargo", "cargo", "安装 Rust 工具链并配置 Cargo。");
            if (Has("pom.xml", "build.gradle", "build.gradle.kts", "settings.gradle", "settings.gradle.kts"))
            {
                Tool("Java JDK", "javac", "请检查 JDK 和 JAVA_HOME。");
                if (Has("pom.xml")) Tool("Maven", "mvn", "如项目自带 mvnw，可使用包装器。", true);
                else Tool("Gradle", "gradle", "如项目自带 gradlew，可使用包装器。", true);
            }
            if (Has("project.config.json")) Tool("微信开发者工具", "微信开发者工具", "请核对本机是否已单独安装微信开发者工具。", true);
            if (Has("mini.project.json")) Add("支付宝小程序", "info", "已识别小程序配置", "请核对小程序开发者工具。");
            if (Has("project.swan.json")) Add("百度小程序", "info", "已识别智能小程序配置", "请核对小程序开发者工具。");
            if (Has("pubspec.yaml")) Tool("Dart", "dart", "检查 Dart 或 Flutter SDK。");
            if (Has("composer.json")) Tool("Composer", "composer", "检查 PHP 和 Composer。");
            if (Has("Gemfile")) Tool("Ruby", "ruby", "检查 Ruby 和 Bundler。");
            if (Has("CMakeLists.txt")) Tool("CMake", "cmake", "检查 CMake 与本机编译器。");
            if (Has("Dockerfile", "docker-compose.yml", "docker-compose.yaml", "compose.yaml", "compose.yml"))
                Tool("Docker", "docker", "容器流程可能需要 Docker Desktop。", true);
            if (manifests.Length == 0 && !csharp) Add("依赖清单", "info", "未发现可识别的依赖清单。", "请查阅项目说明，确认特殊构建要求。");
            if (malformed) Add("清单解析", "warn", "部分清单格式异常或内容超出限制。", "请手动核对依赖声明。");
            if (truncated) Add("扫描范围", "info", "部分目录或清单不可访问，或已达扫描上限。", "可改选更具体的项目目录。");
        }
    }
}
