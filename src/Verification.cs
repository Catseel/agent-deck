using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace AgentDeck
{
    sealed partial class Scheduler
    {
        const string Critical = "tools/testing/run-tests.ps1";

        void PrepareCandidate()
        {
            var legacy = run.targetPr > 0 && run.targetHead == "" && run.carry.Length > 0;
            if (run.targetPr > 0)
            {
                Phase("target", "锁定当前仓库 PR #" + run.targetPr + "，核对与 main 的合并结果");
                try { TargetPull.Prepare(run, Token); }
                catch { if (legacy) run.targetPr = 0; throw; }
                Log("调度器", "PR #" + run.targetPr + " · " + run.targetHead + " · " + run.targetBranch);
                // Legacy archives are complete diffs against main, not incremental PR patches.
                if (legacy) Git(run.path, "read-tree", "-m", "-u", run.targetTree, run.revision);
            }
            if (run.parentId == "") return;
            Log("调度器", "继续任务 " + run.parentId + " · 带入 " + run.carry.Length + " 份补丁，原任务保留");
            try
            {
                Carry(run.path);
                if (!legacy) return;
                string[] conflicts;
                var inherited = Git(run.path, "write-tree");
                var combined = MergeLegacy(run.path, root, run.revision, inherited, run.targetTree, run.preferInherited, Token, out conflicts);
                if (run.mainConflicts.Length > 0)
                {
                    var touched = Git(run.path, "diff", "--no-renames", "--name-only", "-z", run.revision, inherited, "--").Split('\0');
                    Json.Require(run.mainConflicts.All(f => touched.Contains(f)), "上轮补丁没有覆盖原 PR 的全部冲突文件，已停止。");
                    combined = ResolveTree(run.path, root, combined, inherited, run.mainConflicts, Token);
                    conflicts = conflicts.Union(run.mainConflicts).ToArray();
                }
                Git(run.path, "read-tree", "-m", "-u", inherited, combined);
                Json.Require(Git(run.path, "write-tree") == combined, "旧任务与 PR 合并后版本不匹配");
                if (conflicts.Length > 0)
                {
                    run.conflictNotice = "按用户选择，以下冲突文件沿用上轮完整版本，需逐项核对 PR 独有逻辑是否保留。\n" +
                        Json.Clip(String.Join("\n", conflicts), 3000);
                    Log("调度器", run.conflictNotice);
                }
            }
            catch
            {
                // Failed imports must never be treated as complete, locked PR archives.
                if (legacy) { run.targetPr = 0; run.targetHead = run.targetBranch = run.targetRepo = run.targetTree = ""; }
                throw;
            }
        }

        internal static string MergeLegacy(string path, string root, string revision, string inherited, string target,
            bool prefer, CancellationToken token, out string[] conflicts)
        {
            // These objects have no refs. Both trees were constructed from the same main.
            Func<string,string> tip = tree => Processes.Git(path, token, "-c", "user.name=Agent Producer",
                "-c", "user.email=local@agentdeck.invalid", "commit-tree", tree, "-p", revision, "-m", "merge input");
            var merged = Processes.MergeTrees(path, token, tip(inherited), tip(target));
            var rows = merged.Split(new[] { '\0' }, StringSplitOptions.RemoveEmptyEntries);
            Json.Require(rows.Length > 0 && System.Text.RegularExpressions.Regex.IsMatch(rows[0], @"\A[a-f0-9]{40}\z"), "无法核对合并结果");
            conflicts = rows.Skip(1).ToArray();
            if (conflicts.Length == 0) return rows[0];
            Json.Require(prefer, "上轮补丁与原 PR 有冲突，已停止。请从来源任务重试，确认后才可沿用上轮冲突文件。\n" +
                Json.Clip(String.Join("\n", conflicts), 1200));
            return ResolveTree(path, root, rows[0], inherited, conflicts, token);
        }

        internal static string ResolveTree(string path, string root, string tree, string inherited, string[] conflicts, CancellationToken token)
        {
            var spec = Path.Combine(root, "conflicts.paths");
            File.WriteAllText(spec, String.Join("\0", conflicts) + "\0", new System.Text.UTF8Encoding(false));
            var vars = new Dictionary<string,string> { { "GIT_INDEX_FILE", Path.Combine(root, "combined.index") } };
            Processes.GitWith(vars, path, token, "read-tree", tree);
            Processes.GitWith(vars, path, token, "--literal-pathspecs", "restore", "--source=" + inherited, "--staged",
                "--pathspec-from-file=" + spec, "--pathspec-file-nul");
            return Processes.GitWith(vars, path, token, "write-tree");
        }

        bool SameIndex(string tree)
        {
            return Git(run.path, "rev-parse", "HEAD") == run.revision &&
                Git(run.path, "branch", "--show-current") == run.branch &&
                Git(run.path, "write-tree") == tree &&
                Git(run.path, "ls-files", "-v", "-z").Split(new[] { '\0' }, StringSplitOptions.RemoveEmptyEntries).All(x => x.StartsWith("H "));
        }

        bool SameTree(string tree)
        {
            return SameIndex(tree) &&
                Git(run.path, "diff", "--no-ext-diff", "--no-textconv", "--name-only", "--").Length == 0 &&
                Git(run.path, "ls-files", "--others", "--exclude-standard").Length == 0;
        }

        bool HasGate(string tree)
        {
            return Git(run.path, "ls-tree", tree, "--", Critical).Length != 0;
        }

        string Prerequisite(string tree)
        {
            if (!HasGate(run.revision) && !HasGate(tree))
                return team.checkMode == "critical" ? "项目没有 tools/testing/run-tests.ps1，无法执行指定的 critical。" : "";
            if (!run.trustChecks) return "请先确认信任本项目的代码，允许在本机运行整合测试。";
            if (variables == null) return "critical 需要已初始化的项目环境，请先初始化或修复依赖。";
            if (Git(run.path, "diff", "--name-only", run.revision, tree, "--", Critical).Length != 0)
                return "候选代码改动了自动测试入口，已停止执行。请独立核验入口。";
            var file = Path.Combine(run.path, Critical);
            GeneratedFiles.Plain(Path.GetDirectoryName(file));
            if (!File.Exists(file) || (File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                return "自动测试入口缺失或指向链接。";
            return "";
        }

        bool Verify(string tree, string preflight = null)
        {
            Phase("verify", "核对整合版本并执行本地验收 · " + tree.Substring(0, 10));
            var step = Add(new Agent { id = "local-check", name = "整合验收", role = "verification",
                model = "本地校验", provider = "local" }, "verify", run.path);
            lock (gate)
            {
                step.started = DateTime.Now.ToString("o");
                step.status = "running";
                step.metered = true;
                step.detail = "正在校验 Git 树 " + tree;
            }
            string state = "unavailable", summary = preflight ?? "";
            try
            {
                if (preflight == null)
                {
                    if (!SameTree(tree)) state = "changed";
                    else if ((summary = Prerequisite(tree)) == "")
                    {
                        if (!HasGate(tree))
                        {
                            state = "skipped";
                            summary = "已核对整合版本。无支持的 critical 入口，未自动执行项目测试，需审核员核验。";
                        }
                        else
                        {
                            state = "failed";
                            summary = IntegratedTests.Execute(run.path, variables, Token, team.timeout, detail => {
                                lock (gate) step.detail = Json.Clip(detail, 300);
                                Log("整合验收", detail);
                            });
                            state = "passed";
                        }
                    }
                }
            }
            catch (OperationCanceledException) { summary = "已停止整合验收"; throw; }
            catch (IntegratedTests.TestFailures ex)
            {
                summary = Json.Clip(ex.Message, 1800);
                lock (gate) run.failedTests = ex.Count;
            }
            catch (Exception ex) { summary = Json.Clip(ex.Message, 1800); }
            finally
            {
                if (!Token.IsCancellationRequested)
                {
                    try { if (!SameTree(tree)) state = "changed"; }
                    catch (Exception) { state = "changed"; }
                }
                if (state == "changed") summary = "验收目录或 Git 树已变化，本次结果作废，请核对工作区。";
                lock (gate)
                {
                    run.checkedTree = tree;
                    run.checkSummary = summary;
                    run.checkStatus = state;
                    step.result = "Git 树 " + tree + "\n" + summary;
                    step.detail = summary;
                    step.status = Token.IsCancellationRequested ? "stopped" : ChecksAllowReview ? "done" : "blocked";
                    step.ended = DateTime.Now.ToString("o");
                    Log(step.name, summary);
                }
            }
            return ChecksAllowReview;
        }

        bool ChecksAllowReview { get { return run.checkStatus == "passed" || run.checkStatus == "skipped"; } }

        bool StillVerified(string tree)
        {
            if (run.checkedTree == tree && SameTree(tree)) return true;
            lock (gate)
            {
                run.checkStatus = "changed";
                run.checkSummary = "审核期间工作区或 Git 树发生变化，验收已失效，未发布。";
                Log("调度器", run.checkSummary);
            }
            return false;
        }

        bool RunRounds(Agent lead, Agent[] workers, Dictionary<string,string> plan, string tree, out string outcome)
        {
            var reviewer = team.agents.Single(a => a.role == "reviewer");
            var seen = new HashSet<string>();
            Run previous = null;
            outcome = "";
            for (int attempt = 1; ; ++attempt)
            {
                lock (gate)
                {
                    if (attempt > 1) run.round++;
                    run.checkStatus = run.checkSummary = run.reviewedTree = run.checkedTree = "";
                    run.reviewerAllowsIssues = run.managerAllowsIssues = false;
                    run.failedTests = 0;
                }
                Phase("develop", "第 " + run.round + " 轮 · 已分配 " + plan.Count + " 项工作");
                if (team.sharedWorkspace) tree = DevelopShared(workers, plan, tree);
                else
                {
                    Develop(workers, plan);
                    tree = Git(run.path, "write-tree");
                }
                if (!seen.Add(tree))
                {
                    outcome = "本轮代码与已验收版本相同，停止重复调用。\n" + outcome;
                    if (previous == null || tree != previous.reviewedTree || !SameTree(tree)) return false;
                    lock (gate)
                    {
                        run.reusedReviewRound = previous.round;
                        run.checkedTree = previous.checkedTree;
                        run.reviewedTree = previous.reviewedTree;
                        run.checkStatus = previous.checkStatus;
                        run.checkSummary = previous.checkSummary;
                        run.failedTests = previous.failedTests;
                        run.reviewerAllowsIssues = previous.reviewerAllowsIssues;
                        run.managerAllowsIssues = previous.managerAllowsIssues;
                    }
                    if (!PublishPolicy.CanSend(run)) return false;
                    Log("调度器", "返工未改动代码，沿用第 " + previous.round + " 轮的同版本验收与双审记录");
                    return true;
                }
                bool tested = Verify(tree);
                if (!tested && run.checkStatus != "failed") { outcome = run.checkSummary; return false; }
                lock (gate) run.reviewedTree = tree;
                var evidence = "\n整合版本 " + tree + "，本机验收 " + run.checkStatus + "\n" + run.checkSummary +
                    (team.sharedWorkspace ? "\n成员依次在同一工作树开发，阶段报告不能替代最终整合验收。\n" :
                        "\n成员的并行报告仅对应各自的开发副本，不能作为整合通过依据。\n") +
                    Json.Encode(run.steps.Where(s => s.phase == "develop" && s.round == run.round)
                        .Select(s => new { s.id, s.name, task = plan[s.id], result = Json.Clip(s.result, 900) }));
                Phase("review", "独立审核已验收的整合版本");
                bool approved = Review(reviewer, workers, evidence);
                var review = run.steps.Last().result;
                if (!StillVerified(tree)) { outcome = run.checkSummary; return false; }
                Phase("finish", "总管核对验收、缺陷清单及需求");
                bool verified = Check(lead, "finish", "只读核对 git diff --cached HEAD 和原需求。评估审核证据与尚未覆盖的场景。"
                    + "不要重复运行已执行的测试，不能以单独开发副本的测试代替本机验收。区分本轮回归与未改变的历史风险。"
                    + evidence + "\n独立审核通过=" + approved + "\n" + review);
                if (!StillVerified(tree)) { outcome = run.checkSummary; return false; }
                outcome = "整合验收 · " + run.checkSummary + "\n\n" +
                    (approved ? "" : "独立审核未通过\n" + review + "\n\n") + run.steps.Last().result;
                if (tested && approved && verified && !PublishPolicy.HasOpen(run)) return true;
                if (attempt < team.maxRounds && !approved)
                {
                    plan = RepairPlan(workers, run.findings);
                    if (plan.Count > 0)
                    {
                        previous = PublishPolicy.CanSend(run) ? run.ForPolling() : null;
                        Log("调度器", "仅重派有明确复现证据的未完成项 · " + String.Join("、", plan.Keys));
                        continue;
                    }
                }
                if (!PublishPolicy.CanSend(run)) return false;
                outcome = "仍有未完成项，按无 P0/P1 的发布设置推送并注明风险。\n\n" + outcome;
                return true;
            }
        }
    }
}
