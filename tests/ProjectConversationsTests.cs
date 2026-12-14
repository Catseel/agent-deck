using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace AgentDeck
{
    // The executable copies itself to a private directory as codex.exe. The real CLI
    // and real account are never queried, even if the test server fails to start.
    static class ProjectConversationsTests
    {
        const string First = "01234567-89ab-4cde-8fab-012345678900";
        const string Child = "01234567-89ab-4cde-8fab-012345678901";
        const string Other = "01234567-89ab-4cde-8fab-012345678902";
        const string Hidden = "fixture-hidden";
        static readonly CancellationToken None = CancellationToken.None;
        static string PathOf(string name) { return Path.Combine(Environment.GetEnvironmentVariable("AD_TEST_HOME"), name); }
        static string Mode { get { return Environment.GetEnvironmentVariable("AD_TEST_MODE") ?? ""; }
            set { Environment.SetEnvironmentVariable("AD_TEST_MODE", value); } }
        static object Turn(int i)
        {
            return new { id = "T" + i, startedAt = 1000 + i, completedAt = 1200 + i,
                status = Mode == "busyTurn" && i == 3 ? "inProgress" : "completed", items = new object[] {
                new { type = "userMessage", content = new object[] {
                    new { type = "text", text = "# AGENTS.md instructions\n\n<INSTRUCTIONS>" + Hidden + "</INSTRUCTIONS>\n<environment_context>" + Hidden + "</environment_context>\n问题" + i },
                    new { type = "mention", text = Hidden }, new { type = "localImage", path = Hidden }
                }},
                new { type = "commandExecution", aggregatedOutput = Hidden },
                new { type = "reasoning", text = Hidden },
                new { type = "mcpToolCall", result = Hidden },
                new { type = "agentMessage", text = Hidden, phase = "private" },
                new { type = "agentMessage", text = Hidden, moderation = new { moderated = true } },
                new { type = "agentMessage", text = "进度" + i, phase = "commentary" },
                new { type = "agentMessage", text = "答复" + i, phase = "final_answer", memoryCitation = Hidden }
            }};
        }

        static object LargeTurn(int i)
        {
            var items = new List<object> {
                new { type = "userMessage", content = new[] {
                    new { type = "text", text = "<INSTRUCTIONS>" + Hidden + "</INSTRUCTIONS>\n问题" + i + new string('问', 16000) }
                }},
                new { type = "commandExecution", aggregatedOutput = Hidden }
            };
            for (int n = 0; n < 60; n++)
                items.Add(new { type = "agentMessage", phase = "commentary", text = "进度" + n });
            items.Add(new { type = "agentMessage", phase = "partial_answer", text = new string('中', 12000) });
            // Place a surrogate pair across the compact answer boundary.
            string reply = new string('答', 8192 - "…（已截断）".Length - 1) + "\U0001F680" + new string('文', 20000) + "结尾";
            items.Add(new { type = "agentMessage", phase = "final_answer", text = reply });
            return new { id = "T" + i, status = "completed", items };
        }

        static void Send(object message) { Console.WriteLine(Json.Encode(message)); }

        static int Server()
        {
            Console.InputEncoding = new UTF8Encoding(false);
            Console.OutputEncoding = new UTF8Encoding(false);
            string line;
            int reads = 0;
            while ((line = Console.ReadLine()) != null)
            {
                var req = Json.Read<Map>(line);
                var method = req.Str("method");
                var p = req.Child("params");
                var id = req.Get("id");
                File.AppendAllText(PathOf("rpc.log"), method + "\n");
                object result;
                if (method == "initialize") result = new { };
                else if (method == "initialized") continue;
                else if (method == "account/read")
                    result = new { account = new { type = "chatgpt", email = Mode == "switch" || (Mode == "changed" && ++reads > 1) ? "new" : Hidden } };
                else if (method == "thread/list")
                {
                    if (!Object.Equals(p.Get("currentAccountOnly"), true) || !Object.Equals(p.Get("useStateDbOnly"), true)) return 2;
                    var root = Mode == "foreign" ? PathOf("other") : PathOf("本地项目");
                    var data = new object[] {
                        new { id = First, cwd = root, name = "示例", updatedAt = 123, source = "cli", preview = Hidden,
                            status = new { type = Mode == "busyThread" ? "active" : "notLoaded" } },
                        new { id = Child, cwd = PathOf("worker"), name = Hidden, source = new { subAgent = new {} } },
                        new { id = Other, cwd = PathOf("other"), name = Hidden, source = "cli" },
                        new { id = "../bad", cwd = root, name = Hidden, source = "cli" }
                    };
                    if (Mode == "revoked") data = new object[0];
                    result = new { data };
                }
                else if (method == "thread/turns/list")
                {
                    int size = Mode.StartsWith("limited", StringComparison.Ordinal) ? 4 : 12;
                    if (p.Str("sortDirection") != "desc" || p.Str("itemsView") != "full" || Convert.ToInt32(p.Get("limit")) != size) return 3;
                    if (Mode == "interrupt") Send(new { method = "account/updated", @params = new {} });
                    string message;
                    var invalid = new Dictionary<string, string> {
                        { "unknown", "Invalid request: unknown variant `thread/turns/list`, expected one of `initialize`" },
                        { "missing", "Method not found: thread/turns/list" },
                        { "unloaded", "thread not loaded: " + First },
                        { "wrongId", "thread not loaded: " + Other },
                        { "invalid", "Invalid request: unknown variant `full`, expected one of `summary`" },
                        { "deniedInvalid", "Permission denied: thread/turns/list " + Hidden }
                    };
                    if (invalid.TryGetValue(Mode, out message))
                    {
                        Send(new { id, error = new { code = -32600, message } });
                        continue;
                    }
                    if (Mode == "legacy" || Mode == "limitedLegacy" || Mode == "mismatch" || Mode == "denied")
                    {
                        Send(new { id, error = new { code = Mode == "denied" ? -32000 : -32601, message = Hidden } });
                        continue;
                    }
                    if (p.Str("cursor") == Hidden) result = new { data = new[] { Turn(1) } };
                    else if (Mode == "large" || Mode == "limitedLarge")
                        result = new { data = Enumerable.Range(2, 4).Reverse().Select(LargeTurn).ToArray(), nextCursor = Hidden };
                    else result = new { data = new[] { Turn(3), Turn(2) }, nextCursor = Hidden };
                }
                else if (method == "thread/read")
                    result = new { thread = new { id = First, cwd = Mode == "mismatch" ? PathOf("other") : PathOf("本地项目"),
                        status = new { type = Mode == "unloaded" ? "active" : "idle" },
                        turns = Enumerable.Range(1, 15).Select(Turn).ToArray() } };
                else return 4;
                Send(new { id, result });
            }
            return 0;
        }

        static void Check(bool ok, string what)
        {
            if (!ok) throw new InvalidDataException(what);
        }

        static Map Safe(object value)
        {
            var json = Json.Encode(value);
            Check(!json.Contains(Hidden) && !json.Contains(First) && !json.Contains(Other) && !json.Contains(Child), "Leaked internal data");
            return Json.Read<Map>(json);
        }

        static Map[] Rows(Map obj, string field) { return ((System.Collections.IList)obj.Get(field)).Cast<Map>().ToArray(); }

        static void Reject(Action read)
        {
            try { read(); }
            catch (InvalidOperationException ex) { Check(!ex.Message.Contains(Hidden), "Leaked error"); return; }
            throw new InvalidDataException("Unauthorized read succeeded");
        }

        static void TestCompact(string root, ProjectConversations normal, string normalId)
        {
            Mode = "large";
            var full = Safe(normal.Read(root, normalId, null, None));
            Check(Object.Equals(full.Get("pageSize"), 12) && Object.Equals(full.Get("notice"), "") &&
                Rows(full, "messages").Last().Str("text").EndsWith("结尾"), "Normal mode clipped the original reply");

            Mode = "limitedLarge";
            var compact = new ProjectConversations(lowMemory: true);
            string id = Rows(Safe(compact.List(root, None)), "threads")[0].Str("id");
            Reject(() => compact.Read(root, normalId, null, None));
            var page = Safe(compact.Read(root, id, null, None));
            var messages = Rows(page, "messages");
            Check(Object.Equals(page.Get("pageSize"), 4) && page.Str("notice").Contains("已截断"), "Missing compact page notice");
            Check(messages.Length <= 4 * 34 && messages.Sum(m => m.Str("text").Length) <= 4 * 16384, "Unbounded compact output");
            Check(messages.Count(m => m.Str("role") == "user" && m.Str("text").EndsWith("已截断）")) == 4, "Long user input");
            Check(messages.Count(m => m.Str("phase") == "final_answer" && m.Str("text").EndsWith("答…（已截断）") &&
                !m.Str("text").Any(Char.IsSurrogate)) == 4, "Split surrogate pair or lost final answer");
            var last = Safe(compact.Read(root, id, page.Str("nextCursor"), None));
            Check(Object.Equals(last.Get("notice"), "") && last.Get("nextCursor") == null &&
                Rows(last, "messages").Last().Str("text") == "答复1", "Truncation affected the next page");

            Mode = "limitedLegacy";
            string cursor = "";
            for (int i = 15; i > 0; i -= 4)
            {
                var result = Safe(compact.Read(root, id, cursor, None));
                var expected = Enumerable.Range(0, Math.Min(4, i)).Select(k => "问题" + (i - k));
                var prompts = Rows(result, "messages").Where(m => m.Str("role") == "user").Select(m => m.Str("text"));
                cursor = result.Str("nextCursor");
                Check(prompts.SequenceEqual(expected) && (cursor != "") == (i > 4), "Compact legacy page boundary");
            }
            Console.WriteLine("PASS 4-turn compact pages, bounded text and rows, Unicode, final answers, legacy cursors, full normal history");
        }

        static void Test()
        {
            var baseDir = Path.Combine(Path.GetTempPath(), "deck-history-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(baseDir);
            Environment.SetEnvironmentVariable("AD_TEST_HOME", baseDir);
            Environment.SetEnvironmentVariable("CODEX_HOME", baseDir);
            File.Copy(Assembly.GetExecutingAssembly().Location, PathOf("codex.exe"));
            Environment.SetEnvironmentVariable("PATH", baseDir + ";" + Environment.GetEnvironmentVariable("PATH"));
            Check(Processes.Find("codex.exe") == PathOf("codex.exe"), "Fake Codex CLI not installed");
            string root = PathOf("本地项目"), other = PathOf("other"), worker = PathOf("worker");
            Directory.CreateDirectory(root);
            Directory.CreateDirectory(other);
            Processes.Git(root, None, "init", "-b", "main");
            Processes.Git(root, None, "-c", "user.name=Test", "-c", "user.email=fixture@example.invalid", "commit", "--allow-empty", "-m", "fixture");
            Processes.Git(root, None, "worktree", "add", "--detach", worker, "HEAD");
            var client = new ProjectConversations();
            Mode = "";
            Reject(() => client.Read(root, First, null, None));
            Check(!File.Exists(PathOf("rpc.log")), "Implicit read before first request");
            Mode = "busyThread";
            var refs = Rows(Safe(client.List(root, None)), "threads");
            Check(refs.Length == 2 && refs[0].Str("title") == "示例" && refs[1].Str("source") == "subAgent", "Wrong project list");
            Check(Object.Equals(refs[0].Get("active"), true) && Object.Equals(refs[1].Get("active"), false), "List active flags");
            string id = refs[0].Str("id"), child = refs[1].Str("id");
            Reject(() => client.Read(root, First, null, None));
            Reject(() => client.Read(other, id, null, None));
            var page = Safe(client.Read(root, id, null, None));
            Check(Object.Equals(page.Get("active"), true), "Active thread with completed turns");
            Mode = "busyTurn";
            Check(Object.Equals(Safe(client.Read(root, id, null, None)).Get("active"), true), "Active turn on unloaded thread");
            Mode = "";
            Check(Object.Equals(Safe(client.Read(root, id, null, None)).Get("active"), false), "Stale activity after completion");
            string cursor = page.Str("nextCursor");
            var rows = Rows(page, "messages");
            Check(rows.Length == 6 && rows[0].Str("text") == "问题3" && rows[1].Str("phase") == "commentary" &&
                rows[2].Str("text") == "答复3" && rows[5].Str("text") == "答复2" && cursor != "", "Text filtering or order");
            Reject(() => client.Read(root, id, Hidden, None));
            Reject(() => client.Read(root, child, cursor, None));
            Check(Rows(Safe(client.Read(root, id, cursor, None)), "messages").Single(r => r.Str("role") == "user").Str("text") == "问题1", "Cursor");
            Check(Rows(Safe(client.Read(root, child, "", None)), "messages").All(r => r.Str("role") == "assistant"), "Subagent input leak");
            Console.WriteLine("PASS project scope, current account filter, opaque cursors, chronological groups, public text only");
            foreach (string mode in new[] { "foreign", "switch", "revoked", "interrupt", "changed", "denied", "wrongId", "invalid", "deniedInvalid" })
            {
                Mode = mode;
                Reject(() => client.Read(root, id, null, None));
            }
            Mode = "unknown";
            Reject(() => client.Read(root, id, cursor, None));
            Check(!File.ReadAllText(PathOf("rpc.log")).Contains("thread/read"), "Unsafe fallback");
            foreach (string mode in new[] { "unknown", "missing", "unloaded" })
            {
                Mode = mode;
                var fallback = Safe(client.Read(root, id, "", None));
                Check(Object.Equals(fallback.Get("active"), mode == "unloaded") && Rows(fallback, "messages").Length == 36,
                    "Legacy activity or fallback " + mode);
            }
            Console.WriteLine("PASS active thread, in-progress turn, completion, restricted -32600 fallback");
            Mode = "mismatch";
            Reject(() => client.Read(root, id, null, None));
            Mode = "legacy";
            var old = Safe(client.Read(root, id, "", None));
            var tail = Safe(client.Read(root, id, old.Str("nextCursor"), None));
            Check(Rows(old, "messages").Length == 36 && Rows(tail, "messages").Length == 9 && tail.Get("nextCursor") == null, "Legacy pagination");
            TestCompact(root, client, id);
            Mode = "";
            // A stale worktree registration must not grant access to another project at the same path.
            File.Move(Path.Combine(worker, ".git"), Path.Combine(worker, "fixture-marker"));
            Processes.Git(worker, None, "init", "-b", "main");
            Reject(() => client.Read(root, child, null, None));
            Check(Rows(Safe(client.List(root, None)), "threads").Length == 1, "Stale worktree listed");
            Reject(() => client.Read(root, id, null, None));
            Check(!File.ReadAllLines(PathOf("rpc.log")).Any(s => s.Contains("start") || s.Contains("resume")), "Model invocation");
            Console.WriteLine("PASS account change, revoked access, stale worktree, 12-turn legacy paging, no model requests");
        }

        static int Main(string[] args)
        {
            if (args.Length > 0 && args[0] == "app-server") return Server();
            try { Test(); return 0; }
            catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
        }
    }
}
