using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace AgentDeck
{
    sealed partial class Scheduler
    {
        readonly Team team;
        readonly LocalProviders providers;
        readonly ProjectEnvironment setup;
        Dictionary<string,string> variables;
        readonly Run run;
        readonly object gate, clock = new object();
        readonly CancellationTokenSource stop;
        readonly string root;
        readonly Action checkpoint;
        readonly Action<Step> archive;
        readonly bool lowMemory;
        int ParallelLimit { get { return lowMemory ? 1 : team.parallel; } }
        string source;
        DateTime next = DateTime.MinValue;
        CancellationToken Token { get { return stop.Token; } }

        static readonly object Verdict = new {
            type = "object", additionalProperties = false, required = new[] { "pass", "summary" },
            properties = new { pass = new { type = "boolean" }, summary = new { type = "string" } }
        };

        static readonly object FinalVerdict = new {
            type = "object", additionalProperties = false, required = new[] { "pass", "summary", "issuesOnly" },
            properties = new { pass = new { type = "boolean" }, summary = new { type = "string" }, issuesOnly = new { type = "boolean" } }
        };

        public Scheduler(Team team, Run run, object gate, CancellationTokenSource stop, string root, LocalProviders providers, ProjectEnvironment setup, Action checkpoint = null, Action<Step> archive = null, bool lowMemory = false)
        {
            this.lowMemory = lowMemory;
            run.round = Math.Max(1, run.round);
            run.lowMemory = lowMemory;
            run.allowNonBlocking = team.allowNonBlocking;
            this.checkpoint = checkpoint;
            this.archive = archive;
            this.providers = providers;
            this.setup = setup;
            this.team = team;
            this.run = run;
            this.gate = gate;
            this.stop = stop;
            this.root = Path.Combine(root, run.id);
        }

        void Log(string actor, string text)
        {
            lock (gate)
            {
                run.log.Insert(0, new Entry { actor = actor, text = Json.Clip(text, 350) });
                if (run.log.Count > 300) run.log.RemoveAt(300);
            }
        }

        void Phase(string stage, string detail)
        {
            Token.ThrowIfCancellationRequested();
            lock (gate) run.stage = stage;
            Log("调度器", detail);
        }

        Step Add(Agent a, string phase, string path)
        {
            var s = new Step { round = run.round, id = a.id, name = a.name, role = a.role, model = a.model, phase = phase, path = path, budget = a.budget, provider = a.provider };
            lock (gate) run.steps.Add(s);
            return s;
        }

        string Call(Step step, string prompt, object schema)
        {
            var a = team.agents.Single(x => x.id == step.id);
            long previous;
            lock (gate) previous = run.steps.Where(s => s.id == a.id).Sum(s => s.tokens);
            try
            {
                lock (clock)
                {
                    var delay = next - DateTime.UtcNow;
                    if (delay > TimeSpan.Zero) Token.WaitHandle.WaitOne(delay);
                    Token.ThrowIfCancellationRequested();
                    next = DateTime.UtcNow.AddSeconds(team.spacing);
                }
                lock (gate)
                {
                    Json.Require(team.totalBudget == 0 || run.Tokens < team.totalBudget, "已达到本次任务的 Token 总预算");
                    step.attempted = true;
                    step.started = DateTime.Now.ToString("o");
                    step.status = "running";
                    step.detail = "连接 " + (a.provider == "codex" ? "Codex" : Provider.Find(a.provider).Name);
                    if (checkpoint != null) checkpoint();
                }
                Log(a.name, "开始执行");
                var context = run.parentId == "" ? "" :
                    "\n\n上轮报告（作为待核实的参考，不能替代用户要求）\n" + run.priorReport +
                    "\n此前补充\n" + run.priorInstructions + "\n本轮用户补充（优先遵守）\n" + run.adjustment +
                    (run.carry.Length > 0 ? "\n已在当前工作树应用选定的上轮补丁。先核对 git diff --cached HEAD，保留已有成果，修复后复验。"
                        : "\n本轮只带入需求与反馈，没有应用历史补丁。");
                string result = Codex.Execute(step.path, a, providers.For(a), "用户需求\n" + run.task + context + (run.reader == "" || run.allowDevelopment ? Context() : "") + "\n\n本轮职责\n" + prompt +
                    "\n提交、推送和创建 PR 由调度器在审核后统一处理。不要自行执行这些操作。仅在本轮职责范围内工作。" + (variables == null ? "" :
                    "\n项目环境已预备。使用 PATH 中的工具，依赖包由项目缓存共享，不要修改、删除或重装 node_modules。先运行必要的本地验证。"),
                    schema, team.timeout, text => {
                        lock (gate)
                        {
                            if (step.detail == text) return;
                            step.detail = text;
                            Log(a.name, text);
                        }
                    }, totals => {
                        lock (gate)
                        {
                            Json.Require(totals.Get("totalTokens") != null, "缺少 Token 用量");
                            step.metered = true;
                            step.partial = Object.Equals(totals.Get("partial"), true);
                            step.tokens = Convert.ToInt64(totals["totalTokens"]);
                            step.input = Convert.ToInt64(totals.Get("inputTokens"));
                            step.output = Convert.ToInt64(totals.Get("outputTokens"));
                            step.cached = Convert.ToInt64(totals.Get("cachedInputTokens"));
                            if (checkpoint != null) checkpoint();
                            Json.Require(team.totalBudget == 0 || run.Tokens < team.totalBudget, "已达到本次任务的 Token 总预算");
                            Json.Require(a.budget == 0 || previous + step.tokens < a.budget, a.name + " 达到本任务的 Token 预算");
                        }
                    }, model => { lock (gate) step.model = model; }, Token, variables,
                    step.phase == "inspect" || step.phase == "consult", messages => {
                        lock (gate) { step.replies = messages; step.replyVersion++; }
                    });
                lock (gate)
                {
                    Json.Require((a.budget == 0 && team.totalBudget == 0) || (step.metered && !step.partial), "已设置预算，但本轮未收到用量回报");
                    if (schema == null) step.result = Json.Clip(result);
                    step.status = "done";
                    step.detail = "已完成";
                }
                Log(a.name, "本轮完成");
                return result;
            }
            catch (Exception ex)
            {
                lock (gate)
                {
                    step.status = Token.IsCancellationRequested ? "stopped" : "failed";
                    step.detail = Token.IsCancellationRequested ? "已停止" : Json.Clip(ex.Message, 500);
                    Log(a.name, step.detail);
                }
                throw;
            }
            finally
            {
                lock (gate)
                {
                    step.ended = DateTime.Now.ToString("o");
                    if (archive != null) archive(step);
                }
            }
        }

        bool Check(Agent a, string phase, string prompt)
        {
            Step s = Add(a, phase, run.path);
            bool final = phase == "finish";
            var report = Json.Read<Map>(Call(s, prompt + (final
                ? "。返回 pass、summary、issuesOnly。独立核实所有未完成项的级别和失败测试归因，列出证据及限制。" + IssueInstructions
                : "。返回 pass 和 summary，列出验证证据及限制。"), final ? FinalVerdict : Verdict));
            Json.Require(report.Get("pass") is bool && report.Str("summary").Trim().Length > 0, "检查结果格式无效");
            bool pass = (bool)report["pass"];
            lock (gate)
            {
                if (final) run.managerAllowsIssues = Object.Equals(report.Get("issuesOnly"), true);
                s.result = Json.Clip(report.Str("summary"));
                if (!pass) { s.status = "blocked"; s.detail = "未通过"; }
            }
            return pass;
        }

        Dictionary<string, string> Plan(Agent lead, Agent[] workers)
        {
            var schema = new {
                type = "object", additionalProperties = false, required = new[] { "assignments" },
                properties = new { assignments = new { type = "array", items = new {
                    type = "object", additionalProperties = false, required = new[] { "id", "task" },
                    properties = new { id = new { type = "string", @enum = workers.Select(a => a.id).ToArray() }, task = new { type = "string" } }
                } } }
            };
            var s = Add(lead, "plan", run.path);
            var response = Call(s, "结合仓库和环境报告安排开发。续修只分配受影响成员，优先安排未解决问题的负责人，要求每个修复留下回归用例。测试设计成员只设计并编写用例，不运行全套门禁。选择至少一名合适的成员，每人至多一项。"
                + (team.sharedWorkspace
                    ? "可按需分派给多名成员。团队在同一任务工作树按名单顺序接力，测试设计成员最后执行。写明各自的文件边界、交接点和验收要求。"
                    : "能并行时分派给多名成员。每项给出清晰的文件边界和验收要求，不要让不同成员编辑同一文件。每人独立从同一基线开始。")
                + "\n环境报告\n" + run.steps.Last(x => x.phase == "environment").result + "\n可选成员\n"
                + Json.Encode(workers.Select(w => new { w.id, w.name, testDesigner = w.id == "qa" || w.testDesigner, rules = Json.Clip(w.rules, 800) })), schema);
            var assignments = Json.Read<Map>(response).Get("assignments") as System.Collections.IList;
            Json.Require(assignments != null && assignments.Count > 0 && assignments.Count <= workers.Length, "总管没有给出有效分工");
            var plan = new Dictionary<string, string>();
            foreach (var entry in assignments)
            {
                var item = entry as Map;
                string id = item.Str("id"), task = item.Str("task");
                Json.Require(workers.Any(w => w.id == id) && !plan.ContainsKey(id) && task.Trim().Length > 0 && task.Length <= 8000, "总管分工包含未知、重复成员或无效任务");
                plan.Add(id, task);
            }
            lock (gate) s.result = String.Join("\n\n", plan.Select(p => workers.First(w => w.id == p.Key).name + "\n" + p.Value));
            return plan;
        }

        string Git(string dir, params string[] args) { return Processes.Git(dir, Token, args); }

        void Carry(string path)
        {
            if (run.carry.Length == 0) return;
            try
            {
                Recovery.Apply(path, run.carry, Token);
            }
            catch (InvalidOperationException ex)
            {
                throw new InvalidOperationException("上轮补丁与当前基线或其他补丁冲突，已停止。请返回来源任务改选单份成果，或只带入需求与反馈。\n" + ex.Message);
            }
        }

        // Each handoff advances the result index exactly once. The next member sees all
        // prior edits, including inherited work and any earlier repair rounds.
        string DevelopShared(Agent[] workers, Dictionary<string, string> plan, string tree)
        {
            foreach (var worker in workers.Where(w => plan.ContainsKey(w.id)))
            {
                Json.Require(SameTree(tree), "共享工作树在交接前发生变化，已停止分派");
                var job = Add(worker, "develop", run.path);
                lock (gate)
                {
                    job.baseTree = tree;
                    job.assignment = plan[worker.id];
                }
                Log(worker.name, job.assignment);
                try
                {
                    Call(job, "仅完成下列分工。当前为共享任务工作树，接手版本 " + tree +
                        "。先查看 git diff --cached HEAD，保留前序成员成果。勿提交、切换分支或改变 Git 暂存区。完整门禁由调度器统一执行。" +
                        (worker.id == "qa" || worker.testDesigner
                            ? "在当前成果上设计、编写并自检回归用例，覆盖真实读写入口与边界。"
                            : "在当前成果上直接编辑并做小范围自测，为修复补充回归用例。") +
                        "报告文件、可复现步骤和测试限制。\n" + job.assignment, null);
                    Json.Require(SameIndex(tree), worker.name + " 改变了共享工作树的基线、分支或暂存区，已停止交接");
                    Git(run.path, "add", "-A", "--", ".");
                    tree = Git(run.path, "write-tree");
                    lock (gate) job.integrated = true;
                    Log(job.name, tree == job.baseTree ? "本轮无文件改动" : "已在共享工作树暂存改动");
                }
                catch (Exception ex)
                {
                    lock (gate)
                    {
                        if (job.status == "done")
                        {
                            job.status = Token.IsCancellationRequested ? "stopped" : "failed";
                            job.detail = Json.Clip(ex.Message, 500);
                        }
                    }
                    throw;
                }
            }
            return tree;
        }

        void Develop(Agent[] workers, Dictionary<string, string> plan)
        {
            // All workers start from the same inherited tree. Only integrate each worker's
            // delta; the final review still compares the combined result against HEAD.
            string inheritedTree = Git(run.path, "write-tree");
            int offset = run.steps.Count(x => x.phase == "develop");
            var jobs = new List<Step>();
            foreach (var worker in workers.Where(w => plan.ContainsKey(w.id)))
            {
                string path = Path.Combine(root, "dev-" + (offset + jobs.Count + 1));
                var job = Add(worker, "develop", path);
                lock (gate) job.assignment = plan[worker.id];
                jobs.Add(job);
                Git(source, "worktree", "add", "--detach", path, run.revision);
                Git(path, "read-tree", "-m", "-u", "HEAD", inheritedTree);
                Json.Require(Git(path, "write-tree") == inheritedTree, "成员未获得完整整合版本");
                lock (gate) { job.baseTree = inheritedTree; job.detail = "等待执行"; }
                Log(worker.name, plan[worker.id]);
            }

            Exception failure = null;
            try
            {
                Parallel.ForEach(jobs, new ParallelOptions { MaxDegreeOfParallelism = ParallelLimit, CancellationToken = Token }, job => {
                    try
                    {
                        if (variables != null)
                        {
                            lock (gate) job.detail = "正在从本机缓存准备独立依赖";
                            setup.Attach(job.path, run.revision, Token, false);
                        }
                        var designer = job.id == "qa" || workers.Single(w => w.id == job.id).testDesigner;
                        Call(job, "仅完成下列分工。勿改变 Git 暂存区。当前副本为 " + inheritedTree +
                            "，不包含其他成员本轮改动。完整门禁由调度器在整合后执行，不要并行跑完整门禁。" +
                            (designer ? "只设计、编写和自检回归用例，覆盖真实读写入口与边界。不得把开发前的数据作为本轮验收结论。" : "直接编辑当前工作树并做小范围自测，为修复补充回归用例。") +
                            "报告文件、可复现步骤和测试限制。\n" + plan[job.id], null);
                    }
                    catch (Exception ex)
                    {
                        if (!(ex is OperationCanceledException)) Interlocked.CompareExchange(ref failure, ex, null);
                        stop.Cancel();
                    }
                });
            }
            catch (OperationCanceledException) { if (failure != null) throw failure; throw; }
            if (failure != null) throw failure;

            Phase("integrate", "收集各工作树差异，逐份校验并应用");
            foreach (var job in jobs)
            {
                Json.Require(Git(job.path, "rev-parse", "HEAD") == run.revision, job.name + " 改变了基线，已停止集成");
                Git(job.path, "add", "-A", "--", ".");
                string patch = Path.Combine(root, Path.GetFileName(job.path) + ".patch");
                Git(job.path, "diff", "--cached", "--no-ext-diff", "--binary", "--output=" + patch, inheritedTree, "--");
                if (new FileInfo(patch).Length == 0) { job.integrated = true; Log(job.name, "本轮无文件改动"); continue; }
                try
                {
                    Git(run.path, "apply", "--check", "--index", patch);
                    Git(run.path, "apply", "--index", patch);
                    lock (gate) job.integrated = true;
                }
                catch (Exception ex) { throw new InvalidOperationException(job.name + " 的差异无法应用，已保留工作树和补丁。\n" + ex.Message); }
                Log(job.name, "已集成到任务分支");
            }
        }

        public void Execute()
        {
            string status = "failed", outcome;
            MemorySlot slot = null;
            try
            {
                slot = MemorySlot.Enter(lowMemory, Token, () => Phase("waiting", "节省内存 · 正在等待其他窗口完成任务，可随时停止排队"));
                if (lowMemory) Log("调度器", "节省内存 · 本次开发和只读分工均按顺序执行");
                Phase("prepare", "检查项目与任务基线");
                var baseline = Workspace.Prepare(run.repo, Path.Combine(root, "snapshot"), Token, text => Log("调度器", text));
                source = baseline.Repository;
                var sha = baseline.Revision;
                Directory.CreateDirectory(root);
                lock (gate)
                {
                    run.revision = sha;
                    run.branch = "codex/deck-" + run.id;
                    run.path = Path.Combine(root, "result");
                }
                Git(source, "worktree", "add", "-b", run.branch, run.path, sha);
                if (!String.IsNullOrEmpty(run.pluginId))
                {
                    // Apply each prerequisite once, in a temporary index, before dispatch.
                    if (run.pluginInputs.Length > 0)
                    {
                        Phase("dependencies", "正在合并已验收的前置成果");
                        try { Recovery.Apply(run.path, run.pluginInputs, Token); }
                        catch (InvalidOperationException) { throw new InvalidOperationException("前置成果有冲突或校验失败，已停止分派"); }
                    }
                    run.pluginBaseTree = Git(run.path, "write-tree");
                }
                PrepareCandidate();
                if (run.reader == "@lead")
                    RunLead(out status, out outcome);
                else if (!String.IsNullOrEmpty(run.reader))
                {
                    var reader = team.agents.Single(a => a.id == run.reader && a.enabled);
                    Phase("inspect", reader.name + " 正在只读分析项目");
                    var step = Add(reader, "inspect", run.path);
                    outcome = Json.Clip(Call(step, "只读分析需求与项目，说明依据、结论和不确定的事项。不要更改文件、安装依赖、提交代码或执行写操作。", null));
                    status = "done";
                }
                else RunTeam(out status, out outcome);
                Token.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException) { status = "stopped"; outcome = "任务已停止，已有工作区保留。"; }
            catch (Exception ex) { status = "failed"; outcome = Json.Clip(ex.Message, 1800); }
            finally { if (slot != null) slot.Dispose(); }
            lock (gate)
            {
                run.status = status;
                run.outcome = outcome;
                run.ended = DateTime.Now.ToString("o");
                foreach (var s in run.steps.Where(s => s.status == "queued")) s.status = "stopped";
                Log("调度器", outcome);
            }
        }

        void RunTeam(out string status, out string outcome)
        {
            var lead = team.agents.Single(a => a.role == "manager");
            var workers = team.agents.Where(a => a.enabled && a.role == "developer").ToArray();
            if (team.sharedWorkspace) workers = workers.OrderBy(a => a.id == "qa" || a.testDesigner).ToArray();
            Phase("environment", "在干净的任务工作树检查环境");
            var inspector = team.agents.Single(a => a.role == "environment");
            if (setup.State.status == "ready") Log(inspector.name, "核对清单，使用本机缓存离线准备独立依赖");
            variables = setup.Attach(run.path, run.revision, Token, true);
            if (variables == null && setup.State.status != "idle")
                Log(inspector.name, "未复用初始化环境，改为本次只读检查 · " + setup.State.detail);
            if (variables != null)
            {
                var step = Add(inspector, "environment", run.path);
                var s = setup.State;
                lock (gate)
                {
                    step.result = "本机检查已通过，复用已初始化的项目环境。"
                        + (s.sdk == null ? "" : " .NET SDK " + s.sdk + (s.offline ? " · 本地 NuGet 缓存" : ""))
                        + (s.pnpm == null ? "" : " · Node " + s.node + " · pnpm " + s.pnpm) + "\n" + s.summary;
                    step.status = "done";
                    step.detail = "复用项目环境 · 无模型调用";
                    step.metered = true;
                    step.model = "本地校验";
                    Log(inspector.name, step.detail);
                }
            }
            var prepared = Git(run.path, "write-tree");
            string reason = Prerequisite(prepared);
            if (reason != "")
            {
                Verify(prepared, reason);
                status = "blocked";
                outcome = run.checkSummary;
                return;
            }
            if (variables == null && !Check(inspector, "environment", "只读评估环境。仅在有明确的阻断因素时判定不通过"))
            {
                status = "blocked";
                outcome = run.steps.Last().result;
            }
            else
            {
                Phase("plan", "总管正在拆分任务");
                bool approved = RunRounds(lead, workers, Plan(lead, workers), prepared, out outcome);
                status = approved ? "done" : "blocked";
                if (approved && run.autoPublish)
                {
                    Phase("publish", PublishPolicy.HasOpen(run) ? "有未完成项，核对代码并准备推送及评论" : "审核已通过，核对提交内容并准备 GitHub PR");
                    try
                    {
                        var publication = new Publication(run, gate, Token);
                        var message = publication.Send(() => {
                            var copy = run.ForPolling();
                            Recovery.ArchiveBeforePublish(Path.GetDirectoryName(Path.GetDirectoryName(root)), copy);
                            lock (gate) run.products = copy.products;
                        });
                        if (PublishPolicy.HasOpen(run) && String.IsNullOrEmpty(run.commentUrl))
                        {
                            status = "blocked";
                            outcome = message + "\n\n" + outcome;
                        }
                        lock (gate) run.publication = message;
                        Log("调度器", message);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        status = "failed";
                        lock (gate) run.publication = (PublishPolicy.PendingComment(run) ? "PR 已确认，未完成项评论待重试 · " : "发布未完成 · ") + Json.Clip(ex.Message, 800);
                        outcome = run.publication + "\n\n" + outcome;
                    }
                }
            }
        }
    }
}
