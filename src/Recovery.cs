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
        public string[] files;
        public int count;
    }

    // The client selects a named product. No client-supplied filesystem path is used.
    static class Recovery
    {
        public static bool Eligible(Run run)
        {
            return run != null && !String.IsNullOrEmpty(run.ended) &&
                (run.status == "blocked" || run.status == "failed" || run.status == "stopped");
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

        static void Snapshot(Run run, string folder, string tree, string key, string label)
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
                // Include unstaged and new files from interrupted workers without altering their index.
                // Only collect the explicitly staged changes of the integration tree.
                if (key != "result")
                {
                    vars["GIT_INDEX_FILE"] = index;
                    Processes.GitWith(vars, tree, token, "read-tree", "HEAD");
                    Processes.GitWith(vars, tree, token, "add", "-A", "--", ".");
                }
                string[] files = Processes.GitWith(vars, tree, token, "diff", "--cached", "--name-only", "-z", "HEAD", "--")
                    .Split(new[] { '\0' }, StringSplitOptions.RemoveEmptyEntries);
                if (files.Length == 0) return;
                Processes.GitWith(vars, tree, token, "diff", "--cached", "--binary", "--no-textconv", "--no-ext-diff",
                    "--output=" + temporary, "HEAD", "--");
                var hash = Digest(temporary);
                var final = Path.Combine(folder, hash + ".patch");
                if (!File.Exists(final)) File.Move(temporary, final);
                Json.Require(Digest(final) == hash, "补丁校验失败");
                if (run.products.Any(p => p.hash == hash)) return;
                run.products.Add(new WorkProduct { key = key, label = label, hash = hash, count = files.Length, files = files.Take(80).ToArray() });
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
                Action<string,string,string> save = (tree, key, label) => {
                    try { Snapshot(run, folder, tree, key, label); }
                    catch (Exception ex) { run.recoveryNotice += label + " · " + Json.Clip(ex.Message, 200) + "\n"; }
                };
                save(run.path, "result", "已集成改动");
                if (run.stage == "develop" || run.stage == "integrate")
                {
                    int n = 0;
                    foreach (var step in run.steps.Where(x => x.phase == "develop"))
                    {
                        var key = "dev-" + (++n);
                        if (step.integrated || !String.Equals(step.path, Path.Combine(root, key), StringComparison.OrdinalIgnoreCase)) continue;
                        save(step.path, key, step.name + " · 独立工作树");
                    }
                }
            }
            catch (Exception ex) { run.recoveryNotice = "未能保存补丁 · " + Json.Clip(ex.Message, 240); }
        }

        static string VerifiedPath(string home, Run run, WorkProduct product)
        {
            Json.Require(product != null && Regex.IsMatch(product.hash ?? "", @"\A[A-F0-9]{64}\z"), "补丁标识无效");
            var file = Path.Combine(Folder(home, run.id), product.hash + ".patch");
            Json.Require(File.Exists(file) && Digest(file) == product.hash, "历史补丁缺失或已改变，可选择只带入需求和反馈");
            return file;
        }

        public static object Preview(string home, Run run, string key)
        {
            var file = VerifiedPath(home, run, run.products.SingleOrDefault(p => p.key == key));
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
            var review = String.Join("\n\n", run.steps.Where(s => (s.phase == "review" || s.phase == "finish") &&
                !String.IsNullOrWhiteSpace(s.result)).Select(s => s.name + " · " + s.status + "\n" + s.result));
            return review.Length != 0 ? review : run.reviewContext ?? "";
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
                foreach (var p in previous.products.Where(p => selection == "all" || p.key == selection))
                {
                    var file = VerifiedPath(home, previous, p);
                    if (!patches.Contains(file)) patches.Add(file);
                }
            }
            next.carry = patches.ToArray();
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
