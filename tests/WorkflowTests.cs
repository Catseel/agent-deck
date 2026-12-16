using System;
using System.Collections.Generic;
using System.Linq;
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

        static void Main()
        {
            TestLegacyMerge();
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
