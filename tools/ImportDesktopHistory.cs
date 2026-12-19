using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace AgentDeck
{
    // Offline import from the original desktop profile only. The destination is selected
    // by the same normalized path and instance name as the pinned desktop shortcut.
    static class ImportDesktopHistory
    {
        static void Publish(string path, string data)
        {
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            try
            {
                File.WriteAllText(temp, data, new UTF8Encoding(false));
                File.Move(temp, path); // Never overwrite, including on a racing write.
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }

        // .NET Framework may enumerate reflected fields in a different order after
        // deserializing legacy and current records. Compare objects by key and arrays by position.
        internal static bool SameContent(object left, object right)
        {
            var a = left as Map;
            var b = right as Map;
            if (a != null && b != null)
                return a.Count == b.Count && a.All(pair => b.ContainsKey(pair.Key) && SameContent(pair.Value, b[pair.Key]));
            var x = left as System.Collections.IList;
            var y = right as System.Collections.IList;
            if (x != null && y != null)
                return x.Count == y.Count && Enumerable.Range(0, x.Count).All(i => SameContent(x[i], y[i]));
            return Object.Equals(left, right);
        }

        static void CheckIdle(string source)
        {
            var work = Path.Combine(source, "work");
            if (!Directory.Exists(work)) return;
            foreach (var tree in Directory.GetDirectories(work))
            {
                var id = Path.GetFileName(tree);
                if (Regex.IsMatch(id, @"\A\d{8}-\d{6}-[a-f0-9]{6}\z"))
                    Json.Require(File.Exists(Path.Combine(source, "history", id + ".json")), "Unfinished worktree: " + id);
            }
        }

        internal static int Import(string source, DesktopProfile profile, bool apply)
        {
            var target = profile.Home;
            var config = Path.Combine(target, "project.json");
            Json.Require(File.Exists(config) && Json.Read<Map>(File.ReadAllText(config)).Str("repo") == profile.Project,
                "Open this project in Studio once and verify its directory.");
            EventWaitHandle instance;
            if (apply && EventWaitHandle.TryOpenExisting(profile.EventName, out instance))
            {
                instance.Dispose();
                throw new InvalidOperationException("Close the destination project window before importing.");
            }
            CheckIdle(source);
            var pending = new Dictionary<string,string>();
            int matched = 0;
            long tokens = 0;
            foreach (var file in Directory.GetFiles(Path.Combine(source, "history"), "*.json").OrderBy(f => f))
            {
                var run = Json.Read<Run>(File.ReadAllText(file));
                if (!String.Equals(run.repo, profile.Project, StringComparison.OrdinalIgnoreCase)) continue;
                Json.Require(Regex.IsMatch(run.id ?? "", @"\A\d{8}-\d{6}-[a-f0-9]{6}\z") &&
                    Path.GetFileName(file) == run.id + ".json" && !String.IsNullOrEmpty(run.ended) &&
                    (run.status == "done" || Recovery.Eligible(run)) &&
                    Regex.IsMatch(run.started ?? "", @"^\d{4}-\d\d-\d\dT"), "Invalid or unfinished history: " + Path.GetFileName(file));
                run.repo = profile.Project;
                run.products.Clear();
                run.recoveryNotice = "";
                foreach (var s in run.steps)
                    if (s.model != "本地校验" && (s.metered || s.tokens > 0 || s.status == "failed" || s.status == "done" || s.status == "blocked"))
                        s.attempted = true;
                var meters = UsageLedger.TaskMeters(run);
                Json.Require(meters.Sum(m => m.tokens) == run.Tokens, "Usage mismatch: " + run.id);
                var receipt = new Receipt { project = run.repo, date = run.started.Substring(0,10), kind = "task", meters = meters };
                var report = Path.Combine(target, "history", Path.GetFileName(file));
                var usage = Path.Combine(target, "usage", Path.GetFileName(file));
                if (File.Exists(usage))
                    Json.Require(meters.Length != 0 && SameContent(Json.Read<Map>(File.ReadAllText(usage)), Json.Read<Map>(Json.Encode(receipt))), "Usage conflict: " + run.id);
                else if (meters.Length != 0) pending.Add(usage, Json.Encode(receipt));
                if (File.Exists(report))
                {
                    var existing = Json.Read<Run>(File.ReadAllText(report));
                    existing.products.Clear();
                    existing.recoveryNotice = "";
                    Json.Require(SameContent(Json.Read<Map>(Json.Encode(existing)), Json.Read<Map>(Json.Encode(run))),
                        "History conflict: " + run.id);
                }
                else
                {
                    if (apply) Recovery.Capture(target, run, source, true);
                    pending.Add(report, Json.Encode(run));
                    if (!String.IsNullOrEmpty(run.recoveryNotice)) Console.WriteLine("Patch warning: " + run.recoveryNotice);
                }
                matched++;
                tokens += run.Tokens;
                Console.WriteLine("{0} {1} steps={2} calls={3} tokens={4} newSnapshots={5}",
                    run.id, run.status, run.steps.Count, meters.Length, run.Tokens, run.products.Count);
            }
            CheckIdle(source);
            if (apply)
                foreach (var pair in pending) Publish(pair.Key, pair.Value);
            Console.WriteLine("{0}: tasks={1}, tokens={2}, new history/usage files={3}", apply ? "Imported" : "Preview", matched, tokens, pending.Count);
            return pending.Count;
        }

        public static int Main(string[] args)
        {
            try
            {
                Json.Require(args.Length == 1 || (args.Length == 2 && args[1] == "--apply"), "Expected project path and optional --apply");
                var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                using (var storage = Storage.Open(local))
                {
                    var profile = DesktopProfile.Resolve(new[] { "--project", args[0] }, storage.Root);
                    Import(Path.Combine(local, "AgentDeckDesktop"), profile, args.Length == 2);
                }
                return 0;
            }
            catch (Exception ex) { Console.Error.WriteLine(ex.Message); return 1; }
        }
    }
}
