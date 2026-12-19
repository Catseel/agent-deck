using System;
using System.IO;
using System.Linq;
using System.Threading;

namespace AgentDeck
{
    // Compile alongside src/*.cs with /main:AgentDeck.WorkspaceTests.
    // Place tests/FakeCodex.cs compiled as codex.exe next to the test executable.
    static class WorkspaceTests
    {
        static readonly string bin = AppDomain.CurrentDomain.BaseDirectory;
        static readonly string root = Path.Combine(Path.GetTempPath(), "ad-ws-" + Guid.NewGuid().ToString("N").Substring(0, 8));
        static readonly string project = Path.Combine(root, "普通 project");
        static readonly string home = Path.Combine(root, "data");
        static readonly object gate = new object();
        static readonly Team team = Team.Default();
        static readonly CancellationToken none = CancellationToken.None;
        static string Git(string dir, params string[] args) { return Processes.Git(dir, none, args); }
        static void Assert(bool ok, string meaning) { if (!ok) throw new Exception(meaning); }
        static Workspace Prepare(string path)
        {
            return Workspace.Prepare(path, Path.Combine(root, "snapshot"), none, Console.WriteLine);
        }

        static void Fixture(string path, string contents)
        {
            string full = Path.Combine(project, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full));
            File.WriteAllText(full, contents);
        }

        static void Plain()
        {
            Fixture("src/应用 demo.ts", "export default 1");
            Fixture("package.json", "{}");
            Fixture("node_modules/library/index.js", "");
            Fixture("nested/.gitignore", "不要*.txt\n");
            Fixture("nested/不要复制.txt", "ignored");
            Fixture(".gitignore", "ignored/\n");
            Fixture("ignored/me.py", "ignored");
            Fixture("api-key.txt", "test");
            Fixture("secrets.py", "test");
            Fixture("private.key", "test");
            Fixture("credentials.json", "{}");
            Fixture(".env.local", "test");
            Fixture("nested/repo/.git/config", "");
            Fixture("nested/repo/private.py", "");
            var snapshot = Prepare(project);
            var expected = new[] { ".gitignore", "nested/.gitignore", "package.json", "src/应用 demo.ts" };
            var tracked = Git(snapshot.Repository, "-c", "core.quotepath=false", "ls-files").Split(new[] {'\r','\n'}, StringSplitOptions.RemoveEmptyEntries);
            Assert(tracked.SequenceEqual(expected), "Snapshot files: " + String.Join(", ", tracked));
            Assert(!Directory.Exists(Path.Combine(snapshot.Repository, "ignored")), "Ignored content copied to snapshot");
            Assert(!File.Exists(Path.Combine(snapshot.Repository, "nested/不要复制.txt")), "Nested ignore not applied before copy");
            Assert(Git(snapshot.Repository, "remote") == "", "Remote added to snapshot");
            Assert(!Directory.Exists(Path.Combine(project, ".git")), "Source folder modified");
            Console.WriteLine("PASS snapshot, ignore rules, exclusions, Unicode, source isolation");
        }

        static void Commit(string path, string content)
        {
            File.WriteAllText(Path.Combine(path, "code.txt"), content);
            Git(path, "add", "code.txt");
            Git(path, "-c", "user.name=Fixture", "-c", "user.email=test@example.invalid", "-c", "commit.gpgSign=false", "commit", "-m", content);
        }

        static void Baselines()
        {
            string git = Path.Combine(root, "local");
            Directory.CreateDirectory(git);
            Git(git, "init", "-b", "other");
            bool empty = false;
            try { Prepare(git); } catch (InvalidOperationException ex) { empty = ex.Message.Contains("提交"); }
            Assert(empty, "Empty repo must not start");
            Commit(git, "first");
            string first = Git(git, "rev-parse", "HEAD");
            Assert(Prepare(git).Revision == first, "Expected local HEAD without main");
            Git(git, "branch", "main");
            Commit(git, "second");
            File.WriteAllText(Path.Combine(git, "code.txt"), "dirty");
            Assert(Prepare(git).Revision == first, "Expected main before HEAD");
            Git(git, "remote", "add", "origin", git);
            Assert(Prepare(git).Revision == first, "Expected origin/main");
            Git(git, "remote", "set-url", "origin", Path.Combine(root, "missing"));
            bool blocked = false;
            try { Prepare(git); } catch (InvalidOperationException ex) { blocked = ex.Message.Contains("fetch"); }
            Assert(blocked, "Failed fetch fell back to stale revision");
            Assert(File.ReadAllText(Path.Combine(git, "code.txt")) == "dirty", "Uncommitted changes lost");
            Console.WriteLine("PASS main, HEAD, fetch, failed fetch, uncommitted changes");
        }

        static Run TaskRun(ProjectEnvironment setup, string reader)
        {
            var r = new Run { repo = project, task = "analysis", reader = reader };
            int ticks = 0;
            using (var stop = new CancellationTokenSource())
                new Scheduler(team, r, gate, stop, Path.Combine(home, "work"), new LocalProviders(home), setup,
                    () => { Assert(Monitor.IsEntered(gate), "Missing task lock"); ++ticks; }).Execute();
            Assert(r.status == "done", "Task failed: " + r.outcome);
            Assert(ticks >= 2, "No task usage events");
            return r;
        }

        static void Tasks()
        {
            team.spacing = 0;
            var setup = new ProjectEnvironment(home, project, gate);
            setup.Begin(false);
            int ticks = 0;
            setup.Checkpoint = () => { Assert(Monitor.IsEntered(gate), "Missing setup lock"); ++ticks; };
            setup.Initialize(team, new LocalProviders(home), none);
            var state = setup.State;
            Assert(state.status == "failed" && state.detail.Contains("pnpm"), "Unsupported advanced setup: " + state.detail);
            Assert(ticks >= 2 && state.attempted && state.metered && state.tokens == 50 && state.input == 40
                && state.output == 10 && state.cached == 4, "Setup metering failure");
            var r = TaskRun(setup, "web");
            var s = r.steps.Single();
            Assert(s.attempted && s.metered && s.phase == "inspect" && s.tokens == 50 && s.input == 40 && s.output == 10 &&
                s.cached == 4 && !s.partial && s.result == r.outcome && Git(r.path, "status", "--porcelain") == "", "Inspect failed");
            var teamRun = TaskRun(setup, "");
            Assert(teamRun.Tokens == 300 && teamRun.steps.Count(x => x.attempted) == 6 && teamRun.steps.Single(x => x.phase == "verify").tokens == 0, "Wrong task usage");
            Assert(Git(teamRun.path, "diff", "--cached", "--name-only").Replace("\r", "") == "dev-1.txt\ndev-2.txt", "Missing patches");
            Assert(!Directory.Exists(Path.Combine(project, ".git")) && !File.Exists(Path.Combine(project, "dev-1.txt")), "Source project modified");
            Console.WriteLine("PASS unsupported setup recovery, single-agent read-only, team isolation, token checkpoints");
        }

        static void Main()
        {
            Assert(File.Exists(Path.Combine(bin, "codex.exe")), "Build the fake Codex fixture first");
            Environment.SetEnvironmentVariable("PATH", bin + ";" + Environment.GetEnvironmentVariable("PATH"));
            try
            {
                Directory.CreateDirectory(home);
                Plain();
                Baselines();
                Tasks();
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error.Message + "\n" + error.StackTrace);
                Environment.ExitCode = 1;
            }
        }
    }
}
