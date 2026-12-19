using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace AgentDeck
{
    sealed partial class ConsoleHost
    {
        static readonly Regex PluginRunId = new Regex(@"\A[0-9]{8}-[0-9]{6}-[a-f0-9]{6}\z");
        static readonly Regex PluginCardKey = new Regex(@"\A[A-Za-z0-9_.-]{1,80}\z");

        static string[] PluginList(Map data, string key, int limit)
        {
            if (!data.ContainsKey(key)) return new string[0];
            var list = data[key] as IList;
            Json.Require(list != null && list.Count <= limit && list.Cast<object>().All(item => item is string),
                "插件任务列表格式无效");
            var ids = list.Cast<string>().ToArray();
            Json.Require(ids.Distinct().Count() == ids.Length, "成员或依赖不能重复");
            return ids;
        }

        void RequirePluginProject(string pluginId)
        {
            Json.Require(!String.IsNullOrWhiteSpace(pluginId) && !String.IsNullOrEmpty(pinned) && project == pinned,
                "请从已绑定的项目入口打开插件");
        }

        bool PluginOwns(string pluginId, Run run)
        {
            return run != null && run.pluginId == pluginId && run.repo == pinned && !run.autoPublish &&
                run.targetPr == 0 && PluginCardKey.IsMatch(run.pluginKey ?? "") && PluginRunId.IsMatch(run.id ?? "");
        }

        Run PluginRecord(string pluginId, string id)
        {
            const string missing = "找不到本插件在当前项目中的任务记录";
            Json.Require(PluginRunId.IsMatch(id ?? ""), missing);
            Run run;
            try { run = FindRecord(id).Read(); }
            catch (Exception) { throw new InvalidOperationException(missing); }
            Json.Require(PluginOwns(pluginId, run) && run.id == id && !String.IsNullOrEmpty(run.ended), missing);
            return run;
        }

        // Traverse by run id, not by file hash. Two different tasks can intentionally
        // produce identical patches separated by a revert in the same chain.
        string[] PluginInputs(string pluginId, string[] parents)
        {
            var patches = new List<string>();
            var visiting = new HashSet<string>();
            var seen = new HashSet<string>();
            Action<string> visit = null;
            visit = id => {
                if (seen.Contains(id)) return;
                Json.Require(visiting.Count + seen.Count < 256 && visiting.Add(id), "依赖图过大或形成循环");
                var prior = PluginRecord(pluginId, id);
                Json.Require(prior.status == "done" && prior.reader == "" && prior.sharedWorkspace &&
                    !prior.publishedWithIssues && !PublishPolicy.HasOpen(prior) &&
                    (prior.checkStatus == "passed" || prior.checkStatus == "skipped") &&
                    !String.IsNullOrEmpty(prior.checkedTree) && prior.checkedTree == prior.reviewedTree &&
                    prior.steps.Any(s => s.round == prior.round && s.phase == "review" && s.status == "done") &&
                    prior.steps.Any(s => s.round == prior.round && s.phase == "finish" && s.status == "done"),
                    "前置任务必须通过整合验收和双审");
                foreach (var parent in prior.pluginParents) visit(parent);
                var result = prior.products.SingleOrDefault(p => p.key == "result");
                Json.Require(result != null, "前置任务没有可验证的归档成果");
                patches.Add(Recovery.VerifiedPath(home, prior, result.deltaHash));
                visiting.Remove(id);
                seen.Add(id);
            };
            foreach (var id in parents) visit(id);
            return patches.ToArray();
        }

        // Called under the host lock after the capability and user confirmation checks.
        // Accept business identifiers only. The host selects every filesystem location,
        // model, permission and credential, independently of the plugin.
        string PluginTask(string pluginId, Map data)
        {
            RequirePluginProject(pluginId);
            Json.Require(!Busy, "请等待当前任务结束");
            var allowed = new[] { "key", "task", "reader", "workers", "parents", "retry" };
            Json.Require(data != null && data.Keys.All(k => allowed.Contains(k)) &&
                (!data.ContainsKey("reader") || data["reader"] is string) &&
                (!data.ContainsKey("retry") || data["retry"] is string), "插件任务包含不支持的参数");
            var key = data.Str("key");
            var task = data.Str("task").Trim();
            var reader = data.Str("reader");
            Json.Require(PluginCardKey.IsMatch(key), "工单标识无效");
            Json.Require(task.Length > 0 && task.Length <= 12000, "任务描述需要 1 至 12000 字");
            var workers = PluginList(data, "workers", 24);
            var parents = PluginList(data, "parents", 64);
            var active = Json.Read<Team>(Json.Encode(team));
            active.sharedWorkspace = true;
            foreach (var id in workers)
                Json.Require(active.agents.Any(a => a.enabled && a.role == "developer" && a.id == id),
                    "只能指定当前已启用的开发成员");
            if (workers.Length != 0)
                foreach (var a in active.agents.Where(a => a.role == "developer"))
                    a.enabled = workers.Contains(a.id);
            active.Validate();
            var members = active.agents.Where(a => a.enabled && (reader == "" ||
                (reader == "@lead" ? a.role == "manager" : a.id == reader))).ToArray();
            Json.Require(members.Length > 0, "只读成员不可用");
            var next = new Run { repo = ProjectDirectory.Verify(pinned, shutdown.Token), task = task,
                pluginId = pluginId, pluginKey = key, pluginParents = parents, reader = reader,
                autoPublish = false, allowDevelopment = false, trustChecks = false };
            if (data.ContainsKey("retry"))
            {
                Json.Require(reader == "" && parents.Length == 0, "续修仅支持单个开发任务，不能另选依赖");
                var prior = PluginRecord(pluginId, data.Str("retry"));
                Json.Require(prior.pluginKey == key && prior.reader == "" && prior.sharedWorkspace &&
                    prior.status != "done" && Recovery.Eligible(prior), "仅可续修本工单未通过的任务");
                next.pluginParents = prior.pluginParents;
                var result = prior.products.SingleOrDefault(p => p.key == "result");
                // Preserve review feedback. The task field already carries the complete
                // new request, even if it exceeds the board's adjustment field limit.
                Recovery.Configure(home, next, prior, "none", Json.Clip(task, 3999));
                if (result != null)
                {
                    next.carry = new[] { Recovery.VerifiedPath(home, prior, result.deltaHash) };
                    next.inherited = "result";
                }
            }
            next.pluginInputs = PluginInputs(pluginId, next.pluginParents);
            RequireRuntime(members);
            foreach (var a in members.Where(a => a.provider != "codex"))
                LocalProviders.Key(Provider.Find(a.provider), providers.For(a));
            StartJob(next, active);
            return Json.Encode(new { next.id, key, next.status });
        }

        static string PluginReport(string text)
        {
            // Outcomes and free-text reports can contain local paths, including paths
            // with spaces. Never expose a host or worktree path to a plugin.
            return Regex.Replace(Json.Clip(text ?? "", 4000),
                @"(?:(?<![a-zA-Z0-9])[a-zA-Z]:[\\/]|\\\\|(?<![\w:/])/(?:Users|home|mnt|tmp|var)/)[^\r\n]*", "[本地路径已隐藏]");
        }

        static object PluginSummary(Run run)
        {
            return new { run.id, key = run.pluginKey, run.status, run.stage, outcome = PluginReport(run.outcome),
                run.started, run.ended, steps = run.steps.Select(s => new {
                    name = PluginReport(s.name), s.phase, s.status, result = PluginReport(s.result)
                }).ToArray() };
        }

        // Only the newest task is mutable. Cache sanitized summaries for display between
        // polls, never the records or patches used to authorize future dependencies.
        string summariesOwner, summariesProject, summariesCursor;
        readonly List<object> priorSummaries = new List<object>();

        string PluginRuns(string pluginId)
        {
            RequirePluginProject(pluginId);
            string cursor = current == null ? "" : current.id;
            if (summariesOwner != pluginId || summariesProject != pinned || summariesCursor != cursor)
            {
                var seen = new HashSet<string> { cursor };
                priorSummaries.Clear();
                // Include unsaved in-memory records, then read past the 30-run board.
                var ids = records.Select(r => r.Id).Concat(Directory.EnumerateFiles(history, "*.json")
                    .OrderByDescending(x => x).Select(Path.GetFileNameWithoutExtension));
                foreach (var id in ids)
                {
                    if (priorSummaries.Count >= 150) break;
                    if (!PluginRunId.IsMatch(id ?? "") || !seen.Add(id)) continue;
                    try
                    {
                        var previous = FindRecord(id).Read();
                        if (PluginOwns(pluginId, previous) && previous.id == id)
                            priorSummaries.Add(PluginSummary(previous));
                    }
                    catch (Exception) { /* Ignore an unrelated, missing or invalid record. */ }
                }
                summariesOwner = pluginId;
                summariesProject = pinned;
                summariesCursor = cursor;
            }
            var output = new List<object>();
            if (PluginOwns(pluginId, current)) output.Add(PluginSummary(current));
            output.AddRange(priorSummaries.Take(150 - output.Count));
            return Json.Encode(output);
        }
    }
}
