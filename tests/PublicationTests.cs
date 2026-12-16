using System;
using System.IO;
using System.Linq;
using System.Threading;

namespace AgentDeck
{
    static class PublicationTests
    {
        static void Check(bool result, string message)
        {
            if (!result) throw new Exception(message);
        }
        static void MustStop(Action action)
        {
            try { action(); }
            catch (InvalidOperationException) { return; }
            throw new Exception("Expected publication to stop");
        }

        static void ExistingTarget(string root)
        {
            var path = Directory.CreateDirectory(Path.Combine(root, "pr with spaces")).FullName;
            var remote = Path.Combine(root, "existing.git");
            var token = CancellationToken.None;
            Func<string[],string> git = args => Processes.Git(path, token, args);
            git(new[] { "init", "-q", "-b", "main" });
            git(new[] { "config", "user.email", "test@example.invalid" });
            git(new[] { "config", "user.name", "Test" });
            git(new[] { "commit", "--allow-empty", "-m", "base" });
            git(new[] { "switch", "-c", "feature/352" });
            File.WriteAllText(Path.Combine(path, "api.txt"), "original api");
            File.WriteAllText(Path.Combine(path, "web.txt"), "original web");
            git(new[] { "add", "." });
            git(new[] { "commit", "-m", "existing PR implementation" });
            string head = git(new[] { "rev-parse", "HEAD" });
            git(new[] { "init", "-q", "--bare", remote });
            git(new[] { "remote", "add", "origin", remote });
            git(new[] { "push", "origin", "feature/352" });
            git(new[] { "switch", "main" });
            File.WriteAllText(Path.Combine(path, "main.txt"), "new on main");
            git(new[] { "add", "." });
            git(new[] { "commit", "-m", "new main" });
            var run = new Run { path = path, revision = git(new[] { "rev-parse", "HEAD" }), targetPr = 367, round = 2 };
            run.branch = "codex/deck-" + run.id;
            git(new[] { "switch", "-c", run.branch });
            const string url = "https://github.com/fixture/testing/pull/367";
            int sent = 0;
            bool fork = true, moved = false, staleGit = false, readbackOutage = false;
            string state = "OPEN";
            Func<string[],string> gh = args => {
                Check(args[1] == "view" && args[2] == "367" && args.Contains("fixture/testing"),
                    "Existing PR should be viewed by number only, never created or edited");
                if (readbackOutage && sent > 0) throw new InvalidOperationException("simulated failure after push");
                return Json.Encode(new { url, headRefName = "feature/352", baseRefName = "main", state,
                    headRefOid = moved ? run.revision : git(new[] { "--git-dir", remote, "rev-parse", "feature/352" }),
                    isDraft = true, isCrossRepository = fork });
            };
            Func<string[],string> transport = args => {
                if (args[0] == "remote" && args.Contains("get-url")) return "https://github.com/fixture/testing.git";
                if (args[0] == "ls-remote" && staleGit) return "";
                if (args[0] == "push")
                {
                    Check(args.Length == 3 && args[1] == "origin" && args[2] == run.commit + ":refs/heads/feature/352",
                        "Expected non-forced push to the existing branch");
                    ++sent;
                }
                return git(args);
            };
            Action prepare = () => TargetPull.Prepare(run, token, gh, transport);
            MustStop(prepare);
            fork = false;
            state = "CLOSED";
            MustStop(prepare);
            state = "OPEN";
            moved = true;
            MustStop(prepare);
            moved = false;
            prepare();
            Check(run.targetHead == head && run.targetBranch == "feature/352" && run.targetRepo == "fixture/testing"
                && run.targetDraft && run.targetTree == git(new[] { "write-tree" }) &&
                git(new[] { "rev-parse", "HEAD" }) == run.revision &&
                File.ReadAllText(Path.Combine(path, "api.txt")) == "original api" &&
                File.ReadAllText(Path.Combine(path, "web.txt")) == "original web" &&
                File.Exists(Path.Combine(path, "main.txt")), "Not all original PR and main changes were integrated");

            run.steps.Add(new Step { round = 1, phase = "review", status = "blocked" });
            run.steps.Add(new Step { round = 2, phase = "review", status = "done" });
            var final = new Step { round = 1, phase = "finish", status = "done" };
            run.steps.Add(final);
            run.reviewedTree = run.checkedTree = run.targetTree;
            run.checkStatus = "skipped";
            var pub = new Publication(run, new object(), token, gh, transport);
            Action publish = () => pub.Send(() => {});
            MustStop(publish); // A previous round's final check is insufficient.
            final.round = 2;
            publish();
            Check(run.pullRequest == url && sent == 0 && run.commit == "", "No-op should not push or create an empty commit");

            run.pullRequest = "";
            File.WriteAllText(Path.Combine(path, "api.txt"), "corrected api");
            git(new[] { "add", "api.txt" });
            run.reviewedTree = git(new[] { "write-tree" });
            MustStop(publish); // Approval is for a different tree.
            run.checkedTree = run.reviewedTree;
            run.checkStatus = "failed";
            MustStop(publish);
            run.checkStatus = "passed";

            string patch = Path.Combine(root, "result.patch");
            git(new[] { "diff", "--cached", "--binary", "--output=" + patch, "HEAD" });
            git(new[] { "apply", "--index", "-R", "--", patch });
            run.carry = new[] { patch };
            moved = true;
            MustStop(prepare);
            moved = false;
            prepare();
            Check(git(new[] { "status", "--porcelain" }) == "", "Inherited PR would be imported twice");
            git(new[] { "apply", "--index", "--", patch });
            Check(git(new[] { "write-tree" }) == run.reviewedTree, "Cumulative patch lost PR code");

            moved = true;
            MustStop(publish);
            moved = false;
            Check(sent == 0 && run.commit == "", "Changed PR head was not rejected");
            MustStop(() => pub.Send(() => state = "CLOSED"));
            Check(sent == 0 && run.commit != "", "PR was closed during archiving");
            state = "OPEN";
            staleGit = true;
            MustStop(publish);
            Check(sent == 0 && run.commit != "", "Missing branch should not be recreated");
            staleGit = false;
            readbackOutage = true;
            MustStop(publish);
            readbackOutage = false;
            publish();
            Check(sent == 1 && run.pullRequest == url && run.targetDraft &&
                git(new[] { "--git-dir", remote, "rev-parse", "feature/352" }) == run.commit &&
                git(new[] { "rev-parse", "HEAD^1" }) == head && git(new[] { "rev-parse", "HEAD^2" }) == run.revision &&
                git(new[] { "rev-parse", "HEAD^{tree}" }) == run.reviewedTree, "Wrong PR, draft state, parents or reviewed tree");
            Console.WriteLine("PASS pinned existing PR, cumulative resume, current-round verification, no-op, moving head, draft and retry");
        }

