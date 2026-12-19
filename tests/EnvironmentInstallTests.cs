using System;
using System.IO;
using System.Linq;
using System.Threading;

namespace AgentDeck
{
    // A fake node.exe exercises the real process boundary without network or a model.
    static class EnvironmentInstallTests
    {
        static void Check(bool result, string message)
        {
            if (!result) throw new Exception(message);
        }

        static string Git(string repo, params string[] args)
        {
            return Processes.Git(repo, CancellationToken.None, args);
        }

        static int Node(string[] args)
        {
            if (args.Length == 1 && args[0] == "--version") { Console.WriteLine("v22.18.0"); return 0; }
            if (args.Length < 2 || !args[0].EndsWith("pnpm.cjs") || !File.Exists(args[0])) return 1;
            if (args[1] == "--version") { Console.WriteLine("1.2.789"); return 0; }
            if (args[1] != "install" || !args.Contains("--ignore-scripts") || !args.Contains("--ignore-pnpmfile") ||
                !args.Contains("--frozen-lockfile") || !args.Contains("--offline") || !File.Exists("pnpm-lock.yaml")) return 1;
            if (Environment.CurrentDirectory.EndsWith("deps") &&
                Environment.GetEnvironmentVariable("npm_config_registry") != "https://registry.npmmirror.com/") return 1;
            Directory.CreateDirectory("node_modules");
            Directory.CreateDirectory(args[Array.IndexOf(args, "--store-dir") + 1]);
            return 0;
        }

        static int Main(string[] args)
        {
            if (args.Length != 0) return Node(args);
            var dir = Path.Combine(Environment.CurrentDirectory, ".tmp-deck-inst-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            var repo = Directory.CreateDirectory(Path.Combine(dir, "source")).FullName;
            var home = Directory.CreateDirectory(Path.Combine(dir, "data")).FullName;
            var tools = Directory.CreateDirectory(Path.Combine(dir, "local tools")).FullName;
            var oldPath = Environment.GetEnvironmentVariable("PATH");
            try
            {
                var node = Path.Combine(tools, "node.exe");
                File.Copy(typeof(EnvironmentInstallTests).Assembly.Location, node);
                Environment.SetEnvironmentVariable("PATH", tools + ";" + oldPath);
                var package = Path.Combine(tools, @"node_modules\pnpm");
                Directory.CreateDirectory(Path.Combine(package, "bin"));
                File.WriteAllText(Path.Combine(package, "package.json"), @"{""name"":""pnpm"",""version"":""1.2.789""}");
                var cli = Path.Combine(package, @"bin\pnpm.cjs");
                File.WriteAllText(cli, "// local fixture");
                Git(repo, "init", "-q", "-b", "main");
                File.WriteAllText(Path.Combine(repo, ".gitignore"), "node_modules/\n");
                File.WriteAllText(Path.Combine(repo, "package.json"), @"{""packageManager"":""pnpm@1.2.789"",""dependencies"":{""test"":""1.0.0""}}");
                File.WriteAllText(Path.Combine(repo, "pnpm-lock.yaml"), "lockfileVersion: '9.0'");
                Git(repo, "add", ".");
                Git(repo, "-c", "user.name=Fixture", "-c", "user.email=test@example.invalid", "commit", "-qm", "manifest");
                File.WriteAllText(Path.Combine(repo, "package.json"), "uncommitted");
                using (Storage.Open(home))
                {
                    var setup = new ProjectEnvironment(home, repo, new object());
                    setup.Begin(false, true);
                    setup.Initialize(null, null, CancellationToken.None, false, true);
                    var s = setup.State;
                    Check(s.automatic && s.status == "ready" && !s.attempted && s.tokens == 0 && s.cli == cli, s.detail);
                    Check(s.storeOnly && s.node == "v22.18.0" && s.frontend == "." && s.pnpm == "1.2.789", "wrong versions");
                    Check(!Directory.Exists(Path.Combine(repo, "node_modules")) &&
                        File.ReadAllText(Path.Combine(repo, "package.json")) == "uncommitted", "touched source");
                    Check(Git(repo, "worktree", "list", "--porcelain").Split('\n').Count(x => x.StartsWith("worktree ")) == 1,
                        "temporary checkout leaked");
                    setup.Begin(false, true);
                    setup.Initialize(null, null, new CancellationToken(true));
                    Check(setup.LastInstall.status == "stopped" && setup.State == s, "stop lost the active environment");
                    var loaded = new ProjectEnvironment(home, repo, new object());
                    Check(loaded.State.status == "ready", "stop lost ready environment");
                    var work = Path.Combine(dir, "task");
                    Git(repo, "worktree", "add", "--detach", work, s.revision);
                    var env = loaded.Attach(work, s.revision, CancellationToken.None, true);
                    Check(env != null && !env.ContainsKey("npm_config_registry") && env["AGENTDECK_PNPM"] == cli && env["AGENTDECK_NODE"] == node &&
                        Directory.Exists(Path.Combine(work, "node_modules")), "offline task reuse failed");
                    Git(repo, "worktree", "remove", work);
                    File.Delete(Path.Combine(repo, "pnpm-lock.yaml"));
                    Git(repo, "-c", "user.name=Fixture", "-c", "user.email=test@example.invalid", "commit", "-qam", "no lock");
                    loaded.Begin(false, true);
                    loaded.Initialize(null, null, CancellationToken.None);
                    Check(loaded.LastInstall.status == "failed" && loaded.LastInstall.detail.Contains("pnpm-lock.yaml")
                        && loaded.State.status == "ready", "unsupported install replaced ready state");
                }
                Console.WriteLine("PASS deterministic install, no AI, cancellation, offline task reuse and source protection");
                return 0;
            }
            finally
            {
                Environment.SetEnvironmentVariable("PATH", oldPath);
                // Git stores loose objects as read-only files on Windows.
                foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                    File.SetAttributes(file, FileAttributes.Normal);
                Directory.Delete(dir, true);
            }
        }
    }
}
