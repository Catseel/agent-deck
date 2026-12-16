using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;

namespace AgentDeck
{
    // Entries are derived from completed local histories, never arbitrary paths from the UI.
    sealed class WorktreeStorage
    {
        public sealed class Item
        {
            public string key = Guid.NewGuid().ToString("N"), id, name, path, note;
            public long bytes, generated;
            public bool removable;
            internal string home, project;
            internal List<string> folders = new List<string>();
        }

        static bool Same(string x, string y) { return String.Equals(x, y, StringComparison.OrdinalIgnoreCase); }
        static readonly Regex Id = new Regex(@"\A\d{8}-\d{6}-[a-f0-9]{6}\z");
        static readonly Regex Build = new Regex(@"\A(?:[\w. -]+/)*(bin|obj)\z");

        static string Git(string dir, params string[] args)
        {
            return Processes.Git(dir, CancellationToken.None, new[] { "--no-optional-locks" }.Concat(args).ToArray());
        }

        static bool Output(string tree, string rel)
        {
            if (rel != "frontend/node_modules" && rel != "node_modules" && !Build.IsMatch(rel)) return false;
            var dir = Path.GetFullPath(Path.Combine(tree, rel));
            if (!dir.StartsWith(tree + "\\", StringComparison.OrdinalIgnoreCase) || !Directory.Exists(dir)) return false;
            GeneratedFiles.Plain(dir);
            var parent = Path.GetDirectoryName(dir);
            if (Path.GetFileName(dir) == "node_modules")
                return File.Exists(Path.Combine(parent, "pnpm-lock.yaml")) && File.Exists(Path.Combine(dir, ".modules.yaml"))
                    && Directory.Exists(Path.Combine(dir, ".pnpm"));
            if (!Directory.EnumerateFiles(parent, "*.csproj").Any()) return false;
            if (Path.GetFileName(dir) == "obj") return File.Exists(Path.Combine(dir, "project.assets.json"));
            return Directory.EnumerateDirectories(dir).Any() && !Directory.EnumerateFiles(dir).Any()
                && Directory.EnumerateDirectories(dir).All(x => Path.GetFileName(x) == "Debug" || Path.GetFileName(x) == "Release");
        }

        static Run Read(string home, string project, string id)
        {
            Json.Require(Id.IsMatch(id), "无效任务编号");
            var file = Path.Combine(home, "history", id + ".json");
            GeneratedFiles.Plain(Path.GetDirectoryName(file));
            Json.Require((File.GetAttributes(file) & FileAttributes.ReparsePoint) == 0, "不读取链接记录");
            var run = Json.Read<Run>(File.ReadAllText(file));
            Json.Require(run.id == id && Same(run.repo, project) && !String.IsNullOrEmpty(run.ended)
                && new[] { "done", "failed", "stopped", "blocked" }.Contains(run.status)
                && run.branch == "codex/deck-" + id && Same(run.path, Path.Combine(home, "work", id, "result")),
                "记录不属于当前项目或尚未结束");
            return run;
        }

