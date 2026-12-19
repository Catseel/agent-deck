using System;
using System.Collections;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace AgentDeck
{
    static class PluginCenterTests
    {
        const string Id = "test-board", Source = "example/sample";

        static void Check(bool condition, string reason)
        {
            if (!condition) throw new Exception(reason);
        }

        static void Reject(Action action, string reason)
        {
            try { action(); }
            catch (InvalidOperationException) { return; }
            throw new Exception("Expected rejection: " + reason);
        }

        static string Pack(string release, string code, bool copy = false)
        {
            var entry = new Map {
                {"kind", "agent-producer.plugin"}, {"version", 1}, {"id", Id}, {"name", "看板"},
                {"description", "测试"}, {"html", "<main></main>"}, {"css", ""}, {"script", code},
                {"capabilities", copy ? new[] {"storage","attachments","copy"} : new[] {"storage","attachments"}}
            };
            if (release != null) entry["release"] = release;
            return Json.Encode(entry);
        }

        static string Call(ConsoleHost host, string command, object body = null)
        {
            return host.Handle("/plugin-" + command, Json.Encode(body ?? new { id = Id }));
        }

        static Map State(ConsoleHost host)
        {
            var all = Json.Read<Map>(host.Handle("/state", "{}"));
            return ((IList)all["plugins"]).Cast<Map>().Single(x => x.Str("id") == Id);
        }

        static string Session(ConsoleHost host)
        {
            return Json.Read<Map>(Call(host, "open")).Str("session");
        }

        static void Change(ConsoleHost host, Map current, Map target, bool approve = false, string action = "upgrade")
        {
            Check(target != null && target.Str("fingerprint") != "", "Missing " + action + " candidate");
            Call(host, action, new { id = Id, current = current.Str("fingerprint"), fingerprint = target.Str("fingerprint"), approve });
        }

        static void VerifyData(ConsoleHost host, string file)
        {
            var session = Session(host);
            var loaded = Json.Read<Map>(Call(host, "load", new { id = Id, session }));
            Check(loaded.Child("value").Str("order") == "订单一", "Lost record");
            var saved = Json.Read<Map>(Call(host, "download", new { id = Id, session, data = new { id = file } }));
            Check(saved.Str("name") == "材料.txt" && saved.Str("base64") == "YQ==", "Lost attachment");
        }

        // Block the fake source until the UI has queried state and attempted a second request.
        static void ConcurrentCheck(ConsoleHost host)
        {
            using (var entered = new ManualResetEventSlim())
            using (var finish = new ManualResetEventSlim())
            {
                host.PluginFetch = (repo, id, stop) => {
                    entered.Set();
                    Check(finish.Wait(10000, stop), "Test source timed out");
                    return Pack("1.9.0", "void 2");
                };
                var checking = Task.Run(() => Call(host, "refresh"));
                try
                {
                    Check(entered.Wait(10000), "Refresh did not reach test source");
                    Check(Object.Equals(State(host).Get("checking"), true), "UI not responsive while checking");
                    Reject(() => Call(host, "refresh"), "concurrent refresh");
                }
                finally { finish.Set(); }
                Check(checking.Wait(10000), "Refresh did not finish");
                Check(Object.Equals(State(host).Get("checking"), false), "Checking flag not cleared");
            }
        }

        static void AutomaticChecks(string home, string project)
        {
            var now = DateTime.UtcNow;
            var schedule = new PluginUpdates { CheckedAt = now.ToString("o", CultureInfo.InvariantCulture) };
            Check(!schedule.Due(now.AddMinutes(359)) && schedule.Due(now.AddHours(6)), "Successful check interval");
            schedule.Error = "Offline";
            Check(!schedule.Due(now.AddMinutes(59)) && schedule.Due(now.AddHours(1)), "Failed check backoff");

            int calls = 0;
            Func<string,string,CancellationToken,string> fetch = (repo, id, stop) => {
                Interlocked.Increment(ref calls);
                return Pack("2.0.0", "void 2");
            };
            using (var host = new ConsoleHost(home, project))
            {
                host.PluginFetch = fetch;
                host.PinProject(project);
                Call(host, "install", new { package = Pack("1.0.0", "void 1") });
                Call(host, "toggle");
                Call(host, "subscribe", new { id = Id, source = Source });
                host.CheckDuePlugins();
                Check(calls == 0, "Disabled plugin checked automatically");
                Call(host, "auto", new { id = Id, enabled = false });
                Call(host, "toggle");
                host.CheckDuePlugins();
                Check(calls == 0, "Manual-only plugin checked automatically");
                Call(host, "auto", new { id = Id, enabled = true });
                Check(SpinWait.SpinUntil(() => {
                    host.CheckDuePlugins();
                    return State(host).Child("available") != null;
                }, 5000), "Missing auto-check candidate");
                host.CheckDuePlugins();
                Check(calls == 1 && State(host).Str("release") == "1.0.0", "Auto-check fetched twice or installed");
            }
            using (var host = new ConsoleHost(home, project))
            {
                host.PluginFetch = fetch;
                host.PinProject(project);
                var state = State(host);
                Check(state.Child("available").Str("release") == "2.0.0", "Candidate lost on restart");
                Change(host, state, state.Child("available"));
                Check(calls == 1 && State(host).Str("release") == "2.0.0", "Upgrade did not use staged version");
                state = State(host);
                Change(host, state, state.Child("previous"), false, "rollback");
                host.CheckDuePlugins();
                state = State(host);
                Check(state.Str("release") == "1.0.0" && state.Child("available").Str("release") == "2.0.0",
                    "Rolled-back plugin cannot be updated again");
                Change(host, state, state.Child("available"));
                Check(calls == 2 && State(host).Str("release") == "2.0.0", "Re-upgrade failed");
            }
            Console.WriteLine("PASS automatic check intervals, opt-out, disabled plugin, restart with pending update and re-upgrade");
        }

        static void Main()
        {
            var bin = AppDomain.CurrentDomain.BaseDirectory;
            Environment.SetEnvironmentVariable("PATH", bin + ";" + Environment.GetEnvironmentVariable("PATH"));
            Check(Processes.Find("codex.exe") == Path.Combine(bin, "codex.exe"), "Use local FakeCodex only");
            var root = Path.Combine(bin, "center-" + Guid.NewGuid().ToString("N"));
            var home = Path.Combine(root, "data");
            var project = Directory.CreateDirectory(Path.Combine(root, "project")).FullName;
            Processes.Git(project, CancellationToken.None, "init", "-q", "-b", "main");
            Processes.Git(project, CancellationToken.None, "remote", "add", "origin", "https://github.com/" + Source + ".git");
            AutomaticChecks(Path.Combine(root, "auto", "data"), project);

            // Start with the on-disk schema written by the original plugin host.
            var folder = Directory.CreateDirectory(Path.Combine(home, "plugins", "app-" + Id)).FullName;
            string remote = Pack(null, "void 0"), file;
            Json.Save(Path.Combine(folder, "installed.json"), new { package = remote, enabled = true });
            using (var host = new ConsoleHost(home, project))
            {
                Func<string,string,CancellationToken,string> fetch = (repo, plugin, token) => {
                    Check(repo == Source && plugin == Id, "Wrong subscription");
                    if (remote == null) throw new InvalidOperationException("Offline");
                    return remote;
                };
                host.PluginFetch = fetch;
                host.PinProject(project);
                var old = State(host);
                Check(old.Str("release") != "" && old.Str("fingerprint") != "" && old.Str("source") == "", "Legacy metadata");
                Reject(() => Call(host, "refresh"), "no subscription");
                Check(Json.Read<Map>(Call(host, "origin")).Str("source") == Source, "Unexpected origin");
                Reject(() => Call(host, "subscribe", new { id = Id, source = "unrelated/repo" }), "source substitution");
                Call(host, "subscribe", new { id = Id, source = Source });
                Check(Object.Equals(State(host).Get("autoCheck"), true), "Automatic checks not enabled");
                Call(host, "auto", new { id = Id, enabled = false });
                Call(host, "refresh");
                var same = State(host);
                Check(same.Child("available") == null && same.Str("checkedAt") != "" && same.Str("updateError") == "", "Same package");

                var session = Session(host);
                Call(host, "save", new { id = Id, session, data = new { revision = "", value = new { order = "订单一" } } });
                file = Json.Read<Map>(Call(host, "attach", new { id = Id, session, data = new { name = "材料.txt", base64 = "YQ==" } })).Str("id");
                remote = Pack(null, "void 1");
                Call(host, "refresh");
                var legacy = State(host).Child("available");
                Check(legacy != null && legacy.Str("fingerprint") != old.Str("fingerprint"), "Missing legacy update");
                Check(host.PluginFrame(session).script == "void 0", "Checking installed code without approval");
                Change(host, old, legacy);
                Check(host.PluginFrame(session) == null, "Old frame still available");
                Reject(() => Call(host, "load", new { id = Id, session }), "stale plugin session");
                Check(host.PluginFrame(Session(host)).script == "void 1", "Wrong installed code");
                VerifyData(host, file);
                Console.WriteLine("PASS legacy plugin, origin binding, manual check, one-click upgrade and session revocation");

                ConcurrentCheck(host);
                host.PluginFetch = fetch;
                var active = State(host);
                var first = active.Child("available");
                Check(first.Str("release") == "1.9.0", "No semantic release");
                remote = Pack("1.9.1", "void 3");
                Call(host, "refresh");
                var next = State(host).Child("available");
                Reject(() => Change(host, active, first), "outdated candidate");
                Reject(() => Change(host, old, next), "outdated installed version");
                Change(host, active, next);
                var current = State(host);
                Check(current.Str("release") == "1.9.1" && current.Child("available") == null, "Upgrade did not consume candidate");
                Console.WriteLine("PASS concurrent refresh guard, stale candidates and installed version checks");

                foreach (var invalid in new[] { null, Pack("2.0.0", "void 4").Replace(Id, "other-board"),
                    Pack("1.9.0", "void 4"), Pack("1.9.1", "void 4"), Pack("1.10.0", "void 4").Replace("storage", "shell") })
                {
                    remote = invalid;
                    Call(host, "refresh");
                    var result = State(host);
                    Check(result.Child("available") == null && result.Str("fingerprint") == current.Str("fingerprint"),
                        "Invalid update accepted");
                    if (invalid == null) Check(result.Str("updateError") != "", "Offline status missing");
                }
                remote = Pack("1.10.0", "void 5", true);
                Call(host, "refresh");
                var higher = State(host).Child("available");
                Check(higher.Str("release") == "1.10.0" && State(host).Str("updateError") == "", "Numeric ordering or recovery");
                Processes.Git(project, CancellationToken.None, "remote", "set-url", "origin", "https://github.com/example/changed.git");
                Reject(() => Change(host, current, higher, true), "origin changed after preview");
                Call(host, "refresh");
                Check(State(host).Child("available") == null && State(host).Str("updateError") != "", "Followed a different origin");
                Processes.Git(project, CancellationToken.None, "remote", "set-url", "origin", "https://github.com/" + Source + ".git");
                Call(host, "refresh");
                Console.WriteLine("PASS changed origin blocks cached and fresh updates until the original source is restored");
                Reject(() => Change(host, current, higher), "new capability without consent");
                Call(host, "toggle");
                Change(host, current, higher, true);
                Check(Object.Equals(State(host).Get("enabled"), false), "Upgrade enabled a disabled plugin");
                Reject(() => Session(host), "disabled plugin");
                Console.WriteLine("PASS offline retry, identity, downgrade and same-release guards, capability approval and disabled upgrade");
            }
            using (var host = new ConsoleHost(home, project))
            {
                host.PluginFetch = (repo, id, token) => { throw new Exception("Unexpected fetch"); };
                host.PinProject(project);
                var state = State(host);
                Check(state.Str("source") == Source && Object.Equals(state.Get("autoCheck"), false), "Subscription not persisted");
                Check(state.Str("release") == "1.10.0" && state.Child("previous").Str("release") == "1.9.1", "Missing version history");
                Check(Object.Equals(state.Get("enabled"), false), "Activation changed on restart");
                Call(host, "toggle");
                VerifyData(host, file);
                var session = Session(host);
                Change(host, state, state.Child("previous"), false, "rollback");
                Check(host.PluginFrame(session) == null && host.PluginFrame(Session(host)).script == "void 3", "Rollback failed");
                Check(State(host).Str("release") == "1.9.1", "Wrong release after rollback");
                VerifyData(host, file);
                Console.WriteLine("PASS restart, persisted controls, rollback, records and attachments retained");
            }
        }
    }
}
