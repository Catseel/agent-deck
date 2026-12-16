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
    // Publication is host-owned. Agents only edit their own worktrees and never
    // supply shell commands, branch names, remote addresses or PR destinations.
    sealed class Publication
    {
        readonly Run run;
        readonly CancellationToken token;
        readonly object gate;
        readonly Func<string[],string> github;
        readonly Func<string[],string> git;

        internal Publication(Run task, object sync, CancellationToken cancellation,
            Func<string[],string> gh = null, Func<string[],string> repository = null)
        {
            run = task;
            gate = sync;
            token = cancellation;
            git = repository ?? (args => Processes.Git(task.path, token, args));
            github = gh ?? (args => Gh(run.path, token, args));
        }

        internal static string Gh(string path, CancellationToken token, string[] args)
        {
            token.ThrowIfCancellationRequested();
            var env = new Dictionary<string,string> { { "GH_PROMPT_DISABLED", "1" }, { "GH_NO_UPDATE_NOTIFIER", "1" },
                { "GH_HOST", "github.com" } };
            using (var p = Processes.StartWith(env, Processes.Find("gh.exe"), path, args))
            using (token.Register(() => Processes.Kill(p)))
            {
                p.StandardInput.Close();
                var output = p.StandardOutput.ReadToEndAsync();
                var errors = p.StandardError.ReadToEndAsync();
                if (!p.WaitForExit(90000)) { Processes.Kill(p); throw new TimeoutException("GitHub 操作超时，请核对远端分支与 PR"); }
                token.ThrowIfCancellationRequested();
                // Don't put raw gh diagnostics (which can include account information) into the task history.
                Json.Require(p.ExitCode == 0, "GitHub CLI " + args[0] + " " + args[1] + " 失败，请检查 gh 登录、仓库权限和网络");
                return output.Result.Trim();
            }
        }

        string Git(params string[] args) { return git(args); }

        internal static string Repository(string url)
        {
            var match = Regex.Match(url, @"\A(?:https://github\.com/|git@github\.com:|ssh://git@github\.com/)([a-z0-9-]+/[\w.-]+?)(?:\.git)?/?\z",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            return match.Success ? match.Groups[1].Value : "";
        }

        void Validate(string head, string repo)
        {
            token.ThrowIfCancellationRequested();
            Json.Require(Git("branch", "--show-current") == run.branch && Git("rev-parse", "HEAD") == head &&
                Git("write-tree") == run.reviewedTree && Git("diff", "--name-only", "--").Length == 0,
                "审核后工作区、分支或基线有变化，已停止发布");
            Json.Require(Repository(Git("remote", "get-url", "--all", "origin")) == repo &&
                String.Equals(Repository(Git("remote", "get-url", "--push", "--all", "origin")), repo, StringComparison.OrdinalIgnoreCase),
                "origin 的抓取与推送地址必须指向同一个 GitHub 仓库");
        }

        string SendTarget(Action beforeCommit, string repo)
        {
            Json.Require(String.Equals(repo, run.targetRepo, StringComparison.OrdinalIgnoreCase) && repo != ""
                && Regex.IsMatch(run.targetHead ?? "", @"\A[0-9a-f]{40}\z")
                && Regex.IsMatch(run.targetTree ?? "", @"\A[0-9a-f]{40}\z"),
                "目标 PR 缺少已验证的仓库或基线，已停止发布");
            Validate(run.commit == "" ? run.revision : run.commit, repo);
            var pr = TargetPull.Read(run, repo, github);
            Json.Require(pr.Str("headRefName") == run.targetBranch &&
                (pr.Str("headRefOid") == run.targetHead || (run.commit != "" && pr.Str("headRefOid") == run.commit)),
                "原 PR 的分支或提交已变化，已停止发布。请基于最新 PR 重新验收");
            var target = "refs/heads/" + run.targetBranch;
            Git("check-ref-format", target);
            if (run.reviewedTree == run.targetTree || run.reviewedTree == Git("rev-parse", run.targetHead + "^{tree}"))
            {
                Json.Require(run.commit == "", "已有提交与目标 PR 的基线不符");
                lock (gate)
                {
                    run.pullRequest = pr.Str("url");
                    run.targetDraft = (bool)pr["isDraft"];
                }
                return "相对原 PR 没有新改动，未创建空提交 · " + run.pullRequest;
            }

            // The local task remains anchored to main until the exact reviewed tree
            // is committed. Parent the update on the locked PR head for a normal
            // fast-forward push. Include main when it has advanced independently.
            bool includeMain = Git("merge-base", run.revision, run.targetHead) != run.revision;
            if (run.commit == "")
            {
                beforeCommit();
                Validate(run.revision, repo);
                var args = new List<string> { "commit-tree", run.reviewedTree, "-p", run.targetHead };
                if (includeMain) args.AddRange(new[] { "-p", run.revision });
                args.AddRange(new[] { "-m", "Agent Deck · " + run.id + " · 更新 PR #" + run.targetPr });
                string sha = Git(args.ToArray());
                Git("update-ref", "HEAD", sha, run.revision);
                lock (gate) run.commit = sha;
            }
            Validate(run.commit, repo);
            Json.Require(Git("show", "-s", "--format=%T %P", "HEAD") ==
                run.reviewedTree + " " + run.targetHead + (includeMain ? " " + run.revision : ""),
                "提交的代码树或父提交与验收记录不符，已停止推送");

            // A previous push may have succeeded just before a readback outage.
            // Never create a second PR, change its review state or force-push.
            if (pr.Str("headRefOid") != run.commit)
            {
                // Archiving may take time. Refresh the PR as well as the Git ref
                // to catch closure or retargeting before the irreversible step.
                pr = TargetPull.Read(run, repo, github);
                Json.Require(pr.Str("headRefName") == run.targetBranch && pr.Str("headRefOid") == run.targetHead &&
                    Git("ls-remote", "--refs", "origin", target) == run.targetHead + "\t" + target,
                    "目标分支已移动或已删除，未推送。请基于最新 PR 重新验收");
                Git("push", "origin", run.commit + ":" + target);
                token.ThrowIfCancellationRequested();
            }
            var after = TargetPull.Read(run, repo, github);
            Json.Require(after.Str("headRefName") == run.targetBranch && after.Str("headRefOid") == run.commit
                && Object.Equals(after.Get("isDraft"), pr.Get("isDraft")), "PR 回读与目标提交或审阅状态不符，请核对 GitHub");
            lock (gate)
            {
                run.pullRequest = after.Str("url");
                run.targetDraft = (bool)after["isDraft"];
            }
            return "已更新原 PR，审阅状态保持不变 · " + run.pullRequest;
        }

        public string Send(Action beforeCommit)
        {
            var steps = run.steps.Where(s => s.round == run.round).ToArray();
            Json.Require(run.autoPublish && steps.Any(s => s.phase == "review" && s.status == "done") &&
                steps.Any(s => s.phase == "finish" && s.status == "done") &&
                !steps.Any(s => s.status == "failed" || s.status == "blocked" || s.status == "stopped") &&
                Regex.IsMatch(run.id, @"\A\d{8}-\d{6}-[a-f0-9]{6}\z") && run.branch == "codex/deck-" + run.id,
                "必须完成本轮独立审核与总管复核，且只能发布本次任务分支");
            Json.Require(run.round == 0 || (run.round > 0 && run.checkedTree == run.reviewedTree &&
                !String.IsNullOrEmpty(run.checkedTree) && (run.checkStatus == "passed" || run.checkStatus == "skipped")),
                "整合验收未完成或验收、审核代码树不一致，已停止发布");
            if (run.targetPr != 0)
                return SendTarget(beforeCommit, Repository(Git("remote", "get-url", "--all", "origin")));
            Json.Require(String.IsNullOrEmpty(run.targetHead), "任务缺少原 PR 编号，不创建重复 PR");
            var names = Git("diff", "--name-only", "-z", run.revision, run.reviewedTree, "--")
                .Split(new[] { '\0' }, StringSplitOptions.RemoveEmptyEntries);
            if (names.Length == 0) return "本轮没有代码差异，未创建空提交或 PR";
            if (!Git("remote").Split('\n').Select(x => x.Trim()).Contains("origin")) return "本地项目没有 origin，改动已保留在结果工作树";
            var repo = Repository(Git("remote", "get-url", "--all", "origin"));
            if (repo == "") return "当前 origin 不是受支持的 GitHub 地址，改动已保留在结果工作树";
            Validate(run.commit == "" ? run.revision : run.commit, repo);
            if (run.commit != "") Json.Require(Git("rev-parse", "HEAD^") == run.revision, "提交父版本已变化，停止重试");
            var title = "Agent Deck · " + run.id + " · " + Json.Clip(Path.GetFileName(names[0]), 90)
                + (names.Length > 1 ? " 等 " + names.Length + " 个文件" : "");
            var body = "## 改动说明\n\n本次团队开发涉及 " + names.Length + " 个文件。\n\n" +
                String.Join("\n", names.Take(60).Select(n => "- " + Json.Encode(n).Replace("<", "&lt;").Replace("@", "＠"))) +
                "\n\n## 完成项\n\n- [x] 集成开发工作树的改动\n- [x] 独立审核通过\n- [x] 总管复核通过\n\n" +
                "## 验证记录\n\n- 基线 " + run.revision + "\n- 双重审核与提交的 Git 树一致，树 ID 为 " + run.reviewedTree +
                (run.round == 0 ? "" : run.checkStatus == "passed" ? "\n- 整合验收通过，验收代码树与审核代码树一致。" :
                    "\n- 未配置项目测试门禁，仅完成整合代码树一致性检查。") +
                "\n- 两次审核均针对集成差异。具体测试记录和审核报告保留在本机任务 " + run.id + "。\n\n" +
                "## 截图与限制\n\n自动发布未上传本地截图或模型对话。请通过 Files changed 和仓库 CI 复核。";
            const string fields = TargetPull.Fields;
            var open = Json.Read<Map[]>(github(new[] { "pr", "list", "--repo", repo, "--state", "open", "--head", run.branch,
                "--base", "main", "--json", fields })).Where(p => Object.Equals(p.Get("isCrossRepository"), false)).ToArray();
            Json.Require(open.Length <= 1, "同一分支有多个 PR，已停止发布");
            if (run.commit == "")
            {
                beforeCommit();
                Validate(run.revision, repo);
                Git("commit", "-m", title);
                var sha = Git("rev-parse", "HEAD");
                Json.Require(Git("rev-parse", "HEAD^") == run.revision && Git("rev-parse", "HEAD^{tree}") == run.reviewedTree,
                    "提交内容与审核树不一致，已停止推送");
                lock (gate) run.commit = sha;
            }
            Validate(run.commit, repo);
            Json.Require(Git("rev-parse", "HEAD^{tree}") == run.reviewedTree, "提交已变化，已停止推送");
            Git("push", "origin", run.commit + ":refs/heads/" + run.branch);
            token.ThrowIfCancellationRequested();
            string url;
            if (open.Length == 0)
                url = github(new[] { "pr", "create", "--repo", repo, "--base", "main", "--head", run.branch, "--title", title, "--body", body });
            else url = open[0].Str("url");
            Json.Require(Regex.IsMatch(url, @"\Ahttps://github\.com/" + Regex.Escape(repo) + @"/pull/\d+\z", RegexOptions.IgnoreCase),
                "无法确认 GitHub PR 地址");
            var pr = Json.Read<Map>(github(new[] { "pr", "view", url, "--repo", repo, "--json", fields }));
            Json.Require(pr.Str("headRefOid") == run.commit && pr.Str("headRefName") == run.branch && pr.Str("baseRefName") == "main"
                && pr.Str("state") == "OPEN" && Object.Equals(pr.Get("isCrossRepository"), false)
                && Object.Equals(pr.Get("isDraft"), open.Length == 0 ? false : open[0].Get("isDraft")), "PR 回读不匹配，请查看 GitHub");
            lock (gate) run.pullRequest = url;
            return (open.Length == 0 ? "已创建可审阅的 PR" : "已更新原 PR，审阅状态保持不变") + " · " + url;
        }
    }
}