        static Item Inspect(string home, string project, Run run, string name, bool measure)
        {
            var path = Path.Combine(home, "work", run.id, name);
            var item = new Item { home = home, project = project, id = run.id, name = name, path = path };
            Json.Require(name == "result" || (Regex.IsMatch(name, @"\Adev-[1-9]\d{0,2}\z") &&
                run.steps.Any(s => s.phase == "develop" && Same(s.path, path))), "任务没有登记此工作树");
            GeneratedFiles.Plain(path);
            GeneratedFiles.Plain(project);
            var marker = Path.Combine(path, ".git");
            Json.Require(File.Exists(marker) && (File.GetAttributes(marker) & FileAttributes.ReparsePoint) == 0, "缺少工作树标记");
            var list = Git(project, "worktree", "list", "--porcelain", "-z").Split(new[] { "\0\0" }, StringSplitOptions.RemoveEmptyEntries);
            var record = list.SingleOrDefault(r => Same(r.Split('\0')[0], "worktree " + path.Replace('\\','/')));
            Json.Require(record != null && !record.Contains("\0locked") && !record.Contains("\0prunable")
                && record.Split('\0').Contains("HEAD " + (name == "result" && !String.IsNullOrEmpty(run.commit) ? run.commit : run.revision)) &&
                record.Split('\0').Contains(name == "result" ? "branch refs/heads/" + run.branch : "detached"),
                "工作树已锁定、分支或基线已改变");
            Json.Require(Same(Path.GetFullPath(Git(path, "rev-parse", "--show-toplevel")), path)
                && Same(Git(path, "rev-parse", "--path-format=absolute", "--git-common-dir"),
                    Git(project, "rev-parse", "--path-format=absolute", "--git-common-dir")), "工作树归属已改变");
            var entries = Git(path, "status", "--porcelain=v1", "-z", "--ignored=matching", "--untracked-files=normal")
                .Split(new[] { '\0' }, StringSplitOptions.RemoveEmptyEntries);
            bool other = false;
            foreach (var row in entries)
            {
                if (row.StartsWith("!! ") && row.EndsWith("/"))
                {
                    var rel = row.Substring(3).TrimEnd('/');
                    if (Output(path, rel) && Git(path, "ls-files", "--", rel).Length == 0)
                    {
                        item.folders.Add(Path.GetFullPath(Path.Combine(path, rel)));
                        continue;
                    }
                }
                other = true;
            }
            if (measure)
            {
                item.bytes = GeneratedFiles.Size(path);
                item.generated = item.folders.Sum(folder => GeneratedFiles.Size(folder));
            }
            item.removable = !other && !(name == "result" && run.stage == "publish" && (String.IsNullOrEmpty(run.pullRequest) || PublishPolicy.PendingComment(run)))
                && Git(path, "ls-files", "-v", "-z").Split(new[] { '\0' }, StringSplitOptions.RemoveEmptyEntries)
                    .All(row => row.StartsWith("H "));
            item.note = item.removable ? "干净工作树" : "保留代码和其他文件";
            return item;
        }

        public static List<Item> Scan(IEnumerable<string> homes, string project)
        {
            var found = new List<Item>();
            if (String.IsNullOrWhiteSpace(project)) return found;
            foreach (var home in homes.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var work = Path.Combine(home, "work");
                if (!Directory.Exists(work)) continue;
                GeneratedFiles.Plain(work);
                foreach (var root in Directory.EnumerateDirectories(work))
                {
                    Run run;
                    try { run = Read(home, project, Path.GetFileName(root)); GeneratedFiles.Plain(root); }
                    catch (Exception) { continue; }
                    foreach (var path in Directory.EnumerateDirectories(root))
                    {
                        var name = Path.GetFileName(path);
                        if (name != "result" && !Regex.IsMatch(name, @"\Adev-[1-9]\d{0,2}\z")) continue;
                        try { found.Add(Inspect(home, project, run, name, true)); }
                        catch (Exception ex) { found.Add(new Item { id = run.id, path = path, name = name,
                            note = "已保护 · " + Json.Clip(ex.Message, 120) }); }
                    }
                }
            }
            return found.OrderByDescending(i => i.id).ThenBy(i => i.name).ToList();
        }

        public static bool Clean(Item item, bool removeTree)
        {
            var run = Read(item.home, item.project, item.id);
            var fresh = Inspect(item.home, item.project, run, item.name, false);
            foreach (var folder in fresh.folders.Intersect(item.folders, StringComparer.OrdinalIgnoreCase))
                GeneratedFiles.Remove(Path.GetDirectoryName(folder), Path.GetFileName(folder));
            if (!removeTree || !item.removable || !fresh.removable) return false;
            var check = Inspect(item.home, item.project, run, item.name, false);
            if (!check.removable || check.folders.Count != 0) return false;
            Git(item.project, "worktree", "remove", check.path);
            return true;
        }

        public static void AfterSave(string home, Run saved)
        {
            if (String.IsNullOrEmpty(saved.path) || !Directory.Exists(saved.path) || !Directory.Exists(Path.Combine(saved.repo, ".git")) && !File.Exists(Path.Combine(saved.repo, ".git"))) return;
            var run = Read(home, saved.repo, saved.id);
            var root = Path.Combine(home, "work", run.id);
            if (!Directory.Exists(root)) return;
            GeneratedFiles.Plain(root);
            var errors = new List<string>();
            foreach (var path in Directory.GetDirectories(root))
            {
                var name = Path.GetFileName(path);
                if (name == "snapshot") continue;
                try
                {
                    var item = Inspect(home, run.repo, run, name, false);
                    if (item.folders.Count > 0 || (name != "result" && item.removable))
                        Clean(item, name != "result");
                }
                catch (Exception ex) { errors.Add(name + " · " + Json.Clip(ex.Message, 120)); }
            }
            Json.Require(errors.Count == 0, String.Join("，", errors));
        }
    }
}
