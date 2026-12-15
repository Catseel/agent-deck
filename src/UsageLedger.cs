using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace AgentDeck
{
    // A session overwrites its cumulative counters, including on the final checkpoint.
    // No task text, model responses, keys or service URLs are written to these receipts.
    public sealed class Meter
    {
        public string agent, name, provider, model;
        public long input, output, cached, tokens;
        public bool metered, partial;
    }

    public sealed class Receipt
    {
        public string project, date, kind;
        public Meter[] meters;
    }

    sealed class UsageLedger
    {
        readonly Dictionary<string,Receipt> entries = new Dictionary<string,Receipt>();
        readonly string directory;
        readonly Action<string> warn;
        bool loadIncomplete;
        object summary;
        string cachedDay, cachedProject;
        static string Today { get { return DateTime.Today.ToString("yyyy-MM-dd"); } }

        public UsageLedger(string home, Action<string> warn)
        {
            this.warn = warn;
            directory = Path.Combine(home, "usage");
            Directory.CreateDirectory(directory);
            ReadReceipts(directory, (id, receipt) => entries[id] = receipt, ref loadIncomplete);
            if (loadIncomplete) warn("部分用量记录无法读取，统计可能不完整");
        }

        static bool IsRegularDirectory(string path)
        {
            var flags = File.GetAttributes(path);
            return (flags & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory;
        }

        static void ReadReceipts(string path, Action<string,Receipt> accept, ref bool incomplete)
        {
            try
            {
                if (!IsRegularDirectory(path)) { incomplete = true; return; }
                foreach (var file in Directory.EnumerateFiles(path, "*.json"))
                {
                    try
                    {
                        if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                            throw new InvalidDataException();
                        // Other processes replace checkpoints atomically. Do not block a replacement.
                        Receipt r;
                        using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                        using (var reader = new StreamReader(stream))
                        {
                            if (stream.Length > 1048576) throw new InvalidDataException();
                            r = Json.Read<Receipt>(reader.ReadToEnd());
                        }
                        if (r == null || r.meters == null || r.meters.Length == 0 ||
                            r.meters.Any(x => x == null || x.tokens < 0 || x.cached < 0 || x.input < 0 || x.output < 0))
                            throw new InvalidDataException();
                        accept(Path.GetFileNameWithoutExtension(file), r);
                    }
                    catch (Exception) { incomplete = true; }
                }
            }
            catch (DirectoryNotFoundException) { } // New profile with no usage yet.
            catch (FileNotFoundException) { }
            catch (Exception) { incomplete = true; }
        }

        void Save(string id, string project, string kind, Meter[] meters)
        {
            if (meters.Length == 0) return;
            Receipt old;
            var r = new Receipt { project = project, kind = kind, meters = meters,
                date = entries.TryGetValue(id, out old) ? old.date : Today };
            entries[id] = r;
            summary = null;
            try { Json.Save(Path.Combine(directory, id + ".json"), r); }
            catch (Exception ex) { warn("用量暂未写入磁盘 · " + ex.Message); }
        }

        public void TaskRun(Run r)
        {
            Save(r.id, r.repo, "task", TaskMeters(r));
        }

        internal static Meter[] TaskMeters(Run r)
        {
            return r.steps.Where(s => s.attempted).Select(s => new Meter {
                agent = s.id, name = s.name, provider = s.provider, model = s.model, input = s.input, output = s.output,
                cached = s.cached, tokens = s.tokens, metered = s.metered, partial = s.partial
            }).ToArray();
        }

        public void Setup(string id, string path, Agent a, SetupState s)
        {
            if (!s.attempted) return;
            Save(id, path, "setup", new[] { new Meter {
                agent = a.id, name = a.name, provider = a.provider, model = s.model, input = s.input, output = s.output,
                tokens = s.tokens, cached = s.cached, metered = s.metered, partial = s.partial
            }});
        }

        public void Test(Provider p, ProviderConfig c, Map t)
        {
            Save(Guid.NewGuid().ToString("N"), "", "test", new[] { new Meter {
                agent = "@probe", name = "连接测试", provider = p.Id, model = c.model,
                input = Convert.ToInt64(t.Get("inputTokens")), output = Convert.ToInt64(t.Get("outputTokens")),
                cached = Convert.ToInt64(t.Get("cachedInputTokens")), tokens = Convert.ToInt64(t.Get("totalTokens")),
                metered = t.Get("totalTokens") != null, partial = Object.Equals(t.Get("partial"), true)
            }});
        }

        static object Group(IEnumerable<Meter> rows)
        {
            var items = rows.ToArray();
            return new {
                count = items.Length, missing = items.Count(r => !r.metered || r.partial),
                tokens = items.Sum(r => r.tokens), input = items.Sum(r => r.input),
                output = items.Sum(r => r.output), cached = items.Sum(r => r.cached)
            };
        }

        static object Totals(IEnumerable<Receipt> records)
        {
            var data = records.ToArray();
            var rows = data.SelectMany(r => r.meters).ToArray();
            return new {
                total = Group(rows), tasks = data.Count(r => r.kind == "task"),
                agents = rows.GroupBy(x => x.agent).Select(g => new { id = g.Key, name = g.Last().name, stats = Group(g) }).ToArray(),
                models = rows.GroupBy(x => new { x.provider, x.model }).Select(g => new { g.Key.provider, g.Key.model, stats = Group(g) }).ToArray(),
                categories = data.GroupBy(r => r.kind).Select(g => new { kind = g.Key, stats = Group(g.SelectMany(r => r.meters)) }).ToArray()
            };
        }

        // Called only on demand by the unpinned desktop. Do not construct or write a child ledger.
        public object AllProfiles()
        {
            var rows = entries.Values.SelectMany(r => r.meters).ToList();
            int profiles = rows.Count == 0 ? 0 : 1;
            bool incomplete = loadIncomplete;
            string projects = Path.Combine(Path.GetDirectoryName(directory), "projects");
            try
            {
                if (!IsRegularDirectory(projects)) incomplete = true;
                else foreach (var profile in Directory.EnumerateDirectories(projects))
                {
                    var key = Path.GetFileName(profile);
                    if (key.Length != 32 || !key.All(Uri.IsHexDigit)) continue;
                    try
                    {
                        if (!IsRegularDirectory(profile)) { incomplete = true; continue; }
                        int previous = rows.Count;
                        ReadReceipts(Path.Combine(profile, "usage"), (id, r) => rows.AddRange(r.meters), ref incomplete);
                        if (rows.Count > previous) profiles++;
                    }
                    catch (Exception) { incomplete = true; }
                }
            }
            catch (DirectoryNotFoundException) { }
            catch (FileNotFoundException) { }
            catch (Exception) { incomplete = true; }
            return new { total = Group(rows), profiles, incomplete };
        }

        public object Summary(string project)
        {
            if (summary != null && cachedDay == Today && cachedProject == project) return summary;
            cachedProject = project;
            cachedDay = Today;
            summary = new {
                all = Totals(entries.Values),
                today = Totals(entries.Values.Where(r => r.date == cachedDay)),
                project = Totals(entries.Values.Where(r => project != "" && String.Equals(r.project, project, StringComparison.OrdinalIgnoreCase)))
            };
            return summary;
        }
    }
}