        static void InterruptedWorkers(string root)
        {
            var home = Directory.CreateDirectory(Path.Combine(root, "resume")).FullName;
            var repo = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
            var token = CancellationToken.None;
            Func<string[],string> git = args => Processes.Git(repo, token, args);
            git(new[] { "init", "-q", "-b", "main" });
            git(new[] { "config", "user.email", "test@example.invalid" });
            git(new[] { "config", "user.name", "Test" });
            git(new[] { "commit", "--allow-empty", "-m", "base" });
            var prior = new Run { repo = repo, revision = git(new[] { "rev-parse", "HEAD" }),
                status = "failed", stage = "integrate", ended = DateTime.Now.ToString("o"), round = 3 };
            prior.branch = "codex/deck-" + prior.id;
            var job = Path.Combine(home, "work", prior.id);
            prior.path = Path.Combine(job, "result");
            git(new[] { "worktree", "add", "-b", prior.branch, prior.path, prior.revision });
            File.WriteAllText(Path.Combine(prior.path, "common.txt"), "from PR");
            Processes.Git(prior.path, token, "add", ".");
            string inherited = Processes.Git(prior.path, token, "write-tree");
            File.WriteAllText(Path.Combine(prior.path, "integrated.txt"), "first worker");
            Processes.Git(prior.path, token, "add", ".");
            prior.steps.Add(new Step { round = 1, phase = "review", result = "obsolete" });
            prior.steps.Add(new Step { round = 2, phase = "review", result = "recent" });
            prior.steps.Add(new Step { round = 2, phase = "finish", result = "still open" });
            prior.steps.Add(new Step { round = 3, phase = "review", result = "" });
            var worker = Path.Combine(job, "dev-1");
            git(new[] { "worktree", "add", "--detach", worker, prior.revision });
            Processes.Git(worker, token, "read-tree", "-m", "-u", "HEAD", inherited);
            File.WriteAllText(Path.Combine(worker, "common.txt"), "fix to PR");
            File.WriteAllText(Path.Combine(worker, "local.txt"), "unfinished");
            prior.steps.Add(new Step { round = 3, phase = "develop", baseTree = inherited, path = worker, name = "API" });
            Recovery.Capture(home, prior, home);
            Check(prior.products.Count == 2 && Processes.Git(worker, token, "write-tree") == inherited,
                "Snapshot changed a worker index or dropped a product: " + prior.recoveryNotice);
            var item = prior.products.Single(p => p.key == "dev-1");
            Check(!String.IsNullOrEmpty(item.deltaHash) && item.deltaHash != item.hash, "Missing incremental archive");
            var both = new Run { repo = repo };
            Recovery.Configure(home, both, prior, "all", "continue");
            Check(both.reviewContext.Contains("recent") && both.reviewContext.Contains("still open")
                && !both.reviewContext.Contains("obsolete"), "Empty final round lost the last available review");
            var combined = Path.Combine(job, "both");
            git(new[] { "worktree", "add", "--detach", combined, prior.revision });
            Recovery.Apply(combined, both.carry, token);
            Check(File.ReadAllText(Path.Combine(combined, "common.txt")) == "fix to PR" &&
                File.Exists(Path.Combine(combined, "integrated.txt")) && File.Exists(Path.Combine(combined, "local.txt")) &&
                Processes.Git(combined, token, "diff", "--name-only") == "", "Incremental resume lost code");

            var single = Path.Combine(job, "one");
            git(new[] { "worktree", "add", "--detach", single, prior.revision });
            string delta = item.deltaHash;
            item.deltaHash = null;
            var legacy = new Run { repo = repo };
            Recovery.Configure(home, legacy, prior, "all", "continue");
            MustStop(() => Recovery.Apply(single, legacy.carry, token));
            item.deltaHash = delta;
            File.AppendAllText(both.carry.Last(), "bad checksum");
            MustStop(() => Recovery.Apply(single, both.carry, token));
            MustStop(() => Recovery.Configure(home, new Run { repo = repo }, prior, "all", "continue"));
            Check(Processes.Git(single, token, "status", "--porcelain") == "" &&
                Directory.GetFiles(job, "*.carry.index*").Length == 0, "Conflict left a partial index or temporary files");
            var only = new Run { repo = repo };
            Recovery.Configure(home, only, prior, "dev-1", "continue");
            Recovery.Apply(single, only.carry, token);
            Check(File.ReadAllText(Path.Combine(single, "common.txt")) == "fix to PR" &&
                !File.Exists(Path.Combine(single, "integrated.txt")) && File.Exists(Path.Combine(single, "local.txt")),
                "Single worker recovery must use the full snapshot");
            Console.WriteLine("PASS interrupted worker delta, standalone full snapshot, previous review, conflict and tamper protection");
        }

