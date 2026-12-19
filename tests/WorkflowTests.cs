using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Map = System.Collections.Generic.Dictionary<string,object>;

namespace AgentDeck
{
    static class WorkflowTests
    {
        static void Assert(bool condition) { if (!condition) throw new Exception("Workflow assertion failed"); }
        static Map Record(string kind, string status, string id = "F1", string owner = "api")
        {
            return new Map { { "id", id }, { "priority", "P2" }, { "failedTests", 0 }, { "kind", kind }, { "owner", owner }, { "title", "Unit price" },
                { "proof", "save one valid fare row, then read it again" }, { "status", status } };
        }
        static void TestLegacyMerge()
        {
            var root = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(root);
            var token = System.Threading.CancellationToken.None;
            Func<string[],string> git = args => Processes.Git(root, token, args);
            git(new[] { "init", "-q", "-b", "main" });
            string file = System.IO.Path.Combine(root, "same.txt");
            System.IO.File.WriteAllText(file, "first\nA\nB\nC\nD\nE\nlast\n");
            git(new[] { "add", "same.txt" });
            git(new[] { "-c", "user.name=Test", "-c", "user.email=test@example.invalid", "commit", "-q", "-m", "main" });
            var main = git(new[] { "rev-parse", "HEAD" });
            Func<string,string> write = data => {
                System.IO.File.WriteAllText(file, data);
                git(new[] { "add", "same.txt" });
                return git(new[] { "write-tree" });
            };
            var legacy = write("legacy\nA\nB\nC\nD\nE\nlast\n");
            System.IO.File.WriteAllText(System.IO.Path.Combine(root, "new.txt"), "PR");
            git(new[] { "add", "new.txt" });
            var tip = write("first\nA\nB\nC\nD\nE\npr\n");
            string[] conflicts;
            var combined = Scheduler.MergeLegacy(root, root, main, legacy, tip, false, token, out conflicts);
            Assert(conflicts.Length == 0 && git(new[] { "show", combined + ":same.txt" }).Replace("\r","") == "legacy\nA\nB\nC\nD\nE\npr");
            var overlap = write("changed\nA\nB\nC\nD\nE\nlast\n");
            bool rejected = false;
            try { Scheduler.MergeLegacy(root, root, main, legacy, overlap, false, token, out conflicts); }
            catch (InvalidOperationException ex) { rejected = ex.Message.Contains("same.txt"); }
            Assert(rejected);
            var chosen = Scheduler.MergeLegacy(root, root, main, legacy, overlap, true, token, out conflicts);
            Assert(conflicts.Single() == "same.txt" && git(new[] { "show", chosen + ":same.txt" }).StartsWith("legacy")
                && git(new[] { "show", chosen + ":new.txt" }) == "PR");
            Assert(git(new[] { "write-tree" }) == overlap && git(new[] { "rev-parse", "HEAD" }) == main);
            Func<string,string,string> tipOf = (tree, parent) => git(new[] { "-c", "user.name=Test", "-c", "user.email=test@example.invalid", "commit-tree", tree, "-p", parent, "-m", "test" });
            var run = new Run { path = root, revision = tipOf(legacy, main), carry = new[] { "test" } };
            var head = tipOf(overlap, main);
            bool refused = false;
            try { TargetPull.CombinedTree(run, head, token); }
            catch (InvalidOperationException ex) { refused = ex.Message.Contains("same.txt"); }
            Assert(refused);
            run.preferInherited = true;
            Assert(TargetPull.CombinedTree(run, head, token) == overlap && run.mainConflicts.Single() == "same.txt");
            Assert(run.resolutionBase == run.revision);
            Console.WriteLine("PASS three-way legacy PR imports, conflict refusal and explicit resolution");
        }

