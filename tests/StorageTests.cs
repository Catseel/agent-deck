using System;
using System.IO;
using System.Linq;
using System.Threading;

namespace AgentDeck
{
    static class StorageTests
    {
        static string Git(string root, params string[] args)
        {
            return Processes.Git(root, CancellationToken.None, args);
        }
        static void Check(bool value, string message)
        {
            if (!value) throw new Exception(message);
        }
        static void FileAt(string file, string text)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            File.WriteAllText(file, text);
        }
        static void Main()
        {
            var root = Path.Combine(Path.GetTempPath(), "deck-disk-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            var local = Directory.CreateDirectory(Path.Combine(root, "local")).FullName;
            var dest = Path.Combine(root, "数据 store");
            var repo = Directory.CreateDirectory(Path.Combine(root, "repo")).FullName;
            var home = Path.Combine(local, "AgentDeckStudio", "projects", new string('A',32));
            var history = Path.Combine(home, "history");
            var run = new Run { repo = repo, status = "blocked", ended = DateTime.Now.ToString("o") };
            var task = Path.Combine(home, "work", run.id);
            var dev = Path.Combine(task, "dev-1");
            run.steps.Add(new Step { phase = "develop", path = dev });
            run.path = Path.Combine(task, "result");
            run.branch = "codex/deck-" + run.id;
            Git(repo, "init", "-b", "main");
            FileAt(Path.Combine(repo, ".gitignore"), "node_modules/\nbin/\nobj/\n*.ignored\n");
            FileAt(Path.Combine(repo, "pnpm-lock.yaml"), "fixture");
            FileAt(Path.Combine(repo, "app.csproj"), "fixture");
            Git(repo, "add", ".");
            Git(repo, "-c", "user.name=Fixture", "-c", "user.email=test@example.invalid", "commit", "-m", "base");
            run.revision = Git(repo, "rev-parse", "HEAD");
            Git(repo, "worktree", "add", "--detach", dev, "HEAD");
            Git(repo, "worktree", "add", "-b", run.branch, run.path, "HEAD");
            var modules = Path.Combine(run.path, "node_modules");
            FileAt(Path.Combine(modules, ".modules.yaml"), "pnpm");
            FileAt(Path.Combine(modules, ".pnpm", "example"), "cache");
            FileAt(Path.Combine(run.path, "bin", "Release", "app.dll"), "built");
            FileAt(Path.Combine(run.path, "obj", "project.assets.json"), "{}");
            FileAt(Path.Combine(run.path, "keep.ignored"), "notes");
            FileAt(Path.Combine(run.path, "edit.txt"), "important");
            Git(run.path, "add", "edit.txt");
            var packages = Path.Combine(root, "packages");
            FileAt(Path.Combine(packages, "referenced", "1.0.0", ".nupkg.metadata"), "{}");
            FileAt(Path.Combine(repo, "obj", "project.assets.json"),
                "{\"libraries\":{\"Ref\":{\"type\":\"package\",\"path\":\"referenced/1.0.0\"}}}");
            var receipt = new SetupState { projects = new[] { "tests/entry.csproj" }, nuget = packages };
            new EnvironmentTools(receipt, home, null, CancellationToken.None).CapturePackages(repo);
            Check(receipt.packages.Single() == "referenced/1.0.0", "lost private dependency of referenced project");
            var homes = new[] { home };
            var record = Path.Combine(history, run.id + ".json");
            Directory.CreateDirectory(history);
            Check(WorktreeStorage.Scan(homes, repo).Count == 0, "unfinished job offered");
            Recovery.Capture(home, run, home);
            Json.Save(record, run);
            Git(repo, "worktree", "lock", dev);
            var locked = WorktreeStorage.Scan(homes, repo);
            Check(locked.Count == 2 && !locked.Any(i => i.removable), "locked or modified tree not protected");
            Git(repo, "worktree", "unlock", dev);
            var scan = WorktreeStorage.Scan(homes, repo);
            var clean = scan.Single(i => i.removable);
            Check(scan.Single(i => i.name == "result").generated > 0, "outputs not recognized");
            FileAt(Path.Combine(dev, "late.txt"), "changed after preview");
            Check(!WorktreeStorage.Clean(clean, true) && File.Exists(Path.Combine(dev, "late.txt")), "stale preview discarded work");
            File.Delete(Path.Combine(dev, "late.txt"));
            WorktreeStorage.AfterSave(home, run);
            Check(!Directory.Exists(dev) && Directory.Exists(run.path) && !Directory.Exists(modules)
                && !Directory.Exists(Path.Combine(run.path, "bin")) && !Directory.Exists(Path.Combine(run.path, "obj"))
                && File.Exists(Path.Combine(run.path, "keep.ignored")) && Git(run.path, "diff", "--cached", "--name-only") == "edit.txt",
                "cleanup failed to preserve source or skipped generated files");
            Check(WorktreeStorage.Scan(homes, repo).Count == 1, "stale worktree registration");
            Console.WriteLine("PASS cleanup, pending changes, ignored notes, locked worktrees and preview recheck");
            FileAt(Path.Combine(home, "replies", "sample.json"), "reply");
            FileAt(Path.Combine(local, "AgentDeckStudioWeb", "drafts.json"), "[]");
            FileAt(Path.Combine(local, "pnpm", "store", "v10", "files", "fixture"), "package");
            FileAt(Path.Combine(local, "pnpm", "store", "v10", "projects", "obsolete"), "unrelated");
            var env = Path.Combine(home, "env", new string('F', 16));
            Directory.CreateDirectory(env);
            Json.Save(Path.Combine(env, "state.json"), new SetupState { status = "ready", frontend = "." });
            using (var store = Storage.Open(local))
            {
                bool denied = false;
                try { store.Save(repo, repo, true); } catch (InvalidOperationException) { denied = true; }
                Check(denied, "accepted repository as destination");
                store.Save(dest, repo, false);
                Check(store.Root == local && !Directory.Exists(dest), "switched under live jobs");
            }
            using (var store = Storage.Open(local))
            {
                Check(store.Root == dest && !store.Options.automatic, "migration failed " + store.Options.error);
                var moved = home.Replace(local, dest);
                Check(File.ReadAllText(Path.Combine(moved, "replies", "sample.json")) == "reply"
                    && File.Exists(Path.Combine(dest, "AgentDeckStudioWeb", "drafts.json"))
                    && File.Exists(Path.Combine(dest, "pnpm", "store", "v10", "files", "fixture"))
                    && File.Exists(Path.Combine(env.Replace(local, dest), "bin", "pnpm.cmd"))
                    && !Directory.Exists(Path.Combine(dest, "pnpm", "store", "v10", "projects"))
                    && !Directory.Exists(Path.Combine(moved, "work")) && File.Exists(record), "profile or cache loss");
                var saved = Json.Read<Run>(File.ReadAllText(record.Replace(local, dest)));
                Recovery.Preview(moved, saved, "result");
                Check(WorktreeStorage.Scan(store.Homes(moved), repo).Single().path == run.path, "lost original workspace");
                var taken = Path.Combine(root, "nonempty");
                store.Save(taken, repo, true);
                FileAt(Path.Combine(taken, "notes.txt"), "user file");
            }
            using (var store = Storage.Open(local))
                Check(store.Root == dest && store.Options.error != "", "nonempty destination accepted");
            Console.WriteLine("PASS migration, shared cache, history, patch recovery, retained old workspace and rollback");
        }
    }
}
