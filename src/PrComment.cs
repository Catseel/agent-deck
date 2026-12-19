using System;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace AgentDeck
{
    // A comment belongs to one verified PR, task and commit. A timeout after GitHub
    // accepts a POST must be recoverable without editing the user's other comments.
    internal static class PrComment
    {
        const string Number = @"\A[1-9][0-9]{0,18}\z";

        static bool Sensitive(string value)
        {
            return Regex.IsMatch(value, @"[\\/@#<>:=]|https?|bearer|authorization|password|passwd|secret|cookie|token|api[ _-]?key|密码|密钥|令牌|凭据|gh[pousr]_|github_pat_|sk-|AKIA|ASIA|[a-z0-9_-]{32}",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }

        static string PublicTitle(string title)
        {
            const string hidden = "详情保留在本地审核记录中";
            if (String.IsNullOrWhiteSpace(title)) return hidden;
            // No model-supplied Markdown, control characters, links, or GitHub mentions.
            var text = Regex.Replace(title.Trim(), @"^P[0-3]\s*[-·—：:]\s*", "");
            if (Sensitive(text)) return hidden;
            text = Regex.Replace(text, @"[^\p{L}\p{Nd}_.，。、（）()？！·−-]+", " ").Trim();
            return text.Length == 0 ? hidden : Json.Clip(text, 72);
        }

        static string Body(Run run, string marker, string sha, Finding[] open)
        {
            var status = run.checkStatus == "passed" ? "通过" : run.checkStatus == "failed" ? "未通过" : "未执行";
            var body = new StringBuilder(marker).Append("\n### Agent Producer · 未完成项\n\n提交 `")
                .Append(sha.Substring(0, 12)).Append("` · 整合验收").Append(status)
                .Append(run.checkStatus == "failed" && run.failedTests > 0 ? "（" + run.failedTests + " 项测试失败）" : "")
                .Append("。以下事项尚未解决，请在合并前复核。\n");
            foreach (var f in open)
            {
                Json.Require((f.priority == "P2" || f.priority == "P3") &&
                    Regex.IsMatch(f.id ?? "", @"\A[a-zA-Z0-9_-]{1,48}\z"), "未完成项的编号或优先级无效，未发送评论");
                body.Append("\n- [ ] **").Append(f.priority).Append("** ");
                if (!Sensitive(f.id)) body.Append("`").Append(f.id).Append("` ");
                body.Append(PublicTitle(f.title));
                if (f.failedTests > 0) body.Append("（关联 ").Append(f.failedTests).Append(" 项失败测试）");
            }
            Json.Require(body.Length <= 26000, "未完成项过多，请核对任务报告后再发表评论");
            return body.ToString();
        }

        internal static string Sync(Run run, string repo, string url, Func<string[],string> github)
        {
            var open = run.findings.Where(f => f.status == "open").OrderBy(f => f.priority).ThenBy(f => f.id).ToArray();
            if (open.Length == 0) return "";
            Json.Require(Regex.IsMatch(repo ?? "", @"\A[a-zA-Z0-9-]+/(?!\.{1,2}\z)[a-zA-Z0-9_.-]+\z"), "PR 仓库无效");
            var pr = Regex.Match(url ?? "", @"\Ahttps://github\.com/" + Regex.Escape(repo) + @"/pull/([1-9][0-9]*)\z",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            var number = pr.Groups[1].Value;
            var sha = String.IsNullOrEmpty(run.commit) ? run.targetHead : run.commit;
            Json.Require(pr.Success && (run.targetPr == 0 || number == run.targetPr.ToString(CultureInfo.InvariantCulture))
                && Regex.IsMatch(run.id ?? "", @"\A[0-9]{8}-[0-9]{6}-[a-f0-9]{6}\z")
                && Regex.IsMatch(sha ?? "", @"\A[0-9a-f]{40}\z"), "未确认 PR、任务或提交，未发送评论");

            var marker = "<!-- agent-deck:pending:v1:" + number + ":" + run.id + ":" + sha + " -->";
            var body = Body(run, marker, sha, open);
            var actor = github(new[] { "api", "user", "--jq", ".id" });
            Json.Require(Regex.IsMatch(actor, Number), "无法确认评论账号");
            var issues = "repos/" + repo + "/issues/";
            var comments = issues + number + "/comments";
            // gh follows all pages. Only numeric IDs for our account and exact marker
            // leave its filter. A list failure is not proof that no comment exists.
            var filter = ".[] | select(.user.id == " + actor + " and ((.body // \"\") | startswith(\"" + marker + "\"))) | .id";
            var id = github(new[] { "api", comments + "?per_page=100", "--paginate", "--jq", filter });
            if (id == "")
                id = github(new[] { "api", comments, "--method", "POST", "--raw-field", "body=" + body, "--jq", ".id" });
            Json.Require(Regex.IsMatch(id, Number), "找不到唯一的未完成项评论，请核对原 PR");

            var saved = Json.Read<Map>(github(new[] { "api", issues + "comments/" + id }));
            var link = url + "#issuecomment-" + id;
            Json.Require(String.Equals(saved.Str("html_url"), link, StringComparison.OrdinalIgnoreCase)
                && Convert.ToString(saved.Child("user").Get("id"), CultureInfo.InvariantCulture) == actor
                && saved.Str("body").Replace("\r\n", "\n") == body, "未完成项评论与预期不符，请核对原 PR，已有评论未覆盖");
            return link;
        }
    }
}