        public static void Main()
        {
            var bin = AppDomain.CurrentDomain.BaseDirectory;
            Environment.SetEnvironmentVariable("PATH", bin + ";" + Environment.GetEnvironmentVariable("PATH"));
            var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "deck-ship-" + Guid.NewGuid().ToString("N"))).FullName;
            ExistingTarget(root);
            InterruptedWorkers(root);
            var path = Directory.CreateDirectory(Path.Combine(root, "repo")).FullName;
            var remote = Path.Combine(root, "remote.git");
            var token = CancellationToken.None;
            var gate = new object();
            Func<string[],string> git = args => Processes.Git(path, token, args);
            git(new[]{"init","-q","-b","main"});
            git(new[]{"config","user.email","test@example.invalid"});
            git(new[]{"config","user.name","Test"});
            git(new[]{"commit","-q","--allow-empty","-m","base"});
            var run = new Run { path = path, revision = git(new[]{"rev-parse","HEAD"}) };

            var old = Directory.CreateDirectory(Path.Combine(root, "AgentDeckDesktop")).FullName;
            Json.Save(Path.Combine(old, "project.json"), new { repo = path });
            var prior = new ProjectEnvironment(old, path, gate, root);
            prior.Begin(false);
            prior.Initialize(Team.Default(), new LocalProviders(old), token);
            Check(prior.State.status == "ready", prior.State.detail);
            var borrowed = new ProjectEnvironment(Path.Combine(root,"other"), path, gate, root);
            Check(borrowed.State.status == "ready" && borrowed.State.tokens == 0 && !borrowed.State.attempted,
                "Did not borrow a compatible project plan without charging");
            Check(borrowed.Attach(path, run.revision, token, true) != null, "Reuse failed");
            File.WriteAllText(Path.Combine(path,"global.json"),"{}");
            git(new[]{"add","global.json"});
            git(new[]{"commit","-q","-m","new SDK policy"});
            Check(new ProjectEnvironment(Path.Combine(root,"other2"),path,gate,root).State.status == "idle", "Stale plan reused");
            Console.WriteLine("PASS same-project cache, manifest invalidation and no duplicated usage");

