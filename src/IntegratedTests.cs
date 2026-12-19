using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Xml;
using Microsoft.Win32.SafeHandles;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace AgentDeck
{
    // Host-side adapter for the project's fixed critical script. Never execute commands
    // proposed in an agent reply. The caller authorizes the repository and pins the tree.
    sealed class IntegratedTests
    {
        internal sealed class TestFailures : InvalidOperationException
        {
            internal readonly int Count;
            internal TestFailures(string message, int count) : base(message) { Count = count; }
        }
        static readonly string[] Suites = { "frontend-function", "frontend-module", "backend-function",
            "backend-module", "backend-functional", "database-function" };
        const string Summary = @"tests\artifacts\test-summary.json";
        readonly string path;
        readonly Dictionary<string,string> env;
        readonly CancellationToken token;
        readonly Stopwatch elapsed = Stopwatch.StartNew();
        readonly TimeSpan limit;
        readonly Action<string> progress;

        IntegratedTests(string path, Dictionary<string,string> variables, CancellationToken token, int timeoutMinutes, Action<string> progress)
        {
            this.path = path;
            this.token = token;
            this.progress = progress;
            limit = TimeSpan.FromMinutes(timeoutMinutes);
            env = new Dictionary<string,string>(variables, StringComparer.OrdinalIgnoreCase);
        }

        public static string Execute(string path, Dictionary<string,string> variables, CancellationToken token,
            int timeoutMinutes, Action<string> progress)
        {
            token.ThrowIfCancellationRequested();
            Json.Require(variables != null, "整合验收需要已初始化的项目环境");
            var check = new IntegratedTests(path, variables, token, timeoutMinutes, progress);
            try { return check.Verify(); }
            catch (OperationCanceledException) { throw; }
            catch (InvalidOperationException) { throw; }
            catch (Exception ex)
            {
                token.ThrowIfCancellationRequested();
                // Do not propagate raw CLI output or JSON parser exceptions into prompts.
                throw new InvalidOperationException("无法运行整合验收或读取测试报告 · " + ex.GetType().Name);
            }
        }

        internal static readonly string[] RestoreProjects = new[] { "UnitTests", "ModuleTests", "FunctionalTests", "DatabaseTests" }
            .Select(name => "tests/" + (name == "DatabaseTests" ? "database" : "backend") +
                "/Travis." + name + "/Travis." + name + ".csproj").ToArray();

        string Verify()
        {
            string root, cache, feeds;
            Json.Require(env.TryGetValue("DOTNET_ROOT", out root) && File.Exists(Path.Combine(root, "dotnet.exe")),
                "未找到初始化的 .NET SDK，请修复项目环境");
            Json.Require(env.TryGetValue("NUGET_PACKAGES", out cache) && Directory.Exists(cache), "缺少已初始化的 NuGet 缓存");
            if (!env.TryGetValue("RestoreSources", out feeds)) feeds = cache;
            var local = feeds.Split(';').Where(x => Path.IsPathRooted(x) && !x.StartsWith(@"\\") && Directory.Exists(x)).ToArray();
            Json.Require(local.Length != 0, "未找到离线 NuGet 源");
            env["RestoreSources"] = String.Join(";", local);
            env["NuGetAudit"] = "false";
            env["NODE_PATH"] = Path.Combine(path, @"frontend\node_modules");
            var script = Path.Combine(path, @"tools\testing\run-tests.ps1");
            Json.Require(File.Exists(script), "缺少 critical 入口");
            var summary = Path.Combine(path, Summary);
            CheckReportLocation(summary);

            foreach (string relative in RestoreProjects)
            {
                var name = Path.GetFileNameWithoutExtension(relative);
                progress("离线还原 " + name);
                var project = Path.Combine(path, relative.Replace('/', '\\'));
                var args = new[] { "restore", project }.Concat(local.SelectMany(f => new[] { "--source", f })).ToArray();
                Json.Require(Run(Path.Combine(root, "dotnet.exe"), args) == 0,
                    "离线还原 " + name + " 失败，请检查项目清单与 NuGet 缓存");
            }

            var mini = Path.Combine(path, @"miniapp\tests");
            string miniResult = "";
            bool miniPassed = true;
            if (Directory.Exists(mini))
            {
                GeneratedFiles.Plain(mini);
                var tests = Directory.GetFiles(mini, "*.test.cjs");
                if (tests.Length != 0)
                {
                    progress("运行小程序测试");
                    var counts = new Dictionary<string,int>();
                    string node;
                    if (!env.TryGetValue("AGENTDECK_NODE", out node)) node = Processes.Find("node.exe");
                    int exit = Run(node, new[] { "--test", "--test-reporter=tap" }.Concat(tests).ToArray(), counts);
                    int pass, fail;
                    if (!counts.TryGetValue("pass", out pass) || !counts.TryGetValue("fail", out fail))
                    {
                        miniPassed = false;
                        miniResult = "小程序测试缺少有效结果 · ";
                    }
                    else
                    {
                        miniPassed = exit == 0 && pass > 0 && fail == 0;
                        miniResult = "小程序 " + pass + " 通过、" + fail + " 失败" + (miniPassed ? "" : "（未通过）") + " · ";
                    }
                }
            }

            progress(miniResult + "运行整合后的 critical");
            var previous = File.GetLastWriteTimeUtc(summary);
            var started = DateTime.UtcNow;
            var ps = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
            int code = Run(ps, new[] { "-NoProfile", "-NoLogo", "-NonInteractive", "-File", script,
                "-Scope", "critical", "-NoRestore", "-TestTimeoutSeconds", "300" });
            token.ThrowIfCancellationRequested();
            CheckReportLocation(summary);
            Json.Require(File.Exists(summary) && File.GetLastWriteTimeUtc(summary) != previous
                && new FileInfo(summary).Length <= 1024 * 1024, miniResult + "critical 未生成新的有效报告，退出码 " + code);
            string result;
            try { result = ReadReport(summary, started, code); }
            catch (TestFailures ex)
            {
                if (!miniPassed) throw new InvalidOperationException(miniResult + ex.Message);
                throw new TestFailures(miniResult + ex.Message, ex.Count);
            }
            catch (InvalidOperationException ex) { throw new InvalidOperationException(miniResult + ex.Message); }
            if (!miniPassed) throw new InvalidOperationException(miniResult + result);
            return miniResult + result;
        }

        static void CheckReportLocation(string file)
        {
            for (var dir = new DirectoryInfo(Path.GetDirectoryName(file)); dir != null; dir = dir.Parent)
                if (dir.Exists) Json.Require((dir.Attributes & FileAttributes.ReparsePoint) == 0, "测试报告路径包含目录链接");
            Json.Require(!File.Exists(file) || (File.GetAttributes(file) & FileAttributes.ReparsePoint) == 0, "测试报告不能是链接");
        }

        // Windows PowerShell starts Vitest, dotnet, testhost etc. Track them as one job
        // so stopping the launcher doesn't leave its descendants running in the worktree.
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        static extern SafeFileHandle CreateJobObject(IntPtr attributes, string name);
        [DllImport("kernel32.dll")]
        static extern bool AssignProcessToJobObject(SafeFileHandle job, IntPtr process);
        [DllImport("kernel32.dll")]
        static extern bool TerminateJobObject(SafeFileHandle job, uint code);

        void CheckTime()
        {
            token.ThrowIfCancellationRequested();
            Json.Require(elapsed.Elapsed < limit, "整合验收超时，已停止本轮测试");
        }

        int Run(string exe, string[] args, Dictionary<string,int> counts = null)
        {
            CheckTime();
            using (var job = CreateJobObject(IntPtr.Zero, null))
            {
                Json.Require(!job.IsInvalid, "无法创建验收进程组");
                using (var p = Processes.StartWith(env, exe, path, args))
                {
                    try
                    {
                        Json.Require(AssignProcessToJobObject(job, p.Handle) || p.HasExited, "无法管理验收子进程，已停止");
                        p.StandardInput.Close();
                        // Forward only the fixed suite labels. Test output may contain private data.
                        string layer = null;
                        p.OutputDataReceived += (sender, e) => {
                            if (e.Data == null) return;
                            if (e.Data.Contains("RUNS  "))
                            {
                                var suite = Regex.Match(e.Data, @"RUNS  (Frontend|Backend|Database) / (function|module|functional)\b");
                                if (suite.Success) Interlocked.Exchange(ref layer, suite.Groups[1].Value + " / " + suite.Groups[2].Value);
                            }
                            if (counts == null || !e.Data.StartsWith("# ")) return;
                            var match = Regex.Match(e.Data, @"^# (pass|fail) (\d+)$");
                            int n;
                            if (match.Success && Int32.TryParse(match.Groups[2].Value, out n)) counts[match.Groups[1].Value] = n;
                        };
                        p.BeginOutputReadLine();
                        p.BeginErrorReadLine();
                        while (!p.WaitForExit(200))
                        {
                            CheckTime();
                            var current = Interlocked.Exchange(ref layer, null);
                            if (current != null) progress("critical · " + current);
                        }
                    }
                    finally
                    {
                        TerminateJobObject(job, 1);
                        Processes.Kill(p);
                        // Termination is asynchronous. Release the working directory and
                        // drain redirected output on cancellation and timeout as well.
                        p.WaitForExit();
                    }
                    CheckTime();
                    return p.ExitCode;
                }
            }
        }

        static int Count(Map counts, string key)
        {
            var n = counts.Get(key);
            Json.Require(n is int && (int)n >= 0, "critical 报告缺少有效的 " + key + " 统计");
            return (int)n;
        }

        internal static string ReadReport(string file, DateTime started, int exitCode)
        {
            Map report;
            try { report = Json.Read<Map>(File.ReadAllText(file)); }
            catch (ArgumentException) { throw new InvalidOperationException("critical 报告格式无效"); }
            catch (InvalidOperationException) { throw new InvalidOperationException("critical 报告格式无效"); }
            var id = report.Str("RunId");
            DateTime finished;
            Json.Require(report.Str("Scope") == "critical" && Regex.IsMatch(id, @"\A\d{8}-\d{6}-\d{3}\z")
                && DateTime.TryParseExact(report.Str("CompletedAtUtc"), "O", CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind, out finished)
                && finished.Kind == DateTimeKind.Utc && finished >= started && finished <= DateTime.UtcNow.AddSeconds(2),
                "critical 报告过期或范围不匹配");
            var tests = report.Child("Tests");
            var suites = report.Child("Suites");
            int passed = Count(tests, "Passed"), failed = Count(tests, "Failed"), skipped = Count(tests, "Skipped");
            string result = "critical " + passed + " 通过、" + failed + " 失败、" + skipped + " 跳过 · " + Summary + " · " + id;
            var entries = report.Get("Results") as System.Collections.IList;
            Json.Require(entries != null && entries.Count == Suites.Length, result + " · 套件不完整");
            var rows = entries.Cast<Map>().ToArray();
            Json.Require(Suites.All(s => rows.Count(r => r.Str("Id") == s && Object.Equals(r.Get("Critical"), true)) == 1),
                result + " · 套件名称或数量不匹配");
            var bad = rows.Where(r => r.Str("Status") != "passed" || !Object.Equals(r.Get("Failed"), 0)).ToArray();
            if (bad.Length != 0 || failed != 0 || !Object.Equals(report.Get("Passed"), true) || exitCode != 0)
            {
                var failedSuites = bad.Select(r => Failure(Path.GetDirectoryName(file), id, r.Str("Id")));
                string message = result + " · 未通过，退出码 " + exitCode + " " + String.Join("、", failedSuites);
                // Distinguish assertion failures from runner crashes, invalid reports and timeouts.
                if (exitCode == 1 && failed > 0 && Object.Equals(report.Get("Passed"), false)
                    && bad.Length > 0 && Count(suites, "Total") == Suites.Length
                    && Count(suites, "Failed") == bad.Length && Count(suites, "Passed") == Suites.Length - bad.Length
                    && rows.All(r => Count(r, "Total") > 0
                        && r.Str("Status") == (Count(r, "Failed") > 0 ? "failed" : "passed")
                        && Count(r, "Total") == (long)Count(r, "Passed") + Count(r, "Failed") + Count(r, "Skipped"))
                    && new[] { "Total", "Passed", "Failed", "Skipped" }.All(k => Count(tests, k) == rows.Sum(r => (long)Count(r, k))))
                    throw new TestFailures(message, failed);
                throw new InvalidOperationException(message);
            }
            Json.Require(Count(suites, "Total") == Suites.Length && Count(suites, "Passed") == Suites.Length
                && Count(suites, "Failed") == 0 && rows.All(r => Count(r, "Passed") > 0
                && Count(r, "Total") == Count(r, "Passed") + Count(r, "Skipped"))
                && new[] { "Total", "Passed", "Failed", "Skipped" }.All(k => Count(tests, k) == rows.Sum(r => Count(r, k))),
                result + " · 套件计数无效");
            return result;
        }

        // Report only test identifiers, never raw failure output, parameters or credentials.
        static string Failure(string root, string id, string suite)
        {
            try
            {
                var file = Path.Combine(root, "test-results", id, suite + ".trx");
                CheckReportLocation(file);
                if (!File.Exists(file)) return suite;
                var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null,
                    MaxCharactersInDocument = 64000000 };
                using (var reader = XmlReader.Create(file, settings))
                    while (reader.Read())
                        if (reader.LocalName == "UnitTestResult" && reader.GetAttribute("outcome") == "Failed")
                        {
                            string name = (reader.GetAttribute("testName") ?? "").Split('(')[0];
                            if (Regex.IsMatch(name, @"\A[\w.]+\z")) return suite + " · " + Json.Clip(name, 160);
                        }
            }
            catch (IOException) {}
            catch (XmlException) {}
            return suite;
        }
    }
}
