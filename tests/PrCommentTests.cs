using System;
using System.Linq;

namespace AgentDeck
{
    static class PrCommentTests
    {
        const string Repo = "fixture/testing", Url = "https://github.com/fixture/testing/pull/367";
        const string Issues = "repos/fixture/testing/issues/", Comments = Issues + "367/comments";
        const string Comment = Url + "#issuecomment-3456789012";
        static readonly string Sha = new string('b', 40);

        static void Check(bool passed, string message)
        {
            if (!passed) throw new Exception(message);
        }

        static void MustStop(Action action)
        {
            try { action(); }
            catch (InvalidOperationException) { return; }
            throw new Exception("Expected comment publication to stop");
        }

        sealed class GitHub
        {
            internal int lists, posts, reads;
            internal bool loseResponse, listError, duplicate;
            internal string content, link = Comment;
            internal int author = 42;

            internal string Call(string[] args)
            {
                Check(args[0] == "api", "Only issue comment APIs may be used");
                if (args[1] == "user") return "42";
                if (args[1] == Comments + "?per_page=100")
                {
                    ++lists;
                    var query = args.Last();
                    Check(args.Contains("--paginate") && args.Contains("--jq") && query.Contains(".user.id == 42 ")
                        && query.Contains("agent-deck:pending:v1:367:") && query.Contains(Sha), "Incomplete deduplication filter");
                    if (listError) throw new InvalidOperationException("offline");
                    if (duplicate) return "3456789012\n3456789013";
                    return content == null ? "" : "3456789012";
                }
                if (args[1] == Comments)
                {
                    ++posts;
                    Check(args.Contains("POST") && args.Contains("--raw-field"), "Never edit another message");
                    content = args.Single(arg => arg.StartsWith("body=")).Substring(5);
                    if (loseResponse) throw new InvalidOperationException("POST response lost");
                    return "3456789012";
                }
                Check(args[1] == Issues + "comments/3456789012" && args.Length == 2, "Unexpected comment operation");
                ++reads;
                return Json.Encode(new { html_url = link, user = new { id = author }, body = content.Replace("\n", "\r\n") });
            }
        }

        static void Main()
        {
            var gh = new GitHub();
            var run = new Run { targetPr = 367, targetHead = Sha, checkStatus = "failed", failedTests = 2,
                checkSummary = "private diagnostic", task = "private task" };
            run.findings.Add(new Finding { id = "F1", status = "resolved", title = "fixed" });
            Action sync = () => PrComment.Sync(run, Repo, Url, gh.Call);
            Check(PrComment.Sync(run, Repo, Url, args => { throw new Exception("Nothing to publish"); }) == "", "No open items");

            run.findings.Add(new Finding { id = "F11", priority = "P3", status = "open", title = "P3 · 付款冲突未返回 409" });
            var f = new Finding { id = "F7", priority = "P2", status = "open", title = "同步金额有误", proof = "private proof", failedTests = 2 };
            run.findings.Add(f);
            MustStop(() => PrComment.Sync(run, Repo, Url + "/comments", gh.Call));
            MustStop(() => PrComment.Sync(run, Repo, Url + "8", gh.Call));
            MustStop(() => PrComment.Sync(run, "other/repo", Url, gh.Call));
            f.priority = "P1";
            MustStop(sync);
            f.priority = "P2";
            Check(gh.lists == 0 && gh.posts == 0, "Invalid input must not reach GitHub");

            gh.listError = true;
            MustStop(sync);
            gh.listError = false;
            Check(gh.posts == 0, "Listing failure must not create duplicate comments");
            gh.loseResponse = true;
            MustStop(sync);
            gh.loseResponse = false;
            Check(PrComment.Sync(run, Repo, Url, gh.Call) == Comment && gh.posts == 1 && gh.reads == 1, "Unsafe POST retry");
            Check(gh.content.Contains(run.id) && gh.content.Contains("整合验收未通过（2 项测试失败）") &&
                gh.content.Contains("- [ ] **P2** `F7` 同步金额有误（关联 2 项失败测试）") && gh.content.Contains("- [ ] **P3** `F11` 付款冲突未返回 409")
                && !gh.content.Contains("fixed") && !gh.content.Contains("private"), "Unexpected content");
            gh.duplicate = true;
            MustStop(sync);
            gh.duplicate = false;
            gh.link = Url + "9#issuecomment-3456789012";
            MustStop(sync);
            gh.link = Comment;
            gh.author = 7;
            MustStop(sync);
            gh.author = 42;
            gh.content += "manual edit";
            MustStop(sync);
            Check(gh.posts == 1, "Ambiguous or edited comments must not be overwritten");

            run.targetPr = 0;
            run.commit = Sha;
            run.targetHead = "";
            run.checkStatus = "passed";
            run.failedTests = 0;
            run.findings.Clear();
            var hostile = new[] { "Closes #352\n@org", @"G:\private\file", "/home/private", "ghp_private",
                "Token private", "[link](https://private)", "`借助模板`\r\n**文本**" };
            for (int i = 0; i < 160; ++i)
                run.findings.Add(new Finding { id = "X" + i, priority = "P2", status = "open",
                    title = i < hostile.Length ? hostile[i] : new string('测', 500) });
            gh = new GitHub();
            Check(PrComment.Sync(run, Repo, Url, gh.Call) == Comment && gh.posts == 1 && gh.reads == 1, "New PR comment");
            Check(!gh.content.Contains("private") && !gh.content.Contains("@") && !gh.content.Contains("#352") &&
                !gh.content.Contains("**文本**") && gh.content.Contains("整合验收通过") &&
                gh.content.Split('\n').Count(line => line.StartsWith("- [ ]")) == 160 && gh.content.Length < 26000,
                "Unsafe or oversized public text");
            Console.WriteLine("PASS pending PR comments, retry, privacy, pagination, account and readback checks");
        }
    }
}