            git(new[]{"init","-q","--bare",remote});
            git(new[]{"remote","add","origin",remote});
            run.revision = git(new[]{"rev-parse","HEAD"});
            run.branch = "codex/deck-" + run.id;
            git(new[]{"switch","-c",run.branch});
            File.WriteAllText(Path.Combine(path,"test.txt"),"expected");
            git(new[]{"add","test.txt"});
            run.reviewedTree = git(new[]{"write-tree"});
            var review = new Step { phase = "review", status = "blocked" };
            run.steps.Add(review);
            run.steps.Add(new Step { phase = "finish", status = "done" });
            const string url = "https://github.com/fixture/testing/pull/7";
            const string github = "https://github.com/fixture/testing.git";
            int created = 0, sent = 0;
            bool failCreate = true, mismatch = false;
            Func<string[],string> gh = args => {
                var row = new { url, headRefName = run.branch, baseRefName = "main", headRefOid = run.commit,
                    state = "OPEN", isDraft = false, isCrossRepository = false };
                Check(args.Contains("fixture/testing") && !args.Contains("--draft"), "Wrong PR target");
                if (args[1] == "list") return created == 0 ? "[]" : Json.Encode(new[]{row});
                if (args[1] == "create")
                {
                    if (failCreate) throw new InvalidOperationException("simulated API outage");
                    Check(args.Contains("main") && args.Contains(run.branch), "Invalid PR base or head");
                    ++created;
                    return url;
                }
                Check(args[1] == "view", "Unexpected GitHub operation");
                return Json.Encode(row);
            };
            Func<string[],string> transport = args => {
                if (args[0] == "remote" && args.Contains("get-url"))
                    return mismatch && args.Contains("--push") ? "git@github.com:fixture/other.git" : github;
                if (args[0] == "push") ++sent;
                return git(args);
            };
            var pub = new Publication(run,gate,token,gh,transport);
            Action publish = () => pub.Send(() => {});
            MustStop(publish);
            review.status = "done";
            mismatch = true;
            MustStop(publish);
            mismatch = false;
            File.WriteAllText(Path.Combine(path,"test.txt"),"changed after approval");
            git(new[]{"add","test.txt"});
            MustStop(publish);
            Check(run.commit == "" && sent == 0, "Pushed unreviewed content");
            File.WriteAllText(Path.Combine(path,"test.txt"),"expected");
            git(new[]{"add","test.txt"});
            MustStop(publish);
            Check(sent == 1 && created == 0 && run.commit != "", "Missing recoverable commit");
            failCreate = false;
            publish();
            publish();
            Check(created == 1 && run.pullRequest == url && run.commit == git(new[]{"rev-parse","HEAD"}) &&
                git(new[]{"rev-parse","HEAD^"}) == run.revision &&
                git(new[]{"--git-dir",remote,"rev-parse",run.branch}) == run.commit, "Duplicate commit or PR");
            Check(Publication.Repository("git@github.com:user/repo.git") == "user/repo"
                && Publication.Repository("https://github.com/x/x.git\nhttps://github.com/y/y.git") == "", "Unexpected remote accepted");
            Console.WriteLine("PASS blocked review, wrong remote, changed index, local bare push, failed PR creation, ready PR readback and retry");
        }
    }
}
