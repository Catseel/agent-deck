using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace AgentDeck
{
    // Large public messages stay out of the polling state, team exports and token receipts.
    sealed class ReplyStore
    {
        readonly string directory;
        public ReplyStore(string home) { directory = Path.Combine(home, "replies"); }

        string FileName(Run run, int index)
        {
            Json.Require(Regex.IsMatch(run.id ?? "", @"\A[A-Za-z0-9_-]{1,80}\z") &&
                index >= 0 && index < run.steps.Count, "无效的任务阶段");
            return Path.Combine(directory, run.id + "-" + index + ".json");
        }

        public void Archive(Run run, Step step)
        {
            var rows = step.replies;
            if (rows == null || rows.Length == 0) return;
            Directory.CreateDirectory(directory);
            Json.Save(FileName(run, run.steps.IndexOf(step)), rows);
            // The scheduler holds the same lock as Read. Only release the final snapshot
            // after the file is in place, so a failed save still leaves a readable reply.
            step.replies = null;
        }

        public object Read(Run run, int index)
        {
            string file = FileName(run, index);
            var step = run.steps[index];
            var rows = step.replies;
            string notice = "";
            if (rows == null && File.Exists(file))
            {
                try { rows = Json.Read<ReplyMessage[]>(File.ReadAllText(file)); }
                catch (Exception) { notice = "本机保存的对话不可用。"; }
            }
            if (rows == null) rows = new ReplyMessage[0];
            bool live = step.status == "running" || step.status == "queued";
            if (!live && !rows.Any(m => m.phase == "final_answer") && !String.IsNullOrWhiteSpace(step.result))
            {
                rows = rows.Concat(new[] { new ReplyMessage {
                    id = "report", phase = "final_answer", text = step.result, at = step.ended ?? run.ended
                }}).ToArray();
                notice += step.attempted || step.model != "本地校验" ? "显示任务记录里保存的阶段报告。" : "此步骤仅执行本地校验。";
            }
            if (!live && rows.Length == 0) notice += "没有保存可用的回复正文。";
            return new { messages = rows, notice };
        }
    }
}
