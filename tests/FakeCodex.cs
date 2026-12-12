using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;
using System.Threading;
using Map = System.Collections.Generic.Dictionary<string, object>;

// Deterministic, offline App Server for integration tests. Never packaged in AgentDeck.exe.
class FakeCodex
{
    static JavaScriptSerializer json = new JavaScriptSerializer();
    static void Emit(object obj) { Console.WriteLine(json.Serialize(obj)); }
    static void Reply(int id, object result) { Emit(new { id, result }); }
    static void Event(string method, object args) { Emit(new { method, @params = args }); }
    static string directory = Path.GetFileName(Environment.CurrentDirectory);

    static void Main()
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        Console.InputEncoding = new UTF8Encoding(false);
        string line;
        while ((line = Console.ReadLine()) != null)
        {
            dynamic request = json.DeserializeObject(line);
            if (!request.ContainsKey("id")) continue;
            int id = request["id"];
            dynamic param = request["params"];
            switch ((string)request["method"])
            {
                case "initialize": Reply(id, new {}); break;
                case "account/read": Reply(id, new { account = new { type = "test" } }); break;
                case "model/list": Reply(id, new { data = new[] { new { model = "fixture" } } }); break;
                case "thread/start":
                    bool write = directory == "data" ? param["sandbox"] == "workspace-write" : directory.StartsWith("dev-");
                    if (param["sandbox"] != (write ? "workspace-write" : "read-only") || param["approvalPolicy"] != "never") return;
                    Reply(id, new { thread = new { id = "t" }, model = param.ContainsKey("model") ? param["model"] ?? "fixture" : "fixture",
                        approvalPolicy = "never", sandbox = new { type = write ? "workspaceWrite" : "readOnly" } });
                    break;
                case "turn/start":
                    Reply(id, new { turn = new { id = "one" } });
                    string task = param["input"][0]["text"];
                    Event("item/started", new { threadId = "t", item = new { type = "reasoning" } });
                    foreach (int amount in new [] { 20, 50 })
                        Event("thread/tokenUsage/updated", new { threadId = "t", tokenUsage = new { total =
                            new { totalTokens = amount, inputTokens = amount - 10, outputTokens = 10, cachedInputTokens = 4 } } });
                    if (task.Contains("WAIT")) Thread.Sleep(60000);
                    string result;
                    if (task.Contains("一次性初始化计划"))
                    {
                        result = json.Serialize(new { supported = true, pnpm = false,
                            projects = task.Contains("fake-escape.csproj") ? new[] { "../outside.csproj" } : new string[0],
                            summary = "fixture setup" });
                    }
                    else if (directory.StartsWith("dev-"))
                    {
                        Thread.Sleep(900);
                        File.WriteAllText(task.Contains("CONFLICT") ? "common.txt" : directory + ".txt", directory);
                        result = "offline fixture " + directory;
                    }
                    else if (task.Contains("分派给多名"))
                    {
                        result = json.Serialize(new { assignments = new[] {
                            new { id = task.Contains("INVALID") ? "unknown" : "web", task = "edit first" },
                            new { id = "api", task = "edit second" } } });
                    }
                    else
                    {
                        bool fail = (task.Contains("BLOCK") && task.Contains("只读评估")) ||
                            (task.Contains("REJECT") && task.Contains("只读审核"));
                        result = json.Serialize(new { pass = !fail, summary = fail ? "fixture rejected" : "fixture passed" });
                    }
                    Event("item/completed", new { threadId = "t", item = new { type = "agentMessage", text = result } });
                    Event("turn/completed", new { threadId = "t", turn = new { status = "completed" } });
                    break;
                default: throw new Exception("Unexpected RPC method");
            }
        }
    }
}
