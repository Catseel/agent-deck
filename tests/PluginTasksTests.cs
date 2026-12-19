using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Map = System.Collections.Generic.Dictionary<string,object>;

namespace AgentDeck
{
    // Test-only entry points. Exercise the same locked methods as the plugin bridge.
    sealed partial class ConsoleHost
    {
        internal void AwaitFixture(string repo)
        {
            PinProject(repo);
            if (!SpinWait.SpinUntil(() => { lock (gate) return !env.checking; }, 15000))
                throw new Exception("FakeCodex probe timed out");
            if (!env.ready) throw new Exception(env.error);
        }

        internal Run Card(Map request, string owner = "cards")
        {
            lock (gate)
            {
                var reply = Json.Read<Map>(PluginTask(owner, request));
                Json.Require(reply.Str("id") == current.id && reply.Str("key") == request.Str("key") &&
                    reply.Str("status") == "running", "Invalid plugin dispatch reply");
                return current;
            }
        }

        internal string Cards(string owner)
        {
            lock (gate) return PluginRuns(owner);
        }
    }

    static class PluginTasksTests
    {
        static void Assert(bool ok, string why) { if (!ok) throw new Exception(why); }
        static void Reject(ConsoleHost host, object input, string owner = "cards")
        {
            try { host.Card(Json.Read<Map>(Json.Encode(input)), owner); }
            catch (InvalidOperationException) { return; }
            throw new Exception("Expected rejection " + Json.Encode(input));
        }

        static Run Execute(ConsoleHost host, object input, string status = "done")
        {
            var run = host.Card(Json.Read<Map>(Json.Encode(input)));
            Assert(SpinWait.SpinUntil(() => !host.Busy, 45000), "Timed out " + run.task);
            Assert(run.status == status, run.task + " " + run.stage + " " + run.outcome);
            Assert(!run.autoPublish && !run.allowDevelopment && !run.trustChecks && run.sharedWorkspace &&
                run.pullRequest == "" && run.commit == "", "Unexpected authority");
            return run;
        }

        static Run Card(ConsoleHost host, string card, params string[] parents)
        {
            return Execute(host, new { key = card, task = "PLUGIN_CARD/" + card, workers = new[] { "web" }, parents });
        }

