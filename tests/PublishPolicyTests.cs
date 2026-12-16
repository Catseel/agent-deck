using System;
using System.Linq;
using System.Threading;

namespace AgentDeck
{
    static class PublishPolicyTests
    {
        static void Check(bool accepted, string message)
        {
            if (!accepted) throw new Exception(message);
        }

        static Run Candidate()
        {
            var tree = new string('a', 40);
            var run = new Run { round = 5, checkStatus = "failed", failedTests = 1, reviewedTree = tree,
                checkedTree = tree, allowNonBlocking = true, reviewerAllowsIssues = true, managerAllowsIssues = true };
            run.branch = "codex/deck-" + run.id;
            foreach (string phase in new[] { "verify", "review", "finish" })
                run.steps.Add(new Step { phase = phase, round = 5, status = "blocked", ended = "now", result = "evidence" });
            run.findings.Add(new Finding { id = "F1", status = "resolved", priority = "P1" });
            run.findings.Add(new Finding { id = "F7", priority = "P2", status = "open", verifiedRound = 5,
                title = "price", proof = "round trip failed", kind = "regression" });
            run.findings.Add(new Finding { id = "F10", priority = "P3", status = "open", verifiedRound = 5,
                title = "permission", proof = "baseline test", kind = "existing", failedTests = 1 });
            return run;
        }

        static void Reject(Action<Run> change)
        {
            var task = Candidate();
            change(task);
            Check(!PublishPolicy.CanSend(task), "Accepted a blocked candidate " + change.Method.Name);
        }

        static void Pending(bool existing)
        {
            var task = Candidate();
            const string repo = "fixture/testing", url = "https://github.com/fixture/testing/pull/42";
            var head = new string('b', 40);
            var tip = new string('c', 40);
            var branch = existing ? "feature" : task.branch;
            task.revision = head;
            if (existing)
            {
                task.targetPr = 42;
                task.targetHead = task.targetTree = head;
                task.targetRepo = repo;
                task.targetBranch = branch;
                task.targetDraft = true;
            }
            int pushes = 0, comments = 0, created = 0;
            string body = "", remote = head, local = head;
            Func<string[],string> gh = a => {
                if (a[0] == "pr")
                {
                    if (a[1] == "list") return "[]";
                    if (a[1] == "create")
                    {
                        ++created;
                        var text = a[Array.IndexOf(a, "--body") + 1];
                        Check(!text.Contains("独立审核通过") && text.Contains("验收未通过"), "False green PR");
                        return url;
                    }
                    return Json.Encode(new { url, headRefOid = remote, headRefName = branch,
                        isDraft = existing, isCrossRepository = false, state = "OPEN", baseRefName = "main" });
                }
                if (a[1] == "user") return "24";
                if (a.Contains("--paginate")) return body == "" ? "" : "900";
                if (a.Contains("POST"))
                {
                    ++comments;
                    body = a.Single(x => x.StartsWith("body=")).Substring(5);
                    throw new InvalidOperationException("lost response");
                }
                return Json.Encode(new { html_url = url + "#issuecomment-900", user = new { id = 24 }, body });
            };
            Func<string[],string> git = a => {
                switch (a[0])
                {
                    case "branch": return task.branch;
                    case "remote": return a.Length == 1 ? "origin" : "https://github.com/" + repo + ".git";
                    case "rev-parse": return a[1] == "HEAD" ? local : a[1] == "HEAD^{tree}" ? task.reviewedTree : head;
                    case "diff": return a.Contains("-z") ? "price.cs" : "";
                    case "merge-base": return head;
                    case "write-tree": return task.reviewedTree;
                    case "commit-tree": return tip;
                    case "commit": case "update-ref": local = tip; return "";
                    case "show": return task.reviewedTree + " " + head;
                    case "ls-remote": return remote + "\trefs/heads/" + branch;
                    case "push": ++pushes; remote = tip; return "";
                    case "ls-files": case "check-ref-format": return "";
                    default: throw new Exception("Unexpected operation " + a[0]);
                }
            };
            var publisher = new Publication(task, new object(), CancellationToken.None, gh, git);
            try { publisher.Send(() => {}); throw new Exception("Expected interrupted comment"); }
            catch (InvalidOperationException ex) { Check(ex.Message == "lost response", ex.Message); }
            Check(PublishPolicy.PendingComment(task) && task.pullRequest == url, "PR confirmation lost");
            remote = head;
            try { publisher.Send(() => {}); throw new Exception("Accepted a moved PR"); }
            catch (InvalidOperationException) {}
            remote = tip;
            publisher.Send(() => { throw new Exception("Duplicated commit"); });
            Check(task.commentUrl == url + "#issuecomment-900" && pushes == 1 && comments == 1 &&
                created == (existing ? 0 : 1) && task.targetDraft == existing, "Duplicate publish or lost draft");
            task.status = "done"; task.ended = "now"; task.repo = "fixture";
            var next = new Run { repo = task.repo };
            Recovery.Configure("", next, task, "none", "continue");
            Check(next.targetHead == tip && next.targetPr == 42 && next.findings.Count == 3, "Cannot resume published task");
        }

        static void Main()
        {
            Check(!Team.Default().allowNonBlocking && PublishPolicy.CanSend(Candidate()), "Invalid defaults or P2/P3 rejected");
            Reject(r => r.allowNonBlocking = false);
            Reject(r => r.autoPublish = false);
            Reject(r => r.reviewerAllowsIssues = false);
            Reject(r => r.managerAllowsIssues = false);
            Reject(r => r.failedTests = 0);
            Reject(r => r.failedTests = 2);
            Reject(r => r.checkStatus = "unavailable");
            Reject(r => r.checkStatus = "changed");
            Reject(r => r.checkedTree = "other");
            Reject(r => r.steps.Last().round--);
            Reject(r => r.steps[0].ended = null);
            Reject(r => r.steps[1].status = "failed");
            Reject(r => r.steps[2].status = "stopped");
            Reject(r => r.findings.Clear());
            Reject(r => r.findings[1].verifiedRound--);
            Reject(r => r.findings[1].kind = "unknown");
            Reject(r => r.findings[1].kind = "environment");
            foreach (string level in new[] { "P0", "P1", "unknown", null, "" })
                Reject(r => { r.findings[2].priority = level; r.steps.ForEach(s => s.status = "done");
                    r.checkStatus = "passed"; r.failedTests = r.findings[2].failedTests = 0; });
            var reuse = Candidate();
            reuse.reusedReviewRound = reuse.round++;
            Check(!PublishPolicy.CanSend(reuse), "Missing automatic repair");
            var repair = new Step { phase = "develop", status = "done", integrated = true, round = 6, baseTree = reuse.checkedTree };
            reuse.steps.Add(repair);
            Check(PublishPolicy.CanSend(reuse), "Identical tree should retain its double review");
            repair.baseTree = "different";
            Check(!PublishPolicy.CanSend(reuse), "Unrelated tree inherited review");
            Pending(false);
            Pending(true);
            Console.WriteLine("PASS P0/P1, classified failures, dual verdicts, comment-only retry, no duplicate push, continue new/existing PR");
        }
    }
}
