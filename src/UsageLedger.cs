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
        object summary;
        string cachedDay, cachedProject;
        static string Today { get { return DateTime.Today.ToString("yyyy-MM-dd"); } }

        public UsageLedger(string home, Action<string> warn)
        {
            this.warn = warn;
            directory = Path.Combine(home, "usage");
            Directory.CreateDirectory(directory);
            foreach (var file in Directory.EnumerateFiles(directory, "*.json"))
            {
                try
                {
                    var r = Json.Read<Receipt>(File.ReadAllText(file));
                    if (r.meters == null || r.meters.Any(x => x == null)) throw new InvalidDataException();
                    entries[Path.GetFileNameWithoutExtension(file)] = r;
                }
                catch (Exception) { warn("部分用量记录无法读取，统计可能不完整"); }
            }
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
            Save(r.id, r.repo, "task", r.steps.Where(s => s.attempted).Select(s => new Meter {
                agent = s.id, name = s.name, provider = s.provider, model = s.model, input = s.input, output = s.output,
                cached = s.cached, tokens = s.tokens, metered = s.metered, partial = s.partial
            }).ToArray());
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
