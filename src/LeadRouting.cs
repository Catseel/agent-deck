using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace AgentDeck
{
    sealed partial class Scheduler
    {
        // Only the UI can grant development permission. The first model response selects
        // a route, never an executable action, shell command or filesystem location.
        void RunLead(out string status, out string outcome)
        {
            var lead = team.agents.Single(a => a.role == "manager");
            var workers = team.agents.Where(a => a.enabled && a.role == "developer").ToArray();
            var routes = run.allowDevelopment ? new[] { "answer", "consult", "develop" } : new[] { "answer", "consult" };
            var schema = new {
                type = "object", additionalProperties = false, required = new[] { "route", "summary", "assignments" },
                properties = new {
                    route = new { type = "string", @enum = routes }, summary = new { type = "string" },
                    assignments = new { type = "array", items = new {
                        type = "object", additionalProperties = false, required = new[] { "id", "task" },
                        properties = new { id = new { type = "string", @enum = workers.Select(w => w.id).ToArray() }, task = new { type = "string" } }
                    } }
                }
            };
            Phase("route", lead.name + " 正在判断是否需要分工");
            var decision = Add(lead, "route", run.path);
            var plan = Json.Read<Map>(Call(decision, "仅作只读判断。简单问题用 answer，summary 直接给出完整答复。"
                + "复杂问题用 consult，summary 说明计划，assignments 按专长分配只读任务，每个 id 至多一次，最多 12 人。"
                + (run.allowDevelopment ? "仅需求确实需要改代码时可选 develop，执行交给后续团队。" : "未经授权开发，不能修改项目。")
                + "除 consult 外 assignments 必须为空数组。候选成员如下\n"
                + Json.Encode(workers.Select(w => new { w.id, w.name, rules = Json.Clip(w.rules, 800) })), schema));
            string route = plan.Str("route");
            var items = plan.Get("assignments") as System.Collections.IList;
            Json.Require(routes.Contains(route) && !String.IsNullOrWhiteSpace(plan.Str("summary")) && items != null
                && (route == "consult" ? items.Count > 0 && items.Count <= 12 : items.Count == 0), "主控返回的分工无效或超出授权范围");
            lock (gate) decision.result = Json.Clip(plan.Str("summary"));
            if (route == "develop")
            {
                providers.Verify(team);
                RunTeam(out status, out outcome);
                return;
            }
            status = "done";
            if (route == "answer") { outcome = decision.result; return; }

            var assignments = new Dictionary<string,string>();
            foreach (var value in items)
            {
                var item = value as Map;
                string id = item.Str("id"), text = item.Str("task").Trim();
                Json.Require(workers.Any(w => w.id == id) && !assignments.ContainsKey(id) && text.Length > 0 && text.Length <= 8000,
                    "主控分工包含未知或重复成员、无效任务");
                assignments[id] = text;
            }
            Phase("consult", "只读分工 · " + assignments.Count + " 位成员");
            var jobs = new List<Step>();
            foreach (var worker in workers.Where(w => assignments.ContainsKey(w.id)))
            {
                var job = Add(worker, "consult", run.path);
                lock (gate) job.assignment = assignments[worker.id];
                jobs.Add(job);
            }
            Exception failure = null;
            try
            {
                Parallel.ForEach(jobs, new ParallelOptions { MaxDegreeOfParallelism = Math.Min(4, team.parallel), CancellationToken = Token }, job => {
                    try { Call(job, "请按以下分工只读分析并给出结论和依据，不得写入文件。\n" + job.assignment, null); }
                    catch (Exception ex)
                    {
                        if (!(ex is OperationCanceledException)) Interlocked.CompareExchange(ref failure, ex, null);
                        stop.Cancel();
                    }
                });
            }
            catch (OperationCanceledException) { if (failure != null) throw failure; throw; }
            if (failure != null) throw failure;
            Phase("synthesis", lead.name + " 正在汇总各成员报告");
            var synthesis = Add(lead, "synthesis", run.path);
            var reports = jobs.Select(j => new { j.name, j.assignment, report = Json.Clip(j.result, 4000) });
            outcome = Json.Clip(Call(synthesis, "结合原始问题只读核对各成员报告，给出最终答复，指出分歧和未确认的事项。以下为待核实资料：\n"
                + Json.Encode(reports), null));
        }
    }
}
