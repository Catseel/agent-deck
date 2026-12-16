using System;
using System.Text.RegularExpressions;
using System.Threading;
using System.Linq;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace AgentDeck
{
    // The task specifies a PR number. Only trusted transport responses supply repository,
    // branch and commit identity; agents cannot select the destination via their replies.
    static class TargetPull
    {
        internal const string Fields = "url,headRefName,headRefOid,baseRefName,isDraft,state,isCrossRepository";

        internal static Map Read(Run run, string repo, Func<string[],string> github)
        {
            Json.Require(run.targetPr > 0 && repo.Length > 0, "指定 PR 需要 GitHub origin 和有效编号");
            string number = run.targetPr.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var pr = Json.Read<Map>(github(new[] { "pr", "view", number, "--repo", repo, "--json", Fields }));
            Json.Require(String.Equals(pr.Str("url"), "https://github.com/" + repo + "/pull/" + number, StringComparison.OrdinalIgnoreCase)
                && pr.Str("state") == "OPEN" && Object.Equals(pr.Get("isCrossRepository"), false)
                && pr.Str("baseRefName") == "main" && pr.Str("headRefName") != "main" && pr.Str("headRefName") != ""
                && pr.Get("isDraft") is bool && Regex.IsMatch(pr.Str("headRefOid"), @"\A[0-9a-f]{40}\z"),
                "指定 PR 必须仍然开放、来自当前仓库的其他分支且目标为 main");
            return pr;
        }

        // A PR can already conflict with main before applying a saved repair.
        // Conflict marker blobs never enter a worktree. Keep the PR side as the
        // comparison baseline, and require explicit prior coverage of every conflict.
        internal static string CombinedTree(Run run, string head, CancellationToken token)
        {
            var rows = Processes.MergeTrees(run.path, token, run.revision, head)
                .Split(new[] { '\0' }, StringSplitOptions.RemoveEmptyEntries);
            Json.Require(rows.Length > 0 && Regex.IsMatch(rows[0], @"\A[a-f0-9]{40}\z"), "合并返回的 Git 树无效");
            if (rows.Length == 1) return rows[0];
            var conflicts = rows.Skip(1).ToArray();
            bool unlocked = String.IsNullOrEmpty(run.targetHead);
            bool verified = !unlocked && run.resolutionBase == run.revision;
            Json.Require(run.carry.Length > 0 && (verified || (unlocked && run.preferInherited)),
                "原 PR 与 main 有文件冲突，未自动覆盖。请先处理冲突，或在旧任务已包含解决版本时明确选择沿用上轮冲突文件。\n"
                + Json.Clip(String.Join("\n", conflicts), 900));
            run.mainConflicts = conflicts;
            run.resolutionBase = run.revision;
            return Scheduler.ResolveTree(run.path, System.IO.Path.GetDirectoryName(run.path), rows[0], head, conflicts, token);
        }

        internal static void Prepare(Run run, CancellationToken token, Func<string[],string> gh = null,
            Func<string[],string> repository = null)
        {
            if (run.targetPr == 0) return;
            token.ThrowIfCancellationRequested();
            Func<string[],string> git = repository ?? (args => Processes.Git(run.path, token, args));
            string repo = Publication.Repository(git(new[] { "remote", "get-url", "--all", "origin" }));
            var pr = Read(run, repo, gh ?? (args => Publication.Gh(run.path, token, args)));
            string head = pr.Str("headRefOid"), branch = pr.Str("headRefName");
            bool locked = !String.IsNullOrEmpty(run.targetHead);
            Json.Require(!locked || (run.targetHead == head && run.targetBranch == branch &&
                String.Equals(run.targetRepo, repo, StringComparison.OrdinalIgnoreCase)),
                "来源 PR 的仓库、分支或提交已变化。已保留原任务，请基于最新 PR 重新发起任务");
            git(new[] { "check-ref-format", "refs/heads/" + branch });
            Json.Require(git(new[] { "rev-parse", "HEAD" }) == run.revision &&
                git(new[] { "status", "--porcelain" }) == "", "导入 PR 前工作树必须保持在干净的 main 基线上");
            git(new[] { "fetch", "--no-tags", "origin", "refs/heads/" + branch });
            Json.Require(git(new[] { "rev-parse", "--verify", "FETCH_HEAD^{commit}" }) == head,
                "获取期间 PR 分支已变化，已停止导入");
            string tree;
            try
            {
                // No MERGE_HEAD, working-tree conflict markers, or local merge commit.
                tree = CombinedTree(run, head, token);
                Json.Require(Regex.IsMatch(tree, @"\A[0-9a-f]{40}\z"), "合并返回的 Git 树无效");
            }
            catch (InvalidOperationException ex)
            {
                throw new InvalidOperationException("无法把 PR 合入当前 main，请检查合并冲突及 Git 版本（需 2.38+）。" + ex.Message);
            }
            // The previous run's cumulative patch already includes the PR. Reapplying
            // it over the merged baseline would apply the same PR twice.
            if (!locked || run.carry.Length == 0)
            {
                git(new[] { "read-tree", "-m", "-u", "HEAD", tree });
                Json.Require(git(new[] { "write-tree" }) == tree, "导入的 PR 与合并树不一致");
            }
            run.targetRepo = repo;
            run.targetHead = head;
            run.targetBranch = branch;
            run.targetDraft = (bool)pr["isDraft"];
            run.targetTree = tree;
        }
    }
}
