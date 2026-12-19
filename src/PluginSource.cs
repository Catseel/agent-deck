using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace AgentDeck
{
    // Only the host resolves the repository and constructs the URL. No network
    // address, ref, credential or local path comes from the plugin.
    internal static class PluginSource
    {
        const int PackageLimit = 1048576;
        const string BadRepo = "请将项目的 origin 绑定到一个 GitHub 仓库";
        const string BadFile = "主线插件文件无效或超过 1 MB，请联系维护者检查发布包";
        const string Failed = "检查更新失败，请检查 GitHub CLI 登录、仓库权限和网络";

        static void Validate(string repository)
        {
            Json.Require(Regex.IsMatch(repository ?? "",
                @"\A[A-Za-z0-9][A-Za-z0-9-]{0,38}/(?!\.{1,2}\z)[A-Za-z0-9_.-]{1,100}\z"), BadRepo);
        }

        internal static string Repository(string project, CancellationToken stop)
        {
            stop.ThrowIfCancellationRequested();
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop))
            {
                deadline.CancelAfter(10000);
                try
                {
                    var repo = Publication.Repository(Processes.Git(project, deadline.Token, "remote", "get-url", "--all", "origin"));
                    Validate(repo);
                    return repo;
                }
                catch (Exception)
                {
                    stop.ThrowIfCancellationRequested();
                    if (deadline.IsCancellationRequested) throw new TimeoutException("读取项目 origin 超时");
                    // Git diagnostics can include an embedded credential or a local path.
                    throw new InvalidOperationException(BadRepo);
                }
            }
        }

        // Drain both pipes even on error. Never copy authentication diagnostics
        // to the UI, and never buffer an unbounded response from the CLI.
        static async Task<string> Read(StreamReader stream, int limit)
        {
            var text = new StringBuilder();
            var buffer = new char[8192];
            int n;
            while ((n = await stream.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
                text.Append(buffer, 0, Math.Min(n, limit + 1 - text.Length));
            return text.ToString();
        }

        static string Decode(string response, string path)
        {
            // Read the Contents API envelope so that the original bytes (and
            // their actual UTF-8 validity) survive the Windows console boundary.
            try
            {
                var row = Json.Read<Map>(response);
                if (row.Str("path") == path && row.Str("type") == "file" && row.Str("encoding") == "base64"
                    && row.Get("size") is int)
                {
                    var bytes = Convert.FromBase64String(row.Str("content"));
                    if (bytes.Length > 0 && bytes.Length <= PackageLimit && bytes.Length == (int)row["size"])
                    {
                        string text = new UTF8Encoding(false, true).GetString(bytes);
                        return text[0] == '\uFEFF' ? text.Substring(1) : text;
                    }
                }
            }
            catch (Exception) { /* Fail closed without exposing untrusted content. */ }
            throw new InvalidOperationException(BadFile);
        }

        internal static string Fetch(string repository, string id, CancellationToken stop)
        {
            stop.ThrowIfCancellationRequested();
            Validate(repository);
            Json.Require(Regex.IsMatch(id ?? "", @"\A[a-z][a-z0-9-]{1,47}\z"), "插件 ID 无效");
            string path = "ap-plugin/" + id + ".applugin.json";
            string endpoint = "repos/" + repository + "/contents/" + path + "?ref=main";
            var env = new Dictionary<string, string> {
                { "GH_HOST", "github.com" }, { "GH_PROMPT_DISABLED", "1" }, { "GH_NO_UPDATE_NOTIFIER", "1" },
                { "GH_DEBUG", "" }, { "NO_COLOR", "1" }
            };
            var exe = Processes.Find("gh.exe");
            using (var p = Processes.StartWith(env, exe, Path.GetDirectoryName(exe),
                "api", "--hostname", "github.com", "--method", "GET", endpoint))
            using (stop.Register(() => Processes.Kill(p)))
            {
                p.StandardInput.Close();
                var output = Read(p.StandardOutput, PackageLimit * 2);
                var error = Read(p.StandardError, 4096);
                if (!p.WaitForExit(20000))
                {
                    Processes.Kill(p);
                    throw new TimeoutException("检查插件更新超时，请稍后重试");
                }
                stop.ThrowIfCancellationRequested();
                if (p.ExitCode != 0)
                {
                    if (error.Result.Contains("HTTP 404"))
                        throw new InvalidOperationException("main 暂未发布该插件，或当前 GitHub 账号无权访问此仓库");
                    throw new InvalidOperationException(Failed);
                }
                Json.Require(output.Result.Length <= PackageLimit * 2, BadFile);
                return Decode(output.Result, path);
            }
        }
    }
}
