using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace AgentDeck
{
    // One short-lived read-only client per explicit request. No thread/start, resume or turn/start.
    sealed partial class Codex
    {
        internal static Codex OpenHistory(CancellationToken stop)
        {
            var client = new Codex(Processes.Find("codex.exe"), AppDomain.CurrentDomain.BaseDirectory, stop);
            try { client.Initialize(); return client; }
            catch { client.Dispose(); throw; }
        }

        // Older servers report an unknown RPC as -32600, which also covers invalid
        // requests. Match the method itself, never an arbitrary parameter or denial.
        static bool CanReadLegacyPage(Map error, string thread)
        {
            int code = Convert.ToInt32(error.Get("code"));
            if (code == -32601) return true;
            if (code != -32600) return false;
            string message = error.Str("message").Trim();
            const StringComparison ignoreCase = StringComparison.OrdinalIgnoreCase;
            const string prefix = "Invalid request: ";
            if (message.StartsWith(prefix, ignoreCase)) message = message.Substring(prefix.Length);
            const string variant = "unknown variant `thread/turns/list`";
            return message.Equals(variant, ignoreCase) || message.StartsWith(variant + ", expected ", ignoreCase)
                || message.Equals("method not found", ignoreCase)
                || message.Equals("method not found: thread/turns/list", ignoreCase)
                || message.Equals("thread not loaded: " + thread, ignoreCase);
        }

        internal Map HistoryCall(string method, object args, string firstPageThread = null)
        {
            int id = ++requestId;
            Send(new { id, method, @params = args });
            while (true)
            {
                var msg = Next();
                if (msg.Str("method") == "account/updated") throw new InvalidOperationException();
                if (!msg.ContainsKey("id")) continue;
                if (Convert.ToInt32(msg["id"]) != id) throw new InvalidDataException();
                if (msg.Child("error") != null)
                {
                    if (method == "thread/turns/list" && firstPageThread != null &&
                        CanReadLegacyPage(msg.Child("error"), firstPageThread)) return null;
                    throw new InvalidOperationException();
                }
                if (msg.Child("result") == null) throw new InvalidDataException();
                return msg.Child("result");
            }
        }
    }

    sealed class ProjectConversations
    {
        readonly bool lowMemory;
        readonly int pageSize;

        public ProjectConversations(bool lowMemory = false)
        {
            this.lowMemory = lowMemory;
            pageSize = lowMemory ? 4 : 12;
        }

        static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
        static readonly string[] Kinds = { "cli", "vscode", "exec", "appServer", "subAgent",
            "subAgentThreadSpawn", "subAgentOther", "subAgentReview" };

        sealed class ThreadRef
        {
            public string thread, cwd, source;
        }
        sealed class Position
        {
            public string owner, cursor, before;
        }

        readonly object gate = new object();
        Dictionary<string, ThreadRef> threads = new Dictionary<string, ThreadRef>();
        readonly Dictionary<string, Position> pages = new Dictionary<string, Position>();
        string account, root;

        static string Handle() { return Guid.NewGuid().ToString("N"); }

        static string Identity(Codex rpc)
        {
            var user = rpc.HistoryCall("account/read", new { refreshToken = false }).Child("account");
            if (user == null || user.Str("type") == "") throw new InvalidOperationException();
            using (var sha = SHA256.Create())
                return Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(Json.Encode(user))));
        }

        // Accept only the selected directory or genuine, still-registered trees of that Git repository.
        static string PathKey(string path)
        {
            if (String.IsNullOrWhiteSpace(path)) return "";
            if (path.StartsWith(@"\\?\", StringComparison.Ordinal)) path = path.Substring(4);
            if (path.Length < 3 || path[1] != ':' || (path[2] != '\\' && path[2] != '/')) return "";
            try { return Path.GetFullPath(path).TrimEnd('\\'); }
            catch (Exception) { return ""; }
        }

        static bool PlainDirectory(string path)
        {
            if (!Directory.Exists(path)) return false;
            for (var dir = new DirectoryInfo(path); dir != null; dir = dir.Parent)
                if ((dir.Attributes & FileAttributes.ReparsePoint) != 0) return false;
            return true;
        }

        sealed class Roots
        {
            public readonly HashSet<string> paths = new HashSet<string>(Paths);
            readonly HashSet<string> checkedPaths = new HashSet<string>(Paths);
            readonly CancellationToken stop;
            readonly string project;
            string common;

            public Roots(string path, CancellationToken token)
            {
                stop = token;
                project = path;
                if (!PlainDirectory(project)) throw new InvalidOperationException();
                paths.Add(project);
                checkedPaths.Add(project);
                string dotGit = Path.Combine(project, ".git");
                if (!File.Exists(dotGit) && !Directory.Exists(dotGit)) return;
                try
                {
                    common = Common(project);
                    if (common == "" || !PlainDirectory(common)) return;
                    foreach (var field in Processes.Git(project, stop, "worktree", "list", "--porcelain", "-z").Split('\0'))
                    {
                        if (!field.StartsWith("worktree ", StringComparison.Ordinal)) continue;
                        string dir = PathKey(field.Substring(9));
                        if (dir != "" && Directory.Exists(dir)) paths.Add(dir);
                    }
                }
                catch (Exception) { stop.ThrowIfCancellationRequested(); }
            }

            string Common(string dir)
            {
                return PathKey(Processes.Git(dir, stop, "rev-parse", "--path-format=absolute", "--git-common-dir"));
            }

            public bool Contains(string dir)
            {
                if (!paths.Contains(dir)) return false;
                if (checkedPaths.Contains(dir)) return true;
                try
                {
                    if (!PlainDirectory(dir) || !Paths.Equals(common, Common(dir))) return false;
                    if (!Paths.Equals(dir, PathKey(Processes.Git(dir, stop, "rev-parse", "--show-toplevel")))) return false;
                    checkedPaths.Add(dir);
                    return true;
                }
                catch (Exception) { stop.ThrowIfCancellationRequested(); return false; }
            }
        }

        static IEnumerable<Map> Rows(Map data, string name)
        {
            var rows = data.Get(name) as System.Collections.IList;
            return rows == null ? Enumerable.Empty<Map>() : rows.OfType<Map>();
        }

        static string Time(object seconds)
        {
            if (!(seconds is long || seconds is int)) return null;
            var value = Convert.ToInt64(seconds);
            if (value < 0 || value > 253402300799L) return null;
            return new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(value).ToString("o");
        }

        static string Source(Map row)
        {
            if (row.Child("source").Get("subAgent") != null || row.Str("parentThreadId") != "" ||
                row.Str("source").StartsWith("subAgent", StringComparison.Ordinal)) return "subAgent";
            return Kinds.Contains(row.Str("source")) ? row.Str("source") : "unknown";
        }

        static Map Threads(Codex rpc, Roots roots, string thread = null, string cursor = null)
        {
            return rpc.HistoryCall("thread/list", new {
                cwd = roots.paths.ToArray(), currentAccountOnly = true, useStateDbOnly = true, sortKey = "updated_at",
                sourceKinds = Kinds, limit = 60, includedThreadIds = thread == null ? null : new[] { thread }, cursor
            });
        }

        static object WithClient(string project, CancellationToken stop, Func<Codex, Roots, string, object> read)
        {
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(30));
                try
                {
                    var roots = new Roots(ProjectDirectory.Verify(project, timeout.Token), timeout.Token);
                    using (var rpc = Codex.OpenHistory(timeout.Token))
                    {
                        string identity = Identity(rpc);
                        var result = read(rpc, roots, identity);
                        if (identity != Identity(rpc)) throw new InvalidOperationException();
                        timeout.Token.ThrowIfCancellationRequested();
                        return result;
                    }
                }
                catch (Exception)
                {
                    stop.ThrowIfCancellationRequested();
                    throw new InvalidOperationException(timeout.IsCancellationRequested ? "读取项目会话超时，请稍后重试。" :
                        "无法读取项目会话，请确认本机 Codex 登录、项目目录和会话权限，然后刷新列表。");
                }
            }
        }

        static bool Active(Map thread) { return thread.Child("status").Str("type") == "active"; }

        public object List(string project, CancellationToken stop)
        {
            lock (gate)
            {
                var refs = new Dictionary<string, ThreadRef>();
                string owner = null;
                var result = WithClient(project, stop, (rpc, roots, user) => {
                    owner = user;
                    var seen = new HashSet<string>();
                    var list = new List<object>();
                    foreach (var row in Rows(Threads(rpc, roots), "data").Take(60))
                    {
                        Guid uuid;
                        string thread = row.Str("id"), cwd = PathKey(row.Str("cwd"));
                        if (thread.Length != 36 || !Guid.TryParseExact(thread, "D", out uuid) ||
                            !roots.Contains(cwd) || !seen.Add(thread)) continue;
                        var source = Source(row);
                        string id = Handle(), title = row.Str("name").Trim();
                        if (source == "subAgent" || title == "" || title == row.Str("preview").Trim())
                            title = source == "subAgent" ? "子 Agent 会话" : "Codex 会话";
                        refs.Add(id, new ThreadRef { thread = thread, cwd = cwd, source = source });
                        list.Add(new { id, title = Json.Clip(title, 100), at = Time(row.Get("updatedAt")), source, active = Active(row) });
                    }
                    return new { threads = list };
                });
                threads = refs;
                pages.Clear();
                root = project;
                account = owner;
                return result;
            }
        }

        static Map Authorize(Codex rpc, Roots roots, ThreadRef entry)
        {
            // Never treat a previous list result, local path or caller-supplied ID as authorization.
            if (!roots.Contains(entry.cwd)) throw new InvalidOperationException();
            var seen = new HashSet<string>();
            string cursor = null;
            do
            {
                var page = Threads(rpc, roots, entry.thread, cursor);
                var match = Rows(page, "data").FirstOrDefault(t => t.Str("id") == entry.thread &&
                    Paths.Equals(entry.cwd, PathKey(t.Str("cwd"))) && Source(t) == entry.source);
                if (match != null) return match;
                cursor = page.Str("nextCursor");
            }
            while (cursor != "" && seen.Add(cursor) && seen.Count <= 16);
            throw new InvalidOperationException();
        }

        // Strip injected context only from user text. The assistant's answer is plain text,
        // including literal code or JSON that the user might be asking about.
        static readonly Regex Injected = new Regex(
            @"(?:^# AGENTS\.md instructions[^\n]*\n\s*)?<(INSTRUCTIONS|environment_context|in-app-browser-context|app-context|permissions|turn_aborted|subagent_notification|codex_apps_client_time_context|environment_details|system-reminder|developer_instructions)\b[^>]*>.*?(?:</\1>|\z)\s*",
            RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

        static string UserText(Map item)
        {
            var parts = Rows(item, "content").Where(c => c.Str("type") == "text").Select(c => c.Str("text")).ToArray();
            var text = parts.Length == 1 ? parts[0] : String.Join("\n", parts);
            text = Injected.Replace(text.Trim(), "").Trim();
            if (text.StartsWith("# Files mentioned by the user:", StringComparison.OrdinalIgnoreCase))
            {
                int index = text.IndexOf("## My request:", StringComparison.OrdinalIgnoreCase);
                if (index < 0) return "";
                text = text.Substring(index);
            }
            const string marker = "## My request:";
            if (text.StartsWith(marker, StringComparison.OrdinalIgnoreCase)) text = text.Substring(marker.Length).Trim();
            return text;
        }

        List<object> Messages(IEnumerable<Map> turns, bool hideInput, out bool truncated)
        {
            truncated = false;
            var messages = new List<object>();
            int group = 0;
            foreach (var turn in turns)
            {
                group++;
                // Reserve space for the answer even after a long prompt or many progress
                // updates. Bound both text and DOM rows before serializing the page.
                int[] remaining = lowMemory ? new[] { 4096, 4096, 8192 } : null;
                int[] counts = lowMemory ? new int[3] : null;
                foreach (var item in Rows(turn, "items"))
                {
                    bool user = item.Str("type") == "userMessage";
                    if (user ? hideInput : item.Str("type") != "agentMessage") continue;
                    if (Object.Equals(item.Child("moderation").Get("moderated"), true)) continue;
                    string phase = user ? "" : item.Str("phase");
                    if (phase != "" && phase != "commentary" && phase != "final_answer" && phase != "partial_answer") continue;
                    string text = user ? UserText(item) : item.Str("text");
                    if (String.IsNullOrWhiteSpace(text)) continue;
                    if (lowMemory)
                    {
                        int slot = user ? 0 : (phase == "commentary" || phase == "partial_answer") ? 1 : 2;
                        int left = remaining[slot];
                        if (left == 0 || ++counts[slot] > 32)
                        {
                            truncated = true;
                            continue;
                        }
                        if (text.Length > left)
                        {
                            truncated = true;
                            remaining[slot] = 0;
                            string marker = "…（已截断）";
                            if (left < marker.Length) marker = "…";
                            int end = left - marker.Length;
                            if (end > 0 && Char.IsHighSurrogate(text[end - 1])) end--;
                            text = text.Substring(0, end) + marker;
                        }
                        else remaining[slot] -= text.Length;
                    }
                    messages.Add(new { turn = group, role = user ? "user" : "assistant", phase, text,
                        at = phase == "commentary" ? null : Time(turn.Get(user ? "startedAt" : "completedAt")) });
                }
            }
            return messages;
        }

        public object Read(string project, string id, string cursor, CancellationToken stop)
        {
            lock (gate)
            {
                ThreadRef entry = null;
                Position current = null;
                Json.Require(Paths.Equals(root, project) && threads.TryGetValue(id ?? "", out entry),
                    "会话列表已变化，请刷新后重新选择。");
                Json.Require(String.IsNullOrEmpty(cursor) || (pages.TryGetValue(cursor, out current) && current.owner == id),
                    "会话分页已失效，请重新打开。");
                Position next = null;
                string key = Handle();
                var result = WithClient(project, stop, (rpc, roots, user) => {
                    if (user != account) throw new InvalidOperationException();
                    bool active = Active(Authorize(rpc, roots, entry));
                    var page = current != null && current.before != null ? null :
                        rpc.HistoryCall("thread/turns/list", new { threadId = entry.thread, limit = pageSize, itemsView = "full",
                            sortDirection = "desc", cursor = current == null ? null : current.cursor }, current == null ? entry.thread : null);
                    IEnumerable<Map> rows;
                    if (page != null)
                    {
                        rows = Rows(page, "data").Take(pageSize);
                        if (page.Str("nextCursor") != "")
                            next = new Position { owner = id, cursor = page.Str("nextCursor") };
                    }
                    else
                    {
                        var thread = rpc.HistoryCall("thread/read", new { threadId = entry.thread, includeTurns = true }).Child("thread");
                        if (thread.Str("id") != entry.thread || !Paths.Equals(entry.cwd, PathKey(thread.Str("cwd"))))
                            throw new InvalidOperationException();
                        active = active || Active(thread);
                        var all = Rows(thread, "turns").ToList();
                        int end = current == null ? all.Count : all.FindIndex(t => t.Str("id") == current.before);
                        if (end < 0) throw new InvalidOperationException();
                        int start = Math.Max(0, end - pageSize);
                        rows = all.Skip(start).Take(end - start).Reverse();
                        if (start > 0 && all[start].Str("id") != "")
                            next = new Position { owner = id, before = all[start].Str("id") };
                    }
                    active = active || rows.Any(t => t.Str("status") == "inProgress");
                    bool truncated;
                    var messages = Messages(rows, entry.source == "subAgent", out truncated);
                    return new { active, pageSize, messages, nextCursor = next == null ? null : key,
                        notice = truncated ? "低内存模式下，本页部分内容已截断。请在 Codex 中查看完整会话。" : "" };
                });
                if (next != null)
                {
                    if (pages.Count >= 512) pages.Remove(pages.Keys.First());
                    pages.Add(key, next);
                }
                return result;
            }
        }
    }
}
