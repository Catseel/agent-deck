using System;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;

namespace AgentDeck
{
    static class PluginSourceTests
    {
        const string Repo = "sample-org/Design_Desk.1";
        const string Id = "sample-kit";
        const string Package = "{\"text\":\"项目工具 🚀\"}\r\n";
        const string PathInRepo = "ap-plugin/sample-kit.applugin.json";
        const string Mode = "AP_TEST_SOURCE_MODE";
        static readonly CancellationToken None = CancellationToken.None;

        static void Check(bool ok)
        {
            if (!ok) throw new Exception("Unexpected plugin source result");
        }

        static void Reject(Action fn, string expected)
        {
            try { fn(); }
            catch (InvalidOperationException ex)
            {
                Check(ex.Message.Contains(expected) && !ex.Message.Contains("private-diagnostic"));
                return;
            }
            throw new Exception("Invalid plugin source was accepted");
        }

        // The test executable acts as gh.exe in a private PATH. No real account
        // or credentials are needed and no network request is made.
        static int Fixture(string[] args)
        {
            if (String.Join(" ", args) != "api --hostname github.com --method GET repos/" + Repo +
                "/contents/" + PathInRepo + "?ref=main" || Environment.GetEnvironmentVariable("GH_HOST") != "github.com"
                || Environment.GetEnvironmentVariable("GH_PROMPT_DISABLED") != "1") return 2;
            var mode = Environment.GetEnvironmentVariable(Mode);
            if (mode == "wait") Thread.Sleep(10000);
            if (mode == "missing" || mode == "error")
            {
                Console.Error.Write("private-diagnostic" + (mode == "missing" ? " (HTTP 404)" : ""));
                return 1;
            }
            if (mode == "invalid") { Console.Write("private-diagnostic"); return 0; }
            if (mode == "long") { Console.Write(new string('a', 2400000)); return 0; }
            var bytes = Encoding.UTF8.GetBytes("\uFEFF" + Package);
            if (mode == "broken") bytes = new byte[] { 0xc3, 0x28 };
            if (mode == "oversize") bytes = new byte[1048577];
            if (mode == "boundary") bytes = new byte[1048576];
            Console.Write(Json.Encode(new {
                path = mode == "path" ? "unexpected.json" : PathInRepo,
                type = mode == "type" ? "dir" : "file", encoding = mode == "encoding" ? "none" : "base64",
                size = bytes.Length + (mode == "size" ? 1 : 0),
                content = mode == "bad64" ? "private-diagnostic" : Convert.ToBase64String(bytes, Base64FormattingOptions.InsertLineBreaks)
            }));
            return 0;
        }

        static string Read(string mode)
        {
            Environment.SetEnvironmentVariable(Mode, mode);
            return PluginSource.Fetch(Repo, Id, None);
        }

        public static int Main(string[] args)
        {
            if (args.Length > 0) return Fixture(args);
            var dir = Directory.CreateDirectory(Path.Combine(AppDomain.CurrentDomain.BaseDirectory,
                "source-" + Guid.NewGuid().ToString("N"))).FullName;
            var project = Directory.CreateDirectory(Path.Combine(dir, "project")).FullName;
            Processes.Git(project, None, "init", "-q", "-b", "main");
            Reject(() => PluginSource.Repository(project, None), "origin");
            Processes.Git(project, None, "remote", "add", "origin", "git@github.com:" + Repo + ".git");
            Check(PluginSource.Repository(project, None) == Repo);
            Processes.Git(project, None, "remote", "set-url", "origin", "https://github.com/" + Repo);
            Check(PluginSource.Repository(project, None) == Repo);
            Processes.Git(project, None, "remote", "set-url", "--add", "origin", "https://github.com/other/project");
            Reject(() => PluginSource.Repository(project, None), "origin");
            Processes.Git(project, None, "config", "--replace-all", "remote.origin.url", "https://private-diagnostic@github.com/name/repo");
            Reject(() => PluginSource.Repository(project, None), "origin");
            Console.WriteLine("PASS plugin source resolves only a single GitHub origin");
            var prior = Environment.GetEnvironmentVariable("PATH");
            File.Copy(Assembly.GetExecutingAssembly().Location, Path.Combine(dir, "gh.exe"));
            Environment.SetEnvironmentVariable("PATH", dir);
            try
            {
                foreach (var repo in new[] { "../bad", "a/..", "a/.", "a/b/c", "a/b?ref=x", "a/b\n", "-x/a", "https://other/project" })
                    Reject(() => PluginSource.Fetch(repo, Id, None), "origin");
                foreach (var id in new[] { "../escape", "word/main", "bad?ref=dev", "a%2Fb", "one\n", "-x" })
                    Reject(() => PluginSource.Fetch(Repo, id, None), "ID");
                Check(Read("ok") == Package);
                Check(Read("boundary").Length == 1048576);
                foreach (var mode in new[] { "oversize", "long", "broken", "path", "type", "encoding", "size", "bad64", "invalid" })
                    Reject(() => Read(mode), "无效");
                Console.WriteLine("PASS fixed main endpoint, size limit, strict UTF-8, decoding and metadata checks");
                Reject(() => Read("missing"), "未发布");
                Reject(() => Read("error"), "登录");
                using (var stop = new CancellationTokenSource(400))
                {
                    Environment.SetEnvironmentVariable(Mode, "wait");
                    try { PluginSource.Fetch(Repo, Id, stop.Token); throw new Exception("Expected cancellation"); }
                    catch (OperationCanceledException) { Check(stop.IsCancellationRequested); }
                }
                Console.WriteLine("PASS offline CLI cancellation, private diagnostics and missing main package");
            }
            finally
            {
                Environment.SetEnvironmentVariable("PATH", prior);
                Environment.SetEnvironmentVariable(Mode, null);
            }
            return 0;
        }
    }
}
