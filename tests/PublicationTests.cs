using System;
using System.IO;
using System.Linq;
using System.Threading;

namespace AgentDeck
{
    static class PublicationTests
    {
        static void Check(bool result, string message)
        {
            if (!result) throw new Exception(message);
        }
        static void MustStop(Action action)
        {
            try { action(); }
            catch (InvalidOperationException) { return; }
            throw new Exception("Expected publication to stop");
        }

        public static void Main()
        {
            var bin = AppDomain.CurrentDomain.BaseDirectory;
            Environment.SetEnvironmentVariable("PATH", bin + ";" + Environment.GetEnvironmentVariable("PATH"));
            var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "deck-ship-" + Guid.NewGuid().ToString("N"))).FullName;
            var path = Directory.CreateDirectory(Path.Combine(root, "repo")).FullName;
            var remote = Path.Combine(root, "remote.git");
            var token = CancellationToken.None;
            var gate = new object();
            Func<string[],string> git = args => Processes.Git(path, token, args);
            git(new[]{"init","-q","-b","main"});
            git(new[]{"config","user.email","test@example.invalid"});
            git(new[]{"config","user.name","Test"});
            git(new[]{"commit","-q","--allow-empty","-m","base"});
            var run = new Run { path = path, revision = git(new[]{"rev-parse","HEAD"}) };

            var old = Directory.CreateDirectory(Path.Combine(root, "AgentDeckDesktop")).FullName;
            Json.Save(Path.Combine(old, "project.json"), new { repo = path });
            var prior = new ProjectEnvironment(old, path, gate, root);
            prior.Begin(false);
            prior.Initialize(Team.Default(), new LocalProviders(old), token);
            Check(prior.State.status == "ready", prior.State.detail);
            var borrowed = new ProjectEnvironment(Path.Combine(root,"other"), path, gate, root);
            Check(borrowed.State.status == "ready" && borrowed.State.tokens == 0 && !borrowed.State.attempted,
                "Did not borrow a compatible project plan without charging");
            Check(borrowed.Attach(path, run.revision, token, true) != null, "Reuse failed");
            File.WriteAllText(Path.Combine(path,"global.json"),"{}");
            git(new[]{"add","global.json"});
            git(new[]{"commit","-q","-m","new SDK policy"});
            Check(new ProjectEnvironment(Path.Combine(root,"other2"),path,gate,root).State.status == "idle", "Stale plan reused");
            Console.WriteLine("PASS same-project cache, manifest invalidation and no duplicated usage");

            git(new[]{"init","-q","--bare",remote});
            git(new[]{"remote","add","origin",remote});
            run.revision = git(new[]{"rev-parse","HEAD"});
            run.branch = "codex/deck-" + run.id;
            git(new[]{"switch","-c",run.branch});
            File.WriteAllText(Path.Combine(path,"test.txt"),"expected");
            git(new[]{"add","test.txt"});
            run.reviewedTree = git(new[]{"write-tree"});
            var review = new Step { phase = "review", status = "blocked" };
            run.steps.Add(review);
            run.steps.Add(new Step { phase = "finish", status = "done" });
            const string url = "https://github.com/fixture/testing/pull/7";
            const string github = "https://github.com/fixture/testing.git";
            int created = 0, sent = 0;
            bool failCreate = true, mismatch = false;
            Func<string[],string> gh = args => {
                var row = new { url, headRefName = run.branch, baseRefName = "main", headRefOid = run.commit,
                    state = "OPEN", isDraft = false, isCrossRepository = false };
                Check(args.Contains("fixture/testing") && !args.Contains("--draft"), "Wrong PR target");
                if (args[1] == "list") return created == 0 ? "[]" : Json.Encode(new[]{row});
                if (args[1] == "create")
                {
                    if (failCreate) throw new InvalidOperationException("simulated API outage");
                    Check(args.Contains("main") && args.Contains(run.branch), "Invalid PR base or head");
                    ++created;
                    return url;
                }
                Check(args[1] == "view", "Unexpected GitHub operation");
                return Json.Encode(row);
            };
            Func<string[],string> transport = args => {
                if (args[0] == "remote" && args.Contains("get-url"))
                    return mismatch && args.Contains("--push") ? "git@github.com:fixture/other.git" : github;
                if (args[0] == "push") ++sent;
                return git(args);
            };
            var pub = new Publication(run,gate,token,gh,transport);
            Action publish = () => pub.Send(() => {});
            MustStop(publish);
            review.status = "done";
            mismatch = true;
            MustStop(publish);
            mismatch = false;
            File.WriteAllText(Path.Combine(path,"test.txt"),"changed after approval");
            git(new[]{"add","test.txt"});
            MustStop(publish);
            Check(run.commit == "" && sent == 0, "Pushed unreviewed content");
            File.WriteAllText(Path.Combine(path,"test.txt"),"expected");
            git(new[]{"add","test.txt"});
            MustStop(publish);
            Check(sent == 1 && created == 0 && run.commit != "", "Missing recoverable commit");
            failCreate = false;
            publish();
            publish();
            Check(created == 1 && run.pullRequest == url && run.commit == git(new[]{"rev-parse","HEAD"}) &&
                git(new[]{"rev-parse","HEAD^"}) == run.revision &&
                git(new[]{"--git-dir",remote,"rev-parse",run.branch}) == run.commit, "Duplicate commit or PR");
            Check(Publication.Repository("git@github.com:user/repo.git") == "user/repo"
                && Publication.Repository("https://github.com/x/x.git\nhttps://github.com/y/y.git") == "", "Unexpected remote accepted");
            Console.WriteLine("PASS blocked review, wrong remote, changed index, local bare push, failed PR creation, ready PR readback and retry");
        }
    }
}
