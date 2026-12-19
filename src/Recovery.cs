using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;

namespace AgentDeck
{
    public sealed class WorkProduct
    {
        public string key, label, hash;
        public string deltaHash; // Worker contribution or plugin delta against verified prerequisites.
        public string[] files;
        public int count;
    }

    // The client selects a named product. No client-supplied filesystem path is used.
    static class Recovery
    {
        public static bool Eligible(Run run)
        {
            return run != null && !String.IsNullOrEmpty(run.ended) &&
                (run.status == "blocked" || run.status == "failed" || run.status == "stopped" ||
                 (run.status == "done" && run.publishedWithIssues));
        }

        static string Folder(string home, string id)
        {
            Json.Require(Regex.IsMatch(id ?? "", @"\A\d{8}-\d{6}-[a-f0-9]{6}\z"), "无效的来源任务");
            return Path.Combine(home, "recovery", id);
        }

        static string Digest(string path)
        {
            using (var sha = SHA256.Create())
            using (var file = File.OpenRead(path))
                return BitConverter.ToString(sha.ComputeHash(file)).Replace("-", "");
        }

        // Check and apply each patch to the evolving index. A single --check on
        // multiple files checks every patch against the initial index instead.
        public static void Apply(string path, string[] patches, CancellationToken token)
        {
            if (patches.Length == 0) return;
            var index = Path.Combine(Path.GetDirectoryName(path), Guid.NewGuid().ToString("N") + ".carry.index");
            var vars = new Dictionary<string,string> { { "GIT_INDEX_FILE", index } };
            try
            {
                var start = Processes.Git(path, token, "write-tree");
                Processes.GitWith(vars, path, token, "read-tree", start);
                foreach (var patch in patches)
                {
                    // An interrupted worker may have reverted the entire inherited
                    // diff. Its full snapshot is empty but its delta is a deletion.
                    Json.Require(Digest(patch) == Path.GetFileNameWithoutExtension(patch), "恢复补丁校验失败");
                    if (new FileInfo(patch).Length > 0)
                        Processes.GitWith(vars, path, token, "apply", "--cached", "--", patch);
                }
                var end = Processes.GitWith(vars, path, token, "write-tree");
                Json.Require(Processes.Git(path, token, "write-tree") == start, "应用补丁期间整合区已改变");
                if (end != start) Processes.Git(path, token, "read-tree", "-m", "-u", start, end);
                Json.Require(Processes.Git(path, token, "write-tree") == end, "工作树与补丁不一致");
            }
            finally
            {
                if (File.Exists(index)) File.Delete(index);
                if (File.Exists(index + ".lock")) File.Delete(index + ".lock");
            }
        }

        static string ArchiveDiff(Dictionary<string,string> vars, string tree, string folder,
            string temporary, string baseline)
        {
            Processes.GitWith(vars, tree, CancellationToken.None, "diff", "--cached", "--binary",
                "--no-textconv", "--no-ext-diff", "--output=" + temporary, baseline, "--");
            var hash = Digest(temporary);
            var final = Path.Combine(folder, hash + ".patch");
            if (!File.Exists(final)) File.Move(temporary, final);
            Json.Require(Digest(final) == hash, "补丁校验失败");
            return hash;
        }

        static void Snapshot(Run run, string folder, string tree, string key, string label, string baseTree = "",
            bool handoffOnly = false)
        {
            Json.Require(File.Exists(Path.Combine(tree, ".git")), "原工作树不存在");
            Json.Require((File.GetAttributes(tree) & FileAttributes.ReparsePoint) == 0, "不读取链接工作树");
            var token = CancellationToken.None;
            Json.Require(Processes.Git(tree, token, "rev-parse", "HEAD") == run.revision, "工作树已改变基线");
            if (key == "result")
                Json.Require(Processes.Git(tree, token, "branch", "--show-current") == run.branch, "任务分支已改变");
            var index = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".index");
            var temporary = index + ".patch";
            var vars = new Dictionary<string,string>();
            try
            {
                bool inherited = !String.IsNullOrEmpty(baseTree);
                bool incremental = key != "result" && inherited;
                if (inherited) Json.Require(Regex.IsMatch(baseTree, @"\A(?:[a-f0-9]{40}|[a-f0-9]{64})\z"), "工作树起始版本无效");
                // Track inherited files even if the developer also modified .gitignore.
                // Leave each worker's real index and all unstaged changes untouched.
                if (key != "result" || inherited)
                {
                    vars["GIT_INDEX_FILE"] = index;
                    Processes.GitWith(vars, tree, token, "read-tree", inherited ? baseTree : "HEAD");
                    if (!handoffOnly) Processes.GitWith(vars, tree, token, "add", "-A", "--", ".");
                }
                if (incremental && Processes.GitWith(vars, tree, token, "write-tree") == baseTree) return;
                string[] files = Processes.GitWith(vars, tree, token, "diff", "--cached", "--name-only", "-z", "HEAD", "--")
                    .Split(new[] { '\0' }, StringSplitOptions.RemoveEmptyEntries);
                // A plugin result gets its own delta against the combined prerequisite tree.
                // A full revert or a no-op still has a meaningful place in the graph.
                bool plugin = key == "result" && run.reader == "" && !String.IsNullOrEmpty(run.pluginId)
                    && !String.IsNullOrEmpty(run.pluginBaseTree);
                if (plugin && run.status == "done")
                    Json.Require(Processes.GitWith(vars, tree, token, "write-tree") == run.checkedTree,
                        "任务验收后版本已变化，不能提供前置成果");
                if (files.Length == 0 && !incremental && !plugin) return;
                var hash = ArchiveDiff(vars, tree, folder, temporary, "HEAD");
                if (run.products.Any(p => p.hash == hash)) return;
                string deltaHash = plugin ? ArchiveDiff(vars, tree, folder, temporary, run.pluginBaseTree) :
                    incremental ? ArchiveDiff(vars, tree, folder, temporary, baseTree) : null;
                run.products.Add(new WorkProduct { key = key, label = label, hash = hash, deltaHash = deltaHash,
                    count = files.Length, files = files.Take(80).ToArray() });
            }
            finally
            {
                if (File.Exists(index)) File.Delete(index);
                if (File.Exists(temporary)) File.Delete(temporary);
            }
        }