        static void TestSharedWorkspace()
        {
            var bin = AppDomain.CurrentDomain.BaseDirectory;
            var fake = Path.Combine(bin, "codex.exe");
            Assert(File.Exists(fake));
            Environment.SetEnvironmentVariable("PATH", bin + ";" + Environment.GetEnvironmentVariable("PATH"));
            Assert(Processes.Find("codex.exe") == fake);
            var home = Directory.CreateDirectory(Path.Combine(bin, Guid.NewGuid().ToString("N"))).FullName;
            var repo = Directory.CreateDirectory(Path.Combine(home, "project")).FullName;
            var token = CancellationToken.None;
            Processes.Git(repo, token, "init", "-q", "-b", "main");
            Processes.Git(repo, token, "-c", "user.name=Test", "-c", "user.email=test@example.invalid",
                "commit", "--allow-empty", "-q", "-m", "base");
            var team = Team.Default();
            team.sharedWorkspace = true;
            team.spacing = 0;
            team.maxRounds = 3;
            team.agents = team.agents.OrderByDescending(a => a.id == "qa").ToList();
            foreach (var a in team.agents.Where(a => a.role == "developer")) a.rules = "SHARED_DEVELOPER";
            team.Validate();
            var gate = new object();
            var setup = new ProjectEnvironment(home, repo, gate, home);
            Func<string,Run> execute = mode => {
                var run = new Run { repo = repo, task = "SHARED_HANDOFF " + mode, autoPublish = false };
                using (var stop = new CancellationTokenSource())
                {
                    new Scheduler(team, run, gate, stop, Path.Combine(home, "work"), new LocalProviders(home), setup,
                        archive: step => {
                            if (step.phase != "develop" || step.id != "web") return;
                            if (mode == "STAGE") Processes.Git(step.path, token, "add", "relay.txt");
                            if (mode == "CANCEL") stop.Cancel();
                        }).Execute();
                }
                return run;
            };
            var done = execute("NORMAL");
            if (done.status != "done") throw new Exception("Shared handoff failed: " + done.outcome);
            var jobs = done.steps.Where(s => s.phase == "develop").ToArray();
            Assert(String.Join(",", jobs.Select(s => s.id)) == "web,api,qa");
            Assert(jobs.All(s => s.path == done.path && s.integrated) && jobs.Select(s => s.baseTree).Distinct().Count() == 3);
            Assert(!Directory.Exists(Path.Combine(Path.GetDirectoryName(done.path), "dev-1")));
            Assert(Processes.Git(done.path, token, "show", ":relay.txt") == "web+api");
            Assert(Processes.Git(done.path, token, "show", ":checked.txt") == "qa");
            Assert(done.checkedTree == done.reviewedTree && done.checkedTree == Processes.Git(done.path, token, "write-tree"));
            Assert(String.Join(",", done.steps.SkipWhile(s => s.phase != "verify").Select(s => s.phase)) == "verify,review,finish");
            Assert(!File.Exists(Path.Combine(repo, "relay.txt")));
            Console.WriteLine("PASS shared isolated result, deterministic handoff, QA last, verification and dual review");

            var failed = execute("INTERRUPT_RELAY");
            Assert(failed.status == "failed" && failed.steps.Last().id == "api");
            Recovery.Capture(home, failed, home);
            Assert(failed.products.Single().key == "result" && failed.products[0].count == 2);
            Assert(Processes.Git(failed.path, token, "show", ":relay.txt") == "web");
            Assert(File.ReadAllText(Path.Combine(failed.path, "relay.txt")) == "web+api");
            var next = new Run { repo = repo };
            Recovery.Configure(home, next, failed, "", "resume");
            Assert(next.carry.Length == 1);
            var restore = Path.Combine(home, "resume");
            Processes.Git(repo, token, "worktree", "add", "--detach", restore, "HEAD");
            Recovery.Apply(restore, next.carry, token);
            Assert(Processes.Git(restore, token, "show", ":relay.txt") == "web+api");
            Assert(Processes.Git(restore, token, "show", ":partial.txt") == "partial");
            Console.WriteLine("PASS shared interruption archives one cumulative patch without disturbing the original index");

            // The second developer can leave an unborn nested repository which
            // prevents git add, and even stage unrelated edits before interruption.
            var broken = execute("INTERRUPT_RELAY");
            Processes.Git(broken.path, token, "add", "relay.txt");
            Processes.Git(broken.path, token, "init", "-q", "nested");
            Recovery.Capture(home, broken, home);
            Assert(broken.products.Single().key == "result" && broken.products[0].count == 1);
            Assert(broken.recoveryNotice.Contains("未归档") && broken.recoveryNotice.Contains("原共享工作树"));
            Assert(Processes.Git(broken.path, token, "show", ":relay.txt") == "web+api");
            Assert(File.Exists(Path.Combine(broken.path, "partial.txt")));
            var fallback = new Run { repo = repo };
            Recovery.Configure(home, fallback, broken, "", "resume prior handoff");
            Assert(fallback.carry.Length == 1);
            var prior = Path.Combine(home, "prior");
            Processes.Git(repo, token, "worktree", "add", "--detach", prior, "HEAD");
            Recovery.Apply(prior, fallback.carry, token);
            Assert(Processes.Git(prior, token, "show", ":relay.txt") == "web");
            Assert(!File.Exists(Path.Combine(prior, "partial.txt")));

            var reverted = execute("INTERRUPT_RELAY");
            File.Delete(Path.Combine(reverted.path, "relay.txt"));
            File.Delete(Path.Combine(reverted.path, "partial.txt"));
            Recovery.Capture(home, reverted, home);
            Assert(reverted.products.Count == 0 && reverted.recoveryNotice == "");
            Assert(Processes.Git(reverted.path, token, "show", ":relay.txt") == "web");
            Console.WriteLine("PASS unstaged snapshot failure restores only the prior handoff, intentional empty revert stays empty");

            var changed = execute("STAGE");
            Assert(changed.status == "failed" && changed.steps.Last().status == "failed" && changed.outcome.Contains("暂存区"));
            var cancelled = execute("CANCEL");
            Assert(cancelled.status == "stopped" && cancelled.steps.Last().id == "web");
            var repeated = execute("ISSUE_POLICY");
            Assert(repeated.status == "blocked" && repeated.round == 2 && repeated.outcome.Contains("停止重复调用"));
            Assert(repeated.steps.Count(s => s.phase == "review") == 1 && repeated.steps.Last().id == "api");
            Console.WriteLine("PASS shared index guard, cancellation and unchanged repair stop");
        }

