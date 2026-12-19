using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace AgentDeck
{
    static class PluginTools
    {
        public static string Board(string project, CancellationToken stop)
        {
            string repo = Publication.Repository(Processes.Git(project, stop, "remote", "get-url", "--all", "origin"));
            Json.Require(repo.Length > 0, "本项目未配置 GitHub 远端");
            Func<string,string,Map[]> list = (command, fields) => {
                var raw = Publication.Gh(project, stop, new[] { command, "list", "--repo", repo, "--state", "open",
                    "--limit", "100", "--json", "number,title,state,labels,body" + fields });
                var rows = Json.Read<Map[]>(raw);
                foreach (var row in rows) row["body"] = Json.Clip(row.Str("body"), 4096);
                return rows;
            };
            return Json.Encode(new { issues = list("issue", ""), pulls = list("pr", ",isDraft,headRefName,mergeable") });
        }

        // Only a named project script can be requested, never an arbitrary command,
        // directory, environment variable, dependency, remote or revision.
        internal static bool ValidCheck(string name)
        {
            return Regex.IsMatch(name ?? "", @"\A(?:build|test|[a-z0-9-]{1,40}:(?:check|balance|test))\z");
        }

        [DllImport("kernel32.dll")]
        static extern SafeFileHandle CreateJobObject(IntPtr attributes, string name);
        [DllImport("kernel32.dll")]
        static extern bool AssignProcessToJobObject(SafeFileHandle job, IntPtr process);
        [DllImport("kernel32.dll")]
        static extern bool TerminateJobObject(SafeFileHandle job, uint code);

        static int Run(string work, string node, string[] args, StringBuilder tail, CancellationToken stop)
        {
            using (var job = CreateJobObject(IntPtr.Zero, null))
            using (var p = Processes.Start(node, work, args))
            {
                try
                {
                    Json.Require(!job.IsInvalid && (AssignProcessToJobObject(job, p.Handle) || p.HasExited), "无法管理检查进程");
                    p.StandardInput.Close();
                    DataReceivedEventHandler read = (s,e) => {
                        if (e.Data == null) return;
                        lock (tail)
                        {
                            tail.AppendLine(Json.Clip(e.Data, 2048));
                            if (tail.Length > 16000) tail.Remove(0, tail.Length - 16000);
                        }
                    };
                    p.OutputDataReceived += read;
                    p.ErrorDataReceived += read;
                    p.BeginOutputReadLine();
                    p.BeginErrorReadLine();
                    var clock = Stopwatch.StartNew();
                    while (!p.WaitForExit(200))
                    {
                        stop.ThrowIfCancellationRequested();
                        Json.Require(clock.Elapsed < TimeSpan.FromMinutes(5), "检查超时");
                    }
                }
                finally
                {
                    TerminateJobObject(job, 1);
                    Processes.Kill(p);
                    p.WaitForExit();
                }
                return p.ExitCode;
            }
        }

        public static string Check(string home, string project, string name, CancellationToken stop)
        {
            Json.Require(ValidCheck(name), "仅支持已登记的检查脚本");
            Json.Require(Directory.Exists(Path.Combine(project, ".git")) || File.Exists(Path.Combine(project, ".git")),
                "检查需要已绑定的 Git 仓库");
            var node = Processes.Find("node.exe");
            var cli = Path.Combine(Path.GetDirectoryName(node), @"node_modules\npm\bin\npm-cli.js");
            Json.Require(File.Exists(cli), "请先安装含 npm 的 Node.js 并重新启动 AP");
            var checks = Path.Combine(home, "checks");
            Directory.CreateDirectory(checks);
            GeneratedFiles.Plain(checks);
            var path = Path.Combine(checks, Guid.NewGuid().ToString("N"));
            var source = Workspace.Prepare(project, path, stop, message => {});
            Processes.Git(project, stop, "worktree", "add", "--detach", path, source.Revision);
            int exit = -1;
            var buffer = new StringBuilder();
            try
            {
                GeneratedFiles.Plain(path);
                var manifest = Path.Combine(path, "package.json");
                Json.Require(File.Exists(manifest) && new FileInfo(manifest).Length < 1048576 &&
                    (File.GetAttributes(manifest) & FileAttributes.ReparsePoint) == 0, "没有可用的项目清单");
                var scripts = Json.Read<Map>(File.ReadAllText(manifest)).Child("scripts");
                Json.Require(scripts != null && scripts.Str(name).Trim().Length > 0, "此版本没有该项检查");
                exit = 0;
                if (name == "build" && File.Exists(Path.Combine(path, "package-lock.json")))
                    exit = Run(path, node, new[] { cli, "ci", "--offline", "--ignore-scripts", "--no-audit", "--no-fund" }, buffer, stop);
                if (exit == 0) exit = Run(path, node, new[] { cli, "run", name }, buffer, stop);
            }
            finally
            {
                // The host creates this temporary verification tree. Never clean a
                // user's checkout, any pre-existing directory, or the task result.
                try
                {
                    GeneratedFiles.Plain(path);
                    if (Processes.Git(path, CancellationToken.None, "rev-parse", "HEAD") == source.Revision &&
                        Processes.Git(path, CancellationToken.None, "branch", "--show-current") == "")
                        Processes.Git(project, CancellationToken.None, "worktree", "remove", "--force", path);
                    else buffer.AppendLine("检查工作树的版本已改变，保留现场。");
                }
                catch { buffer.AppendLine("临时检查工作树仍在本机。"); }
            }
            var text = buffer.ToString().Replace(path, "[检查工作树]").Replace(project, "[项目]");
            text = Regex.Replace(text, @"(?im)^.*(?:authorization|password|secret|token|api[_-]?key)\s*[:=].*$", "[已隐藏敏感行]");
            return Json.Encode(new { name, ok = exit == 0, exitCode = exit, output = source.Revision.Substring(0, 8) + "\n" + text });
        }
    }
}