        public static void Capture(string home, Run run, string originHome, bool archiveCompleted = false)
        {
            if (!Eligible(run) && !(archiveCompleted && run.status == "done" && !String.IsNullOrEmpty(run.ended))) return;
            if (run.products.Count != 0 || String.IsNullOrEmpty(run.path)) return;
            try
            {
                var folder = Folder(home, run.id);
                var root = Path.Combine(originHome, "work", run.id);
                Json.Require(String.Equals(Path.Combine(root, "result"), run.path, StringComparison.OrdinalIgnoreCase)
                    && run.branch == "codex/deck-" + run.id, "未识别原工作区，保留报告供参考");
                Directory.CreateDirectory(folder);
                Action<string,string,string,string> save = (tree, key, label, baseline) => {
                    try { Snapshot(run, folder, tree, key, label, baseline); }
                    catch (Exception ex)
                    {
                        run.recoveryNotice += label + " · " + Json.Clip(ex.Message, 200) + "\n";
                        if (key != "result" || String.IsNullOrEmpty(baseline) || run.products.Count != 0) return;
                        // Only a failed shared snapshot falls back. A successful empty
                        // snapshot is a deliberate revert. Never trust the live index here.
                        run.recoveryNotice += "当前成员另有改动未归档，仍保留在原共享工作树，请手动核对。\n";
                        Snapshot(run, folder, tree, key, "上次已交接版本（不含现场改动）", baseline, handoffOnly: true);
                    }
                };
                // A failed shared step can leave unstaged and untracked edits. Archive
                // the whole result once with a temporary index, never as a worker delta.
                var pending = run.steps.LastOrDefault(s => s.phase == "develop" && s.attempted && !s.integrated
                    && String.Equals(s.path, run.path, StringComparison.OrdinalIgnoreCase));
                if (pending != null && run.stage == "develop")
                    save(run.path, "result", "共享工作树改动（含未暂存）", pending.baseTree);
                else save(run.path, "result", "已集成改动", "");
                if (run.stage == "develop" || run.stage == "integrate")
                {
                    int n = 0;
                    foreach (var step in run.steps.Where(x => x.phase == "develop"))
                    {
                        var key = "dev-" + (++n);
                        if (step.integrated || !String.Equals(step.path, Path.Combine(root, key), StringComparison.OrdinalIgnoreCase)) continue;
                        save(step.path, key, step.name + " · 独立工作树", step.baseTree);
                    }
                }
            }
            catch (Exception ex) { run.recoveryNotice += "未能保存补丁 · " + Json.Clip(ex.Message, 240); }
        }

        internal static string VerifiedPath(string home, Run run, string hash)
        {
            Json.Require(Regex.IsMatch(hash ?? "", @"\A[A-F0-9]{64}\z"), "补丁标识无效");
            var file = Path.Combine(Folder(home, run.id), hash + ".patch");
            Json.Require(File.Exists(file) && Digest(file) == hash, "历史补丁缺失或已改变，可选择只带入需求和反馈");
            return file;
        }

        public static object Preview(string home, Run run, string key)
        {
            var product = run.products.SingleOrDefault(p => p.key == key);
            var file = VerifiedPath(home, run, product == null ? null : product.hash);
            const int limit = 64000;
            var buffer = new char[limit + 1];
            using (var reader = File.OpenText(file))
            {
                var size = reader.ReadBlock(buffer, 0, buffer.Length);
                return new { text = new string(buffer, 0, Math.Min(limit, size)), truncated = size > limit };
            }
        }

