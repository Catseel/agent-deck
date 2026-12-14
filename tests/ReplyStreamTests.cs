using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace AgentDeck
{
    // Run beside codex.exe compiled from FakeCodex.cs in a disposable test folder.
    static class ReplyStreamTests
    {
        static ReplyMessage[] rows;
        static ReplyStream stream;
        static int checks;
        static readonly List<string> snapshots = new List<string>();

        static void Reset(bool structured = false)
        {
            snapshots.Clear();
            rows = new ReplyMessage[0];
            stream = new ReplyStream("t", "one", structured, Save);
        }

        static void Save(ReplyMessage[] latest)
        {
            rows = latest;
            snapshots.Add(Json.Encode(latest));
        }

        static void Check(bool ok, string what)
        {
            if (!ok) throw new Exception("FAIL " + what);
            ++checks;
        }

        static void Send(string method, object data)
        {
            stream.Accept(method, Json.Read<Map>(Json.Encode(data)));
            stream.Flush();
        }

        static object Assistant(string id, string phase, string text)
        {
            return new { type = "agentMessage", id, phase, text };
        }

        static void Start(string id, string phase)
        {
            Send("item/started", new { threadId = "t", item = Assistant(id, phase, "") });
        }

        static void Complete(object item)
        {
            Send("item/completed", new { threadId = "t", turnId = "one", item });
        }

        static void Delta(string id, string delta)
        {
            Send("item/agentMessage/delta", new { threadId = "t", turnId = "one", itemId = id, delta });
        }

        static void End(params object[] items)
        {
            Send("turn/completed", new { threadId = "t", turn = new { status = "completed", id = "one", items } });
        }

        static void NoAnswer()
        {
            try { stream.Result(); }
            catch (InvalidOperationException) { ++checks; return; }
            throw new Exception("Non-final text was treated as a final response");
        }

        static void Replays()
        {
            Reset();
            Start("a", "commentary");
            Delta("a", "正在");
            Check(rows.Single().phase == "commentary" && rows[0].text == "正在", "live progress");
            string timestamp = rows[0].at;
            rows[0].text = "mutated";
            Delta("a", "分析");
            Check(rows[0].text == "正在分析" && rows[0].at == timestamp, "snapshots do not alias live state");
            var progress = Assistant("a", "commentary", "已分析");
            Complete(progress);
            Complete(progress);
            Delta("a", "late");
            Delta("b", "答案");
            Check(rows.Length == 2 && rows[0].text == "已分析" && rows[1].phase == "partial_answer", "partial and late delta");
            Complete(Assistant("b", "final_answer", "答案 1"));
            End(progress, Assistant("b", "final_answer", "答案 2"));
            Check(rows.Length == 2 && rows[1].phase == "final_answer" && stream.Result() == "答案 2", "authoritative turn revision");
            Reset();
            Delta("a", "一");
            Complete(Assistant(null, null, "一样"));
            Complete(Assistant(null, null, "一样"));
            Complete(Assistant("b", null, "一样"));
            End(Assistant(null, null, "一样"));
            Check(rows.Length == 2 && rows[0].id == "a" && rows[1].id == "b", "anonymous replay and distinct ids");
            Reset();
            Delta("f", "上");
            Delta("f", "下");
            End();
            Check(stream.Result() == "上下" && rows.Single().phase == "final_answer", "delta-only CLI");
            Reset();
            End(Assistant("x", "final_answer", "真正答复"), Assistant("c", "commentary", "最后进度"));
            Check(stream.Result() == "真正答复", "progress received after text");
            Reset();
            Start(null, "commentary");
            Delta("late", "编号迟到");
            Complete(Assistant("late", null, "编号迟到"));
            End();
            Check(rows.Single().phase == "commentary", "late id does not lose phase");
            NoAnswer();
        }

        static void Privacy()
        {
            Reset();
            Send("item/completed", new { threadId = "other", item = Assistant("x", "final_answer", "private") });
            Send("item/completed", new { threadId = "t", turnId = "other", item = Assistant("x", "final_answer", "private") });
            Send("turn/completed", new { threadId = "t", turn = new { status = "completed", id = "other" } });
            Check(!stream.Ended, "foreign turn cannot finish the task");
            foreach (var type in new[] {"userMessage","reasoning","commandExecution","mcpToolCall","fileChange"})
                Complete(new { type, id = type, text = "private" });
            Start("h", "analysis");
            Delta("h", "private");
            Complete(Assistant("h", null, "private"));
            Complete(Assistant("p", "commentary", "公开进度"));
            End(Assistant("i", "partial_answer", "尚未完成"));
            Check(rows.Length == 2 && !snapshots.Any(x => x.Contains("private")), "only public messages");
            NoAnswer();
            Reset();
            Start("n", "commentary");
            Delta("n", "只有进度");
            End();
            NoAnswer();
            Reset();
            Delta("f", "已中止");
            Send("turn/completed", new { threadId = "t", turn = new { status = "interrupted", id = "one" } });
            Check(rows.Single().phase == "partial_answer", "interrupted stream");
            NoAnswer();
        }

        static void Reports()
        {
            Reset(true);
            string raw = Json.Encode(new { summary = "检查通过", secret = "private", assignments = new[] {
                new { id = "web", task = "前端页面" }, new { id = "api", task = "后端接口" } } });
            Start("n", "commentary");
            Delta("n", "正在分析");
            Complete(Assistant("n", "commentary", "分析完成"));
            Delta("f", raw.Substring(0, raw.Length / 2));
            Check(rows.Length == 1 && rows[0].phase == "commentary", "no partial JSON");
            End(Assistant("f", "final_answer", raw));
            Check(rows.Last().text.Contains("检查通过") && rows.Last().text.Contains("前端页面") && rows.Last().text.Contains("后端接口"), "structured report");
            Check(!snapshots.Any(x => x.Contains("private") || x.Contains("assignments")) && stream.Result() == raw, "private protocol remains internal");
            Reset();
            for (int i = 0; i < 150; ++i) Complete(Assistant("p"+i, "commentary", "进度 " + i));
            Check(rows.Length == 128, "row bound");
            string body = new string('X', 130000) + "尾部";
            End(Assistant("f", "final_answer", body));
            Check(rows.Sum(r => r.text.Length) <= 128000 && rows.Last().text.Length <= 96000 &&
                rows.Last().text.EndsWith("尾部") && stream.Result() == body, "snapshot caps do not truncate raw final text");
        }

        static void Buffers()
        {
            Reset();
            Complete(Assistant("a", "commentary", new string('甲', 64000)));
            var first = rows.Single();
            Delta("b", "结论");
            Check(first != rows[0] && Object.ReferenceEquals(first.text, rows[0].text),
                "completed content shared across independent snapshots");
            End();
            Check(Object.ReferenceEquals(rows.Last().text, stream.Result()), "reuse sealed delta-only answer");

            Reset();
            string tail = new string('乙', 95998);
            string full = "123" + Char.ConvertFromUtf32(0x1f600) + tail;
            Delta("a", full);
            Check(rows.Single().text == "…" + tail, "live tail does not split surrogate pairs");
            End();
            Check(rows.Single().text == "…" + tail && stream.Result() == full, "sealed tail preserves raw answer");

            Reset(true);
            Start("a", "commentary");
            Delta("a", "\n  ");
            Delta("a", " {\"secret\":\"" + new string('x', 100000) + "\"}");
            Check(rows.Length == 0 && !snapshots.Any(x => x.Contains("secret")), "check protocol prefix before clipping");
            End();
            NoAnswer();

            Reset(true);
            string verdict = Json.Encode(new { pass = false, summary = new string('否', 100000) + "拒绝" });
            Delta("a", verdict);
            Check(rows.Length == 0, "structured verdict stays private during streaming");
            End();
            Check(rows.Single().text.Length == 96000 && rows.Single().text.EndsWith("拒绝") && stream.Result() == verdict,
                "bounded report leaves raw verdict intact");

            Reset();
            Complete(Assistant("old", "commentary", "earlier"));
            stream.Accept("item/agentMessage/delta", new Map { {"threadId","t"}, {"itemId","a"}, {"delta",new string('x',1000000)} });
            stream.Flush();
            Check(rows.Single().id == "a" && rows[0].text.Length == 96000, "aggregate raw cap evicts older rows");
            bool rejected = false;
            try { Delta("a", "x"); }
            catch (InvalidOperationException e) { rejected = e.Message.Contains("100 万"); }
            Check(rejected, "oversized delta rejected before appending");
        }

        static void Storage()
        {
            string home = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "archive-" + Guid.NewGuid().ToString("N"));
            var store = new ReplyStore(home);
            var run = new Run();
            var step = new Step { status = "done", result = "摘要", replyVersion = 2 };
            run.steps.Add(step);
            Reset();
            Complete(Assistant("a", "commentary", "核对中"));
            End(Assistant("b", "final_answer", new string('文', 90000) + "结束"));
            step.replies = rows;
            string file = Path.Combine(home, "replies", run.id + "-0.json");
            // Block the temporary file, forcing Save to fail after creating the directory.
            Directory.CreateDirectory(file + ".new");
            try
            {
                bool failed = false;
                try { store.Archive(run, step); }
                catch (IOException) { failed = true; }
                catch (UnauthorizedAccessException) { failed = true; }
                var expected = Json.Encode(new { messages = rows, notice = "" });
                Check(failed && step.replies == rows && Json.Encode(store.Read(run, 0)) == expected,
                    "failed archive retains live snapshot");
                Directory.Delete(file + ".new");
                store.Archive(run, step);
                Check(File.Exists(file) && step.replies == null && step.replyVersion == 2, "release only after save");
                Check(Json.Encode(store.Read(run, 0)) == expected && step.replies == null, "read without repopulating history");
                var previous = Json.Read<Run>(Json.Encode(run));
                Check(Json.Encode(new ReplyStore(home).Read(previous, 0)) == expected, "read full body after restart");
                File.WriteAllText(file, "{");
                string fallback = Json.Encode(store.Read(previous, 0));
                Check(fallback.Contains("不可用") && fallback.Contains("摘要"), "damaged archive falls back to report");
                File.Delete(file);
                Check(Json.Encode(store.Read(previous, 0)).Contains("摘要"), "legacy history with report only");
            }
            finally { Directory.Delete(home, true); }
        }

        static void Protocol()
        {
            var home = AppDomain.CurrentDomain.BaseDirectory;
            string fixture = Path.Combine(home, "codex.exe");
            Check(File.Exists(fixture), "missing local fake app server");
            Environment.SetEnvironmentVariable("PATH", home + ";" + Environment.GetEnvironmentVariable("PATH"));
            Check(Path.GetFullPath(Processes.Find("codex.exe")) == fixture, "fake app server not first on PATH");
            var a = Team.Default().agents.First();
            foreach (string mode in new[] {"TEST_TURN_ITEMS_ONLY", "TEST_DELTA_ONLY", "TEST_COMMENTARY_ONLY", "TEST_REPLAY"})
            {
                Reset();
                long usage = 0;
                string result = null;
                try
                {
                    result = Codex.Execute(home, a, null, mode, new { type = "object" }, 1,
                        s => {}, t => usage = Convert.ToInt64(t.Get("totalTokens")), m => {},
                        CancellationToken.None, null, true, Save);
                }
                catch (InvalidOperationException e)
                {
                    if (mode != "TEST_COMMENTARY_ONLY" || !e.Message.Contains("最终消息")) throw;
                }
                Check(usage == 50 && !snapshots.Any(x => x.Contains("wrong turn")), "meter and turn binding " + mode);
                Check(rows.First().phase == "commentary" && rows.First().text.Contains("进度"), "early progress " + mode);
                if (mode == "TEST_COMMENTARY_ONLY")
                    Check(result == null && rows.Length == 1, "commentary cannot pass review");
                else Check(rows.Length == 2 && rows.Last().text == "fixture passed" && Json.Read<Map>(result).Str("summary") == "fixture passed",
                    "CLI reply " + mode);
            }
        }

        public static int Main()
        {
            try
            {
                Replays();
                Privacy();
                Reports();
                Buffers();
                Storage();
                Protocol();
                Console.WriteLine("ReplyStream: " + checks + " checks passed");
                return 0;
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
        }
    }
}
