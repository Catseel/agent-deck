using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace AgentDeck
{
    public sealed class ReplyMessage
    {
        public string id, phase, text, at;
    }

    // One accumulator per invocation. Raw structured results stay on the scheduler side;
    // snapshots are independent copies and never contain prompts, tools or reasoning.
    sealed class ReplyStream
    {
        const int MaxRows = 128, MaxText = 128000, MaxMessage = 96000;
        readonly string thread, turn;
        readonly bool managed;
        readonly Action<ReplyMessage[]> publish;
        readonly List<Row> rows = new List<Row>();
        readonly Stopwatch throttle = new Stopwatch();
        string failure;
        bool dirty;
        public bool Ended { get; private set; }

        sealed class Row
        {
            public string id, phase = "", at = DateTime.Now.ToString("o");
            public bool done, hidden, streamed, anonymous;
            public readonly StringBuilder text = new StringBuilder();
            public bool Candidate { get { return !hidden && (done || streamed) &&
                (phase == "" || phase == "final_answer") && text.Length > 0; } }
        }

        public ReplyStream(string threadId, string turnId, bool structured, Action<ReplyMessage[]> callback)
        {
            Json.Require(!String.IsNullOrEmpty(threadId) && !String.IsNullOrEmpty(turnId), "Codex 未返回有效会话或轮次编号");
            thread = threadId;
            turn = turnId;
            managed = structured;
            publish = callback;
        }

        public bool Matches(Map p)
        {
            var id = p.Str("turnId");
            var nested = p.Child("turn").Str("id");
            return p.Str("threadId") == thread && (id == "" || id == turn) && (nested == "" || nested == turn);
        }

        public void Accept(string method, Map p)
        {
            if (Ended || !Matches(p)) return;
            if (method == "turn/completed")
            {
                var record = p.Child("turn");
                var items = record.Get("items") as IList;
                if (items != null)
                    foreach (var item in items.OfType<Map>()) Item(item, "", true);
                if (record.Str("status") != "completed")
                    failure = record.Str("status") + " · " + record.Child("error").Str("message");
                Ended = true;
                dirty = true;
                Flush();
                return;
            }
            if (method == "item/agentMessage/delta")
                Merge(p.Str("itemId"), p.Str("phase"), p.Str("delta"), true, false);
            else if (method == "item/started" || method == "item/completed")
                Item(p.Child("item"), p.Str("itemId"), method == "item/completed");
            else return;
            if (!throttle.IsRunning || throttle.ElapsedMilliseconds >= 120 || method == "item/completed") Flush();
        }

        void Item(Map item, string fallbackId, bool done)
        {
            if (item.Str("type") != "agentMessage") return;
            var id = item.Str("id");
            Merge(id == "" ? fallbackId : id, item.Str("phase"), item.Str("text"), false, done);
        }

        void Merge(string id, string phase, string text, bool delta, bool done)
        {
            if (id.Length > 256) return;
            var row = id == "" ? null : rows.LastOrDefault(r => r.id == id);
            // Older CLI versions omit item ids on completion. Resolve the in-flight item
            // first, then match replays by text, preserving distinct explicit ids.
            if (row == null && (id == "" || done || delta))
            {
                row = rows.LastOrDefault(r => !r.done && (id == "" || r.anonymous) &&
                    (phase == "" || r.phase == "" || r.phase == phase));
                if (row == null && done && text.Length > 0)
                    row = rows.LastOrDefault(r => (id == "" || r.anonymous) &&
                        (phase == "" || r.phase == "" || r.phase == phase) && r.text.ToString() == text);
                if (row != null && id != "") { row.id = id; row.anonymous = false; }
            }
            if (row == null)
            {
                row = new Row { id = id == "" ? Guid.NewGuid().ToString("N") : id, anonymous = id == "" };
                rows.Add(row);
            }
            if (row.hidden || (row.done && !done)) return;
            if (phase != "") row.phase = phase;
            if (phase != "" && phase != "commentary" && phase != "partial_answer" && phase != "final_answer")
            {
                row.hidden = true;
                row.text.Clear();
            }
            else if (delta)
            {
                row.streamed = true;
                row.text.Append(text);
            }
            else if (text.Length != 0 && (done || row.text.Length == 0))
            {
                row.text.Clear();
                row.text.Append(text);
            }
            row.done |= done;
            dirty = true;
            // Keep raw final JSON intact for parsing. Fail explicitly instead of approving
            // a truncated verdict. A normal transcript has a separate smaller display cap.
            Json.Require(row.text.Length <= 1000000, "单条模型回复超过 100 万字符，无法完整处理");
            while (rows.Count > MaxRows || (rows.Count > 1 && rows.Sum(r => r.text.Length) > 1000000))
                rows.RemoveAt(rows[0] == row ? 1 : 0);
        }

        // Convert known protocol fields only; never show fragments of internal JSON.
        string Visible(Row row)
        {
            string body = row.text.ToString();
            if (!managed) return body;
            var trimmed = body.TrimStart();
            if (row.phase == "commentary" && !trimmed.StartsWith("{") && !trimmed.StartsWith("[") &&
                !trimmed.StartsWith("```")) return body;
            if (!row.done && !Ended) return "";
            try
            {
                var value = Json.Read<Map>(body);
                var report = new List<string>();
                string summary = value.Str("summary");
                if (!String.IsNullOrWhiteSpace(summary)) report.Add(summary.Trim());
                var jobs = value.Get("assignments") as IList;
                if (jobs != null)
                {
                    foreach (var job in jobs.OfType<Map>())
                    {
                        string target = job.Str("id") == "" ? job.Str("role") : job.Str("id");
                        if (target != "" && job.Str("task") != "")
                            report.Add("• " + target + "　" + job.Str("task"));
                    }
                }
                return String.Join("\n\n", report);
            }
            catch (ArgumentException) { return ""; }
            catch (InvalidOperationException) { return ""; }
        }

        public void Flush()
        {
            if (!dirty || publish == null) return;
            var result = new List<ReplyMessage>();
            int remaining = MaxText;
            for (int i = rows.Count - 1; i >= 0 && remaining > 0; --i)
            {
                var r = rows[i];
                if (r.hidden || r.text.Length == 0) continue;
                var body = Visible(r);
                if (String.IsNullOrWhiteSpace(body)) continue;
                int limit = Math.Min(remaining, MaxMessage);
                if (body.Length > limit)
                {
                    int start = body.Length - limit + 1;
                    if (start < body.Length && Char.IsLowSurrogate(body[start])) start++;
                    body = "…" + body.Substring(start);
                }
                var phase = r.phase == "commentary" ? "commentary" :
                    (r.Candidate && Ended && failure == null ? "final_answer" : "partial_answer");
                result.Add(new ReplyMessage { id = r.id, phase = phase, text = body, at = r.at });
                remaining -= body.Length;
            }
            result.Reverse();
            dirty = false;
            throttle.Restart();
            publish(result.ToArray());
        }

        public string Result()
        {
            Json.Require(Ended, "Codex 尚未结束本轮任务");
            Json.Require(failure == null, "Codex 执行失败 · " + failure);
            var answer = rows.LastOrDefault(r => r.Candidate && r.phase == "final_answer") ??
                rows.LastOrDefault(r => r.Candidate);
            Json.Require(answer != null && !String.IsNullOrWhiteSpace(answer.text.ToString()), "Codex 未返回最终消息");
            return answer.text.ToString();
        }
    }
}