        public static string Review(Run run)
        {
            var recent = run.steps.Where(s => (s.phase == "review" || s.phase == "finish") &&
                !String.IsNullOrWhiteSpace(s.result)).GroupBy(s => s.round)
                .OrderByDescending(g => g.Key).FirstOrDefault();
            if (recent == null) return run.reviewContext ?? "";
            return String.Join("\n\n", recent.Select(s => s.name + " · " + s.status + "\n" + s.result));
        }

        public static void ArchiveBeforePublish(string home, Run run)
        {
            var folder = Folder(home, run.id);
            Directory.CreateDirectory(folder);
            Snapshot(run, folder, run.path, "result", "已审核改动");
        }

        public static void Configure(string home, Run next, Run previous, string selection, string note)
        {
            Json.Require(Eligible(previous) && String.Equals(previous.repo, next.repo, StringComparison.OrdinalIgnoreCase),
                "请从当前项目未完成的任务继续");
            Json.Require(note.Length > 0 && note.Length <= 4000, "请补充 1 至 4000 字的调整要求");
            if (String.IsNullOrEmpty(selection))
                selection = previous.products.Any(p => p.key == "result") ? "result" :
                    previous.products.Count > 1 ? "all" : previous.products.Count == 1 ? previous.products[0].key : "none";
            Json.Require(selection == "none" || previous.products.Any(p => p.key == selection) ||
                (selection == "all" && previous.products.Count > 1), "请明确选择要沿用的成果");
            var patches = new List<string>();
            if (selection != "none")
            {
                Json.Require(next.reader == "", "沿用代码时请选择团队开发");
                // Single selection always restores the complete workspace. In a group
                // the result carries the shared baseline exactly once; interrupted
                // workers contribute only their own changes. Older records without
                // a delta still use strict full patches, so overlaps fail closed.
                foreach (var p in previous.products.Where(p => selection == "all" || p.key == selection)
                    .OrderByDescending(p => p.key == "result"))
                {
                    var file = VerifiedPath(home, previous, p.hash);
                    if (selection == "all" && p.key != "result" && p.deltaHash != null)
                        file = VerifiedPath(home, previous, p.deltaHash);
                    if (!patches.Contains(file)) patches.Add(file);
                }
            }
            next.carry = patches.ToArray();
            next.round = Math.Max(Math.Max(1, previous.lineageDepth), previous.round) + 1;
            next.findings = new List<Finding>(previous.findings ?? new List<Finding>());
            if (previous.targetPr > 0)
            {
                Json.Require(next.targetPr == 0 || next.targetPr == previous.targetPr, "续修不能改指其他 PR");
                next.targetPr = previous.targetPr;
                next.targetHead = !String.IsNullOrEmpty(previous.pullRequest) && !String.IsNullOrEmpty(previous.commit)
                    ? previous.commit : previous.targetHead;
                next.targetBranch = previous.targetBranch;
                next.targetRepo = previous.targetRepo;
            }
            next.parentId = previous.id;
            next.rootId = String.IsNullOrEmpty(previous.rootId) ? previous.id : previous.rootId;
            next.originalTask = String.IsNullOrEmpty(previous.originalTask) ? previous.task : previous.originalTask;
            next.reviewContext = Review(previous);
            next.adjustment = note;
            next.inherited = selection;
            next.priorInstructions = (previous.priorInstructions + "\n" + previous.adjustment).Trim();
            if (next.priorInstructions.Length > 6000)
                next.priorInstructions = next.priorInstructions.Substring(next.priorInstructions.Length - 6000);
            var reports = previous.steps.Where(s => s.phase == "develop" || s.status == "failed")
                .OrderByDescending(s => s.status == "failed" || s.status == "blocked")
                .ThenByDescending(s => s.phase == "review" || s.phase == "finish")
                .Select(s => s.name + " · " + s.status + "\n" + Json.Clip(String.IsNullOrWhiteSpace(s.result) ? s.detail ?? "" : s.result, 1100));
            next.priorReport = (next.originalTask == next.task ? "" : "原始需求\n" + next.originalTask + "\n") +
                "来源任务 " + previous.id + "，原始任务 " + next.rootId +
                "\n最近的代码审核与总管意见（保留原文）\n" + next.reviewContext +
                (previous.stage == "finish" && next.reviewContext.Length > 0 ? "" : "\n上轮状态\n" + Json.Clip(previous.stage + "\n" + previous.outcome, 3600)) +
                "\n开发报告摘要\n" + Json.Clip(String.Join("\n", reports), 4500);
        }
    }
}