        static void Main()
        {
            var bin = AppDomain.CurrentDomain.BaseDirectory;
            Environment.SetEnvironmentVariable("PATH", bin + ";" + Environment.GetEnvironmentVariable("PATH"));
            Assert(Processes.Find("codex.exe") == Path.Combine(bin, "codex.exe"), "Use local FakeCodex only");
            var root = Directory.CreateDirectory(Path.Combine(bin, Guid.NewGuid().ToString("N"))).FullName;
            var home = Directory.CreateDirectory(Path.Combine(root, "data")).FullName;
            var repo = Directory.CreateDirectory(Path.Combine(root, "repo")).FullName;
            Processes.Git(repo, CancellationToken.None, "init", "-q", "-b", "main");
            Processes.Git(repo, CancellationToken.None, "-c", "user.name=Fixture", "-c", "user.email=test@example.invalid",
                "commit", "-q", "--allow-empty", "-m", "base");
            var team = Team.Default();
            team.spacing = 0;
            foreach (var developer in team.agents.Where(a => a.role == "developer")) developer.rules = "SHARED_DEVELOPER";
            team.agents.Single(a => a.id == "qa").enabled = false;
            Json.Save(Path.Combine(home, "team.json"), team);
            Run seed, left, right, interrupted;
            using (var host = new ConsoleHost(home, repo))
            {
                Reject(host, new { key = "seed", task = "unbound" });
                host.AwaitFixture(repo);
                foreach (var field in new[] { "autoPublish", "targetPr", "trustChecks", "allowDevelopment", "model",
                    "repo", "path", "environment", "provider", "pluginId", "parentId" })
                    Reject(host, new Map { { "key", "sample" }, { "task", "test" }, { field, true } });
                Reject(host, new { key = "bad/key", task = "test" });
                Reject(host, new { key = "a", task = new string('x', 12001) });
                Reject(host, new { key = "a", task = "test", workers = new[] { "lead" } });
                Reject(host, new { key = "a", task = "test", workers = new[] { "qa" } });
                Reject(host, new { key = "a", task = "test", workers = new[] { "web", "web" } });
                Reject(host, new { key = "a", task = "test", parents = new[] { "../untrusted" } });
                Reject(host, new { key = "a", task = "test", reader = 1 });
                var inspect = Execute(host, new { key = "inspect", task = "read", reader = "@lead" });
                Assert(inspect.steps.Count == 1 && inspect.steps[0].phase == "route", "Lead not read-only");
                Reject(host, new { key = "a", task = "test", parents = new[] { inspect.id } });
                Execute(host, new { key = "route", task = "LEAD_WRITE", reader = "@lead" }, "failed");
                Console.WriteLine("PASS pinned scope, strict schema, read-only lead, disabled/fixed roles and no publish authority");
                seed = Card(host, "seed");
                Assert(seed.products.Count == 1 && !String.IsNullOrEmpty(seed.products[0].deltaHash), seed.recoveryNotice);
                Assert(seed.steps.Single(s => s.phase == "develop").id == "web" &&
                    seed.steps.All(s => s.path == seed.path), "Wrong developer or tree");
                Assert(!File.Exists(Path.Combine(repo, "seed.txt")), "Original repository was modified");
                Reject(host, new { key = "a", task = "test", parents = new[] { seed.id } }, "other");
                Reject(host, new { key = "seed", task = "test", retry = seed.id });
                left = Card(host, "left", seed.id);
                right = Card(host, "right", seed.id);
                interrupted = Execute(host, new { key = "recover", task = "PLUGIN_CARD/interrupted", parents = new[] { seed.id } }, "failed");
                Assert(interrupted.products.Single().count == 2, "Missing interrupted edits");
                Reject(host, new { key = "bad", task = "test", retry = interrupted.id });
                Reject(host, new { key = "bad", task = "test", parents = new[] { interrupted.id } });
                Assert(host.Cards("other") == "[]" && !host.Cards("cards").Contains(root.Replace("\\","\\\\")), "History leaked");
                Console.WriteLine("PASS scoped history and completed and interrupted patch capture");
            }
            var history = Path.Combine(home, "history");
            for (int i = 0; i < 32; ++i)
            {
                var unrelated = new Run { id = "20990101-000000-" + i.ToString("x6"), repo = root, pluginId = "cards",
                    pluginKey = "private", autoPublish = false, outcome = "not-visible" };
                Json.Save(Path.Combine(history, unrelated.id + ".json"), unrelated);
            }
            using (var host = new ConsoleHost(home, repo))
            {
                host.AwaitFixture(repo);
                var records = host.Cards("cards");
                Assert(records.Contains(seed.id) && !records.Contains("not-visible"), "Restart lost or leaked history");
                var joined = Card(host, "join", left.id, right.id);
                Assert(joined.products.Single().count == 4 && File.Exists(Path.Combine(joined.path, "join.txt")),
                    "Shared ancestor did not merge exactly once");
                var retry = Execute(host, new { key = "recover", task = "PLUGIN_CARD/retry", retry = interrupted.id });
                Assert(retry.products.Single().count == 3 && retry.pluginParents.Single() == seed.id, "Retry lost dependency");
                var next = Card(host, "join", left.id, right.id, retry.id);
                Assert(next.products.Single().count == 6, "Retried branch repeated the shared ancestor");
                Console.WriteLine("PASS durable history beyond 30, diamond graph, retry and downstream replay");
                var collision = Card(host, "collision", seed.id);
                var conflict = Execute(host, new { key = "conflict", task = "stop", parents = new[] { left.id, collision.id } }, "failed");
                Assert(conflict.steps.Count == 0 && conflict.stage == "dependencies" &&
                    Processes.Git(conflict.path, CancellationToken.None, "status", "--porcelain") == "", "Conflict left a partial tree");
                var revert = Card(host, "revert", seed.id);
                Assert(revert.products.Single().count == 0, "Full revert was not archived");
                var inspect = Execute(host, new { key = "read", task = "read", reader = "review", parents = new[] { revert.id } });
                Assert(!File.Exists(Path.Combine(inspect.path, "seed.txt")), "Inherited deletion was lost");
                File.AppendAllText(Recovery.VerifiedPath(home, seed, seed.products[0].deltaHash), "tampered");
                Reject(host, new { key = "changed", task = "test", parents = new[] { seed.id } });
                Console.WriteLine("PASS conflict atomicity, full revert, read-only input and tamper rejection");
            }
        }
    }
}