        static void Main()
        {
            TestLegacyMerge();
            TestSharedWorkspace();
            var team = Team.Default();
            team.Validate();
            Assert(team.maxRounds == 1 && team.totalBudget == 0 && team.checkMode == "auto");
            var members = team.agents.Where(a => a.role == "developer").ToArray();
            var first = Scheduler.Reconcile(new Finding[0], new[] { Record("regression","open"),
                Record("existing","open","F2","web") }, 1);
            var plan = Scheduler.RepairPlan(members, first);
            Assert(plan.Count == 1 && plan.ContainsKey("api") && plan["api"].Contains("F1"));
            var second = Scheduler.Reconcile(first, new[] { Record("regression", "resolved") }, 2);
            Assert(first.First().status == "open" && second.First().firstRound == 1 && second.Count == 2);
            Assert(Scheduler.RepairPlan(members, second).Count == 0);
            var blocked = Scheduler.Reconcile(first, new[] { Record("environment","open","F3") }, 2);
            Assert(Scheduler.RepairPlan(members, blocked).Count == 0);
            var stale = Scheduler.Reconcile(first, new[] { Record("missing","open","F1","gone") }, 2);
            Assert(Scheduler.RepairPlan(members, stale).Count == 0);
            var old = new Run { repo = "local", status = "blocked", ended = "now", round = 2, findings = first,
                targetPr = 367, targetHead = "abc", targetBranch = "fix", targetRepo = "org/repo" };
            var next = new Run { repo = "local" };
            Recovery.Configure("unused", next, old, "none", "fix");
            Assert(next.round == 3 && next.findings.Count == 2 && next.targetPr == 367 && next.targetHead == "abc");
            bool refused = false;
            try { Recovery.Configure("unused", new Run { repo = "local", targetPr = 123 }, old, "none", "fix"); }
            catch (InvalidOperationException) { refused = true; }
            Assert(refused);
            Console.WriteLine("PASS defect lifecycle, manual continuation, PR lock and targeted routing");
        }
    }
}
