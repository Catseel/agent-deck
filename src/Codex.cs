using System;
using System.IO;
using System.Diagnostics;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace AgentDeck
{
    public class Diagnostics
    {
        public string git, codex, error;
        public bool ready, sandbox, checking = true;
        public string[] models = new string[0];
    }

    // One ephemeral thread per phase. Usage totals are cumulative within that thread.
    sealed class Codex : IDisposable
    {
        readonly Process process;
        readonly StreamWriter writer;
        readonly CancellationToken cancel;
        readonly CancellationTokenRegistration registration;
        int requestId;

        Codex(string exe, string cwd, CancellationToken token, ModelRelay relay = null, IDictionary<string,string> variables = null)
        {
            token.ThrowIfCancellationRequested();
            cancel = token;
            process = Processes.StartWith(variables, exe, cwd, relay == null ? new [] { "app-server", "--stdio" } : relay.Arguments());
            process.BeginErrorReadLine();
            registration = token.Register(() => Processes.Kill(process));
            writer = new StreamWriter(process.StandardInput.BaseStream, new UTF8Encoding(false)) { AutoFlush = true };
        }

        void Initialize()
        {
            Request("initialize", new { clientInfo = new { name = "agent_deck", title = "Agent Deck", version = "1.0.0" } });
            Send(new { method = "initialized", @params = new {} });
        }

        void Send(object payload)
        {
            cancel.ThrowIfCancellationRequested();
            writer.WriteLine(Json.Encode(payload));
        }

        Map Next()
        {
            while (true)
            {
                var line = process.StandardOutput.ReadLine();
                cancel.ThrowIfCancellationRequested();
                Json.Require(line != null, "Codex 连接结束，请检查 CLI 版本、登录和本地配置");
                var msg = Json.Read<Map>(line);
                if (msg.ContainsKey("method") && msg.ContainsKey("id"))
                {
                    // Fail closed on approval prompts and unsupported server requests.
                    Send(new { id = msg["id"], error = new { code = -32601, message = "Interactive approval unavailable" } });
                    continue;
                }
                return msg;
            }
        }

        Map Request(string method, object args, Action<Map> events = null)
        {
            int id = ++requestId;
            Send(new { id, method, @params = args });
            while (true)
            {
                var msg = Next();
                if (!msg.ContainsKey("id"))
                {
                    if (events != null) events(msg);
                    continue;
                }
                Json.Require(Convert.ToInt32(msg["id"]) == id, "Codex 响应序号无效");
                Json.Require(!msg.ContainsKey("error"), method + " · " + msg.Child("error").Str("message"));
                return msg.Child("result");
            }
        }

        static void VerifySandbox(Map started, bool write)
        {
            string expected = write ? "workspaceWrite" : "readOnly";
            string actual = started.Child("sandbox").Str("type");
            Json.Require(started.Str("approvalPolicy") == "never" && actual == expected,
                "Codex 沙箱不匹配，要求 " + expected + "，实际 " + actual + "。请先在 Codex 中配置 Windows 沙箱并重新检查。");
        }

        public static Diagnostics Check(string cwd, CancellationToken stop)
        {
            var d = new Diagnostics();
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(30));
                try
                {
                    d.git = Processes.Git(cwd, timeout.Token, "--version");
                    var exe = Processes.Find("codex.exe");
                    d.codex = Path.GetFileName(exe);
                    using (var rpc = new Codex(exe, cwd, timeout.Token))
                    {
                        rpc.Initialize();
                        var account = rpc.Request("account/read", new { refreshToken = false });
                        bool signedIn = account.Get("account") != null || Object.Equals(account.Get("requiresOpenaiAuth"), false);
                        // Verify effective policies without sending a turn or consuming model tokens.
                        foreach (var write in new[] { false, true })
                        {
                            var test = rpc.Request("thread/start", new {
                                cwd, ephemeral = true, approvalPolicy = "never", sandbox = write ? "workspace-write" : "read-only"
                            });
                            VerifySandbox(test, write);
                        }
                        d.sandbox = true;
                        Json.Require(signedIn, "Codex CLI 已连接，账号未登录。请运行 codex login 或为团队配置本地模型。");
                        d.ready = true;
                        var list = rpc.Request("model/list", new { limit = 100 });
                        d.models = ((System.Collections.IEnumerable)list["data"]).Cast<Map>().Select(m => m.Str("model"))
                            .Where(m => m.Length > 0).Distinct().ToArray();
                    }
                }
                catch (Exception ex) { d.error = timeout.IsCancellationRequested ? "环境检查超时" : ex.Message; }
                d.checking = false;
                return d;
            }
        }

        public static string Execute(string cwd, Agent a, ProviderConfig provider, string prompt, object schema, int minutes,
            Action<string> activity, Action<Map> usage, Action<string> model, CancellationToken stop, IDictionary<string,string> variables = null, bool readOnly = false)
        {
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop))
            {
                timeout.CancelAfter(TimeSpan.FromMinutes(minutes));
                try
                {
                    using (var relay = provider == null ? null : new ModelRelay(a, provider, timeout.Token, usage))
                    using (var rpc = new Codex(Processes.Find("codex.exe"), cwd, timeout.Token, relay, variables))
                    {
                        rpc.Initialize();
                        bool write = !readOnly && a.role == "developer";
                        var started = rpc.Request("thread/start", new {
                            cwd, ephemeral = true, approvalPolicy = "never",
                            sandbox = write ? "workspace-write" : "read-only",
                            modelProvider = relay == null ? null : "agentdeck",
                            model = relay != null ? relay.Model : String.IsNullOrEmpty(a.model) ? null : a.model,
                            developerInstructions = "你是本地协作台分配的" + a.name + "。仅在当前工作区完成指定任务，工作区已由调度器创建。"
                                + "禁止自行切换分支、创建工作树、提交、推送、创建 PR、部署或启动其他代理。不要输出凭据。用中文报告事实和限制。\n" + a.rules
                                + (readOnly ? "\n本次为只读分析，禁止更改任何文件，直接答复用户。" : "")
                        });
                        VerifySandbox(started, write);
                        Json.Require(relay == null || started.Str("modelProvider") == "agentdeck",
                            "Codex 未采用指定的模型服务，已停止任务");
                        string threadId = started.Child("thread").Str("id");
                        model(started.Str("model"));
                        string answer = null, failure = null;
                        bool done = false;
                        Action<Map> events = msg => {
                            var p = msg.Child("params");
                            if (p.Str("threadId") != threadId) return;
                            var item = p.Child("item");
                            switch (msg.Str("method"))
                            {
                                case "thread/tokenUsage/updated":
                                    if (relay == null) usage(p.Child("tokenUsage").Child("total"));
                                    break;
                                case "model/rerouted":
                                    model(p.Str("toModel"));
                                    break;
                                case "item/started":
                                    switch (item.Str("type"))
                                    {
                                        case "commandExecution": activity("运行命令"); break;
                                        case "fileChange": activity("修改文件"); break;
                                        case "mcpToolCall": activity("调用工具"); break;
                                        case "reasoning": activity("分析任务"); break;
                                        case "agentMessage": activity("整理结果"); break;
                                    }
                                    break;
                                case "item/completed":
                                    if (item.Str("type") == "agentMessage")
                                    {
                                        if (item.Str("phase") == "commentary") activity(Json.Clip(item.Str("text"), 180));
                                        else if (item.Str("phase") == "" || item.Str("phase") == "final_answer") answer = item.Str("text");
                                    }
                                    break;
                                case "turn/completed":
                                    var turn = p.Child("turn");
                                    if (turn.Str("status") != "completed")
                                        failure = turn.Str("status") + " · " + turn.Child("error").Str("message");
                                    done = true;
                                    break;
                            }
                        };
                        rpc.Request("turn/start", new {
                            threadId, input = new[] { new { type = "text", text = prompt } }, outputSchema = schema
                        }, events);
                        while (!done) events(rpc.Next());
                        if (relay != null && relay.Failure != null) throw new InvalidOperationException(relay.Failure);
                        Json.Require(failure == null, "Codex 执行失败 · " + failure);
                        Json.Require(!String.IsNullOrWhiteSpace(answer), "Codex 未返回最终消息");
                        return answer;
                    }
                }
                catch (Exception)
                {
                    stop.ThrowIfCancellationRequested();
                    if (timeout.IsCancellationRequested) throw new TimeoutException(a.name + " 已超过单轮时限");
                    throw;
                }
            }
        }

        public void Dispose()
        {
            registration.Dispose();
            try { writer.Close(); }
            catch (IOException) {}
            if (!process.WaitForExit(1200)) Processes.Kill(process);
            process.Dispose();
        }
    }
}
