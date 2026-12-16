using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace AgentDeck
{
    static class Processes
    {
        public static string Find(string exe)
        {
            var paths = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';')
                .Select(s => s.Trim().Trim('"')).Where(Path.IsPathRooted);
            foreach (var dir in paths)
            {
                var file = Path.Combine(dir, exe);
                if (File.Exists(file)) return file;
            }
            if (exe == "codex.exe")
            {
                var bin = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"OpenAI\Codex\bin");
                if (Directory.Exists(bin))
                {
                    var found = Directory.GetFiles(bin, exe, SearchOption.AllDirectories)
                        .OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
                    if (found != null) return found;
                }
                foreach (var dir in paths)
                {
                    var npm = Path.Combine(dir, @"node_modules\@openai\codex");
                    if (!Directory.Exists(npm)) continue;
                    var found = Directory.GetFiles(npm, exe, SearchOption.AllDirectories)
                        .FirstOrDefault(p => p.Contains(Environment.Is64BitOperatingSystem ? "x86_64" : "i686"));
                    if (found != null) return found;
                }
            }
            throw new FileNotFoundException("未找到 " + exe + "，请安装后重启协作台");
        }

        // Quote for CreateProcess / CommandLineToArgvW. No command shell is used.
        static string Quote(string arg)
        {
            return "\"" + Regex.Replace(arg, "(\\\\*)(\"|$)", m =>
                new string('\\', m.Groups[1].Length * 2) + (m.Groups[2].Length == 0 ? "" : "\\\"")) + "\"";
        }

        public static Process Start(string exe, string cwd, params string[] args)
        {
            return StartWith(null, exe, cwd, args);
        }

        public static Process StartWith(IDictionary<string,string> variables, string exe, string cwd, params string[] args)
        {
            var start = new ProcessStartInfo(exe, String.Join(" ", args.Select(Quote))) {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = cwd,
                RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
            };
            start.EnvironmentVariables["GIT_TERMINAL_PROMPT"] = "0";
            start.EnvironmentVariables["GCM_INTERACTIVE"] = "never";
            foreach (var key in new [] { "GIT_DIR", "GIT_INDEX_FILE", "GIT_WORK_TREE", "GIT_COMMON_DIR" })
                start.EnvironmentVariables.Remove(key);
            if (variables != null)
                foreach (var entry in variables) start.EnvironmentVariables[entry.Key] = entry.Value;
            return Process.Start(start);
        }

        public static void Kill(Process p)
        {
            try { if (!p.HasExited) p.Kill(); }
            catch (InvalidOperationException) {}
            catch (System.ComponentModel.Win32Exception) {}
        }

        public static string Git(string cwd, CancellationToken token, params string[] args)
        {
            token.ThrowIfCancellationRequested();
            return GitWith(null, cwd, token, args);
        }

        public static string MergeTrees(string cwd, CancellationToken token, string left, string right)
        {
            return InvokeGit(null, cwd, token, true, new[] { "merge-tree", "--write-tree", "--name-only", "-z", "--no-messages", left, right });
        }

        public static string GitWith(IDictionary<string,string> vars, string cwd, CancellationToken token, params string[] args)
        {
            return InvokeGit(vars, cwd, token, false, args);
        }

        static string InvokeGit(IDictionary<string,string> vars, string cwd, CancellationToken token, bool merge, string[] args)
        {
            token.ThrowIfCancellationRequested();
            using (var p = StartWith(vars, Find("git.exe"), cwd, args))
            using (token.Register(() => Kill(p)))
            {
                p.StandardInput.Close();
                var output = p.StandardOutput.ReadToEndAsync();
                var errors = p.StandardError.ReadToEndAsync();
                if (!p.WaitForExit(180000))
                {
                    Kill(p);
                    throw new TimeoutException("Git 操作超时，请检查远端连接和凭据");
                }
                token.ThrowIfCancellationRequested();
                if (merge && p.ExitCode == 1 && output.Result.TrimEnd('\0').Contains('\0')) return output.Result;
                Json.Require(p.ExitCode == 0, "Git " + args[0] + " 失败 · " + Json.Clip(errors.Result.Trim(), 1000));
                return output.Result.Trim();
            }
        }

        // NUL-delimited UTF-8 preserves spaces, Unicode and path separators in .gitignore matches.
        public static HashSet<string> Ignored(string cwd, List<string> paths, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (paths.Count == 0) return new HashSet<string>();
            using (var p = Start(Find("git.exe"), cwd, "check-ignore", "--no-index", "-z", "--stdin"))
            using (token.Register(() => Kill(p)))
            {
                var output = p.StandardOutput.ReadToEndAsync();
                var errors = p.StandardError.ReadToEndAsync();
                var bytes = Encoding.UTF8.GetBytes(String.Join("\0", paths) + "\0");
                p.StandardInput.BaseStream.Write(bytes, 0, bytes.Length);
                p.StandardInput.Close();
                if (!p.WaitForExit(30000))
                {
                    Kill(p);
                    throw new TimeoutException("匹配 .gitignore 超时");
                }
                token.ThrowIfCancellationRequested();
                Json.Require(p.ExitCode == 0 || p.ExitCode == 1, "无法读取忽略规则 · " + Json.Clip(errors.Result.Trim(), 300));
                return new HashSet<string>(output.Result.Split(new[] { '\0' }, StringSplitOptions.RemoveEmptyEntries), StringComparer.OrdinalIgnoreCase);
            }
        }
    }
}
