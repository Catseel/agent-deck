using System;
using System.IO;
using System.Threading;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace AgentDeck
{
    static class ProfileTests
    {
        static void Check(bool success, string message)
        {
            if (!success) throw new Exception(message);
        }

        static void Reject(string root, params string[] args)
        {
            try { DesktopProfile.Resolve(args, root); }
            catch (ArgumentException) { return; }
            catch (InvalidOperationException) { return; }
            throw new Exception("Invalid project input opened a profile");
        }

        static void CheckStorage(DesktopProfile global, DesktopProfile a, DesktopProfile b)
        {
            var bin = AppDomain.CurrentDomain.BaseDirectory;
            Check(File.Exists(Path.Combine(bin, "codex.exe")), "Compile tests/FakeCodex.cs as codex.exe beside this test");
            Environment.SetEnvironmentVariable("PATH", bin + ";" + Environment.GetEnvironmentVariable("PATH"));
            var globalTeam = Path.Combine(global.Home, "team.json");
            Directory.CreateDirectory(global.Home);
            File.WriteAllText(globalTeam, "global placeholder");
            var edited = Team.Default();
            edited.agents[0].name = "独立主控";
            using (var x = new ConsoleHost(a.Home, a.Project))
            using (var y = new ConsoleHost(b.Home, b.Project))
            {
                x.PinProject(a.Project);
                y.PinProject(b.Project);
                x.Handle("/config", Json.Encode(edited));
                x.Handle("/draft", Json.Encode(new { repo = a.Project, task = "入口 A 草稿" }));
                var state = Json.Read<Map>(x.Handle("/state", "{}"));
                Check(Object.Equals(state.Get("pinned"), true) && state.Str("project") == a.Project, "Missing pin");
                var hidden = y.Handle("/state", "{}");
                Check(!hidden.Contains("入口 A 草稿") && !hidden.Contains("独立主控"), "Cross-project data leak");
                bool rejected = false;
                try { x.Handle("/project", Json.Encode(new { repo = b.Project })); }
                catch (InvalidOperationException) { rejected = true; }
                Check(rejected, "Project pin did not block switching");
                edited.agents[0].model = "fixture-model";
                edited.agents[0].budget = 1234;
                edited.checkMode = "critical";
                x.Handle("/config", Json.Encode(edited));
                var pack = Json.Encode(new { kind = "agent-producer.project-skill", version = 1, name = "示例技能", agents = new[] {
                    new { id = "lead", name = "技能主控", role = "manager", rules = "分工" },
                    new { id = "docs", name = "文档", role = "developer", rules = "修订" },
                    new { id = "review", name = "复核", role = "reviewer", rules = "审核" },
                    new { id = "env", name = "检查", role = "environment", rules = "只读" }
                } });
                foreach (var invalid in new[] { pack.Replace("示例技能\"", "示例技能\",\"allowNonBlocking\":true"),
                    pack.Replace("\"docs\"", "\"lead\""), pack.Replace("\"修订\"", "\"修订\",\"provider\":\"glm\"") })
                {
                    bool blocked = false;
                    try { x.Handle("/skill-install", invalid); }
                    catch (InvalidOperationException) { blocked = true; }
                    Check(blocked, "Invalid or privileged skill accepted");
                }
                var preview = Json.Read<ProjectSkill>(x.Handle("/skill-preview", pack));
                Check(preview.team.sharedWorkspace && preview.team.agents[0].model == "fixture-model" &&
                    preview.team.agents[0].budget == 1234 && preview.team.checkMode == "critical", "Lost local policy");
                Check(!File.Exists(Path.Combine(a.Home, "project-skill.json")), "Preview modified profile");
                x.Handle("/skill-install", pack);
                Check(!y.Handle("/state", "{}").Contains("示例技能"), "Skill leaked between projects");
            }
            using (var reopened = new ConsoleHost(a.Home, a.Project))
            {
                bool rejected = false;
                try { reopened.PinProject(b.Project); }
                catch (InvalidOperationException) { rejected = true; }
                Check(rejected, "Conflicting profile data was accepted");
                bool unbound = false;
                try { reopened.Handle("/skill-toggle", "{}"); }
                catch (InvalidOperationException) { unbound = true; }
                Check(unbound, "Unbound window could activate a skill");
                reopened.PinProject(a.Project);
                Check(reopened.Handle("/state", "{}").Contains("技能主控"), "Lost installed skill");
                reopened.Handle("/skill-toggle", "{}");
                Console.WriteLine("PASS skill validation, local overrides, project isolation, persistence and rollback");
                var persisted = reopened.Handle("/state", "{}");
                Check(persisted.Contains("独立主控") && persisted.Contains("入口 A 草稿"), "Lost profile data");
            }
            Check(File.ReadAllText(globalTeam) == "global placeholder", "Global team changed");
        }

        static void CheckTotals(DesktopProfile global, DesktopProfile a, DesktopProfile b)
        {
            var ledger = new UsageLedger(global.Home, message => { throw new Exception(message); });
            var empty = Json.Read<Map>(Json.Encode(ledger.AllProfiles()));
            Check((int)empty["profiles"] == 0 && !(bool)empty["incomplete"], "Counted empty profiles");
            var task = new Run { repo = "private-path", task = "private-note" };
            var step = new Step { name = "private-agent", model = "private-model", attempted = true, metered = true,
                tokens = 30, input = 26, output = 4, cached = 6 };
            task.steps.Add(step);
            ledger.TaskRun(task);
            var alpha = new UsageLedger(a.Home, message => { throw new Exception(message); });
            var beta = new UsageLedger(b.Home, message => { throw new Exception(message); });
            var agent = Team.Default().initializer;
            var setup = new SetupState { attempted = true, metered = true, tokens = 20, input = 15, output = 5, cached = 2 };
            alpha.Setup("first", a.Project, agent, setup);
            beta.Setup("second", b.Project, agent, setup);
            var projects = Path.Combine(global.Home, "projects");
            var unrelated = Directory.CreateDirectory(Path.Combine(projects, "other", "usage")).FullName;
            File.WriteAllText(Path.Combine(unrelated, "wrong.json"), "not a receipt");
            var idle = Directory.CreateDirectory(Path.Combine(projects, new string('A', 32))).FullName;
            File.WriteAllText(Path.Combine(idle, "team.json"), "not a receipt");
            var first = Json.Encode(ledger.AllProfiles());
            var result = Json.Read<Map>(first);
            Check(first == Json.Encode(ledger.AllProfiles()) && !first.Contains("private") && !first.Contains("示例") &&
                result.Count == 3 && result.Child("total").Count == 6, "Unexpected metadata or duplicate reads");
            Check(!Directory.Exists(Path.Combine(idle, "usage")), "Reading an idle profile created data");
            var total = result.Child("total");
            Check((int)result["profiles"] == 3 && !(bool)result["incomplete"] &&
                (int)total["tokens"] == 70 && (int)total["input"] == 56 && (int)total["output"] == 14 &&
                (int)total["cached"] == 10 && (int)total["count"] == 3, "Incorrect combined meters");
            setup.tokens = 35;
            setup.input = 30;
            setup.partial = true;
            alpha.Setup("first", a.Project, agent, setup);
            File.WriteAllText(Path.Combine(b.Home, "usage", "broken.json"), "{");
            File.WriteAllText(Path.Combine(global.Home, "usage", task.id + ".json"), "{");
            result = Json.Read<Map>(Json.Encode(ledger.AllProfiles()));
            total = result.Child("total");
            Check((bool)result["incomplete"] && (int)total["tokens"] == 85 &&
                (int)total["missing"] == 1 && (int)total["count"] == 3, "Damaged, cached or double-counted checkpoints");
            var local = Json.Read<Map>(Json.Encode(ledger.Summary(""))).Child("all").Child("total");
            Check((int)local["tokens"] == 30, "Aggregation polluted the default ledger");
            bool warned = false;
            var reopened = new UsageLedger(global.Home, message => warned = true);
            result = Json.Read<Map>(Json.Encode(reopened.AllProfiles()));
            Check(warned && (bool)result["incomplete"] && (int)result["profiles"] == 2 &&
                (int)result.Child("total")["tokens"] == 55, "Invalid default receipts were not excluded");
            Console.WriteLine("PASS combined receipt totals, missing data, no double counting, refresh and workspace privacy");
        }

        static void CheckImport(string root)
        {
            string repo = Directory.CreateDirectory(Path.Combine(root, "migration sample")).FullName;
            var profile = DesktopProfile.Resolve(new[] { "--project", repo }, root);
            Directory.CreateDirectory(profile.Home);
            Json.Save(Path.Combine(profile.Home, "project.json"), new { repo });
            var source = Path.Combine(root, "AgentDeckDesktop");
            var history = Directory.CreateDirectory(Path.Combine(source, "history")).FullName;
            const string id = "20260511-102015-abcdef";
            var result = Path.Combine(source, "work", id, "result");
            var token = CancellationToken.None;
            Processes.Git(repo, token, "init", "-q", "-b", "main");
            Processes.Git(repo, token, "-c", "user.name=Test", "-c", "user.email=test@example.invalid", "commit", "--allow-empty", "-m", "base");
            Processes.Git(repo, token, "worktree", "add", "-b", "codex/deck-" + id, result, "HEAD");
            File.WriteAllText(Path.Combine(result, "旧文件.txt"), "preserved");
            Processes.Git(result, token, "add", "-A");
            bool stopped = false;
            try { ImportDesktopHistory.Import(source, profile, true); }
            catch (InvalidOperationException) { stopped = true; }
            Check(stopped && !Directory.Exists(Path.Combine(profile.Home, "history")), "Imported active work");
            var original = new {
                id, repo, task = "sample", path = result, branch = "codex/deck-" + id,
                revision = Processes.Git(result, token, "rev-parse", "HEAD"),
                status = "blocked", stage = "finish", started = "2026-05-11T10:20:15+08:00", ended = "2026-05-11T10:22:23+08:00",
                steps = new object[] {
                    new { phase = "environment", model = "本地校验", metered = true, tokens = 0, status = "done" },
                    new { phase = "review", model = "fixture", metered = true, tokens = 30, input = 20, output = 10,
                        result = "please revise", status = "blocked" }
                }
            };
            var file = Path.Combine(history, id + ".json");
            Json.Save(file, original);
            Json.Save(Path.Combine(history, "other.json"), new { repo = "other" });
            Check(ImportDesktopHistory.Import(source, profile, false) == 2 && !Directory.Exists(Path.Combine(profile.Home, "recovery")), "Preview wrote data");
            Check(ImportDesktopHistory.Import(source, profile, true) == 2, "Missing import");
            Check(ImportDesktopHistory.Import(source, profile, true) == 0, "Duplicate import");
            var usage = Path.Combine(profile.Home, "usage", id + ".json");
            var receipt = Json.Read<Receipt>(File.ReadAllText(usage));
            Check(receipt.date == "2026-05-11" && receipt.meters.Length == 1 && receipt.meters[0].tokens == 30, "Lost usage details");
            Check(File.ReadAllText(file) == Json.Encode(original), "Changed source");
            using (var host = new ConsoleHost(profile.Home, repo))
            {
                host.PinProject(repo);
                var run = Json.Read<Run>(host.Handle("/continuation", Json.Encode(new { id })));
                Check(run.products.Count == 1 && run.products[0].files[0] == "旧文件.txt", "Lost patch " + run.recoveryNotice);
                Recovery.Configure(profile.Home, new Run { repo = repo }, run, "result", "fix");
                Check(host.Handle("/replies", Json.Encode(new { id, step = 1 })).Contains("please revise"), "Missing review");
            }
            var reordered = Json.Encode(new { meters = receipt.meters, date = receipt.date, project = receipt.project, kind = receipt.kind });
            File.WriteAllText(usage, reordered);
            Check(ImportDesktopHistory.Import(source, profile, true) == 0 && File.ReadAllText(usage) == reordered,
                "Equivalent receipt with a different property order was not skipped");
            Check(!ImportDesktopHistory.SameContent(Json.Read<Map>("{\"steps\":[1,2]}"), Json.Read<Map>("{\"steps\":[2,1]}")),
                "Step order must be preserved");
            var report = Path.Combine(profile.Home, "history", id + ".json");
            string imported = File.ReadAllText(report);
            File.WriteAllText(report, imported.Replace("please revise", "changed review"));
            stopped = false;
            try { ImportDesktopHistory.Import(source, profile, true); }
            catch (InvalidOperationException) { stopped = true; }
            Check(stopped && File.ReadAllText(report).Contains("changed review"), "Overwrote a different report");
            File.WriteAllText(report, imported);
            File.WriteAllText(usage, "{}");
            stopped = false;
            try { ImportDesktopHistory.Import(source, profile, true); }
            catch (InvalidOperationException) { stopped = true; }
            Check(stopped && File.ReadAllText(usage) == "{}", "Overwrote another receipt");
            Console.WriteLine("PASS pending import guard, project filter, review, patch, dated usage, duplicate and collision protection");
        }

        public static void Main()
        {
            string root = Path.Combine(Path.GetTempPath(), "deck-profiles-" + Guid.NewGuid().ToString("N"));
            string path = Directory.CreateDirectory(Path.Combine(root, "示例 Project")).FullName;
            string other = Directory.CreateDirectory(Path.Combine(root, "second", "示例 Project")).FullName;
            var global = DesktopProfile.Resolve(new string[0], root);
            var a = DesktopProfile.Resolve(new[] { "--project", path, "--name", "星马" }, root);
            var again = DesktopProfile.Resolve(new[] { "--name", "新名称", "--project", path.ToLowerInvariant() + @"\." }, root);
            var b = DesktopProfile.Resolve(new[] { "--project", other }, root);
            Check(global.Home == Path.Combine(root, "AgentDeckStudio") && global.EventName == @"Local\AgentDeck.Studio.Show"
                && global.Project == "", "Changed global profile");
            Check(a.Project == path && a.Name == "星马" && b.Name == "示例 Project", "Wrong project label");
            Check(a.Home == again.Home && a.EventName == again.EventName, "Path normalization failed");
            Check(a.Home != b.Home && a.Home != global.Home && b.Home != global.Home, "Profile overlap");
            Check(Path.GetDirectoryName(a.Home) == Path.Combine(global.Home, "projects"), "Unexpected storage directory");
            Check(!Directory.Exists(global.Home), "Resolution touched global data");
            bool first, second, duplicate;
            using (var x = new EventWaitHandle(false, EventResetMode.AutoReset, a.EventName, out first))
            using (var y = new EventWaitHandle(false, EventResetMode.AutoReset, b.EventName, out second))
            using (var z = new EventWaitHandle(false, EventResetMode.AutoReset, again.EventName, out duplicate))
            {
                Check(first && second && !duplicate, "Wrong project instance");
                z.Set();
                Check(x.WaitOne(0) && !y.WaitOne(0), "Activated unrelated window");
            }
            Reject(root, "--project", path, "--project", other);
            Reject(root, "--project", path, "--name", "   ");
            Reject(root, "--project", path, "--name");
            Reject(root, "--project", Path.GetPathRoot(path));
            Reject(root, "--project", "relative");
            Reject(root, "--project", other + @"\removed");
            Reject(root, "--name", "missing");
            Reject(root, "--unknown", path);
            Check(!Directory.Exists(global.Home), "Invalid input touched global data");
            CheckStorage(global, a, b);
            CheckTotals(global, a, b);
            CheckImport(root);
            Check(Directory.GetFileSystemEntries(path).Length == 0 && Directory.GetFileSystemEntries(other).Length == 0,
                "Opened project was modified");
            Console.WriteLine("PASS default data, named projects, single-instance isolation, malformed or missing paths");
            Console.WriteLine("PASS pinned project host, persistent drafts and team, no shared or project data changes");
        }
    }
}
