using System;
using System.Linq;
using System.Text.RegularExpressions;

namespace AgentDeck
{
    // Shared by the scheduler, the initial send and any transport-only retry.
    // Neither a rejected verdict alone nor a human-readable summary grants permission.
    internal static class PublishPolicy
    {
        internal static bool HasOpen(Run run)
        {
            return run.findings.Any(f => f.status != "resolved");
        }

        internal static bool PendingComment(Run run)
        {
            return run.publishedWithIssues && !String.IsNullOrEmpty(run.pullRequest) && String.IsNullOrEmpty(run.commentUrl);
        }

        static bool Completed(Step step)
        {
            return (step.status == "done" || step.status == "blocked") &&
                !String.IsNullOrWhiteSpace(step.result) && !String.IsNullOrEmpty(step.ended);
        }

        internal static bool CanSend(Run run)
        {
            if (!run.autoPublish || run.round < 0 || run.findings == null) return false;
            var round = run.round;
            if (run.reusedReviewRound != 0)
            {
                // Only a completed, unchanged automatic repair can reuse the preceding review.
                var repair = run.steps.Where(s => s.round == round).ToArray();
                if (round < 2 || run.reusedReviewRound != round - 1 || !HasOpen(run) || repair.Length == 0 ||
                    repair.Any(s => s.phase != "develop" || s.status != "done" || !s.integrated || s.baseTree != run.checkedTree))
                    return false;
                round = run.reusedReviewRound;
            }
            var steps = run.steps.Where(s => s.round == round).ToArray();
            var review = steps.Where(s => s.phase == "review").ToArray();
            var finish = steps.Where(s => s.phase == "finish").ToArray();
            if (review.Length != 1 || finish.Length != 1 || steps.Any(s => s.status != "done" && s.status != "blocked"))
                return false;
            if (run.round > 0 && (String.IsNullOrEmpty(run.checkedTree) || run.checkedTree != run.reviewedTree))
                return false;
            var open = run.findings.Where(f => f.status != "resolved").ToArray();
            if (open.Length == 0)
                return steps.All(s => s.status == "done") && run.failedTests == 0 &&
                    (run.round == 0 || run.checkStatus == "passed" || run.checkStatus == "skipped");

            if (!run.allowNonBlocking || !run.reviewerAllowsIssues || !run.managerAllowsIssues ||
                run.round == 0 || !Completed(review[0]) || !Completed(finish[0]) ||
                !Regex.IsMatch(run.checkedTree, @"\A[0-9a-f]{40}\z") ||
                steps.Any(s => s.status == "blocked" && s.phase != "verify" && s.phase != "review" && s.phase != "finish"))
                return false;
            var verify = steps.Where(s => s.phase == "verify").ToArray();
            if (verify.Length != 1 || !Completed(verify[0])) return false;
            if (open.Any(f => f.status != "open" || f.verifiedRound != round ||
                (f.priority != "P2" && f.priority != "P3") ||
                (f.kind != "regression" && f.kind != "missing" && f.kind != "existing") ||
                String.IsNullOrWhiteSpace(f.title) || String.IsNullOrWhiteSpace(f.proof) ||
                !Regex.IsMatch(f.id ?? "", @"\A[A-Za-z0-9_-]{1,48}\z") || f.failedTests < 0)
                || open.Select(f => f.id).Distinct(StringComparer.OrdinalIgnoreCase).Count() != open.Length)
                return false;
            // Only validated, completed suites contribute to failedTests. Infrastructure,
            // missing evidence and unknown failures cannot be waived by a model.
            if (open.Sum(f => (long)f.failedTests) != run.failedTests) return false;
            if (run.checkStatus == "failed")
                return run.failedTests > 0 && verify[0].status == "blocked";
            return (run.checkStatus == "passed" || run.checkStatus == "skipped") &&
                run.failedTests == 0 && verify[0].status == "done";
        }
    }
}
