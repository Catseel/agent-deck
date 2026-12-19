using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;
using System.Threading;
using Map = System.Collections.Generic.Dictionary<string, object>;

// Deterministic, offline App Server for integration tests. Never packaged in AgentProducer.exe.
class FakeCodex
{
    static JavaScriptSerializer json = new JavaScriptSerializer();
    static void Emit(object obj) { Console.WriteLine(json.Serialize(obj)); }
    static void Reply(int id, object result) { Emit(new { id, result }); }
    static void Event(string method, object args) { Emit(new { method, @params = args }); }
    static string directory = Path.GetFileName(Environment.CurrentDirectory);
    const string WebTask = "检查列表没有数据时的页面提示。";
    const string ApiTask = "检查接口请求失败时的异常响应。";
    const string WebReport = "列表为空时页面缺少提示，建议显示暂无数据。";
    const string ApiReport = "接口请求失败时应保留错误码，并提示用户稍后重试。";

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
                    if (directory == "result" && param.ContainsKey("developerInstructions") &&
                        ((string)param["developerInstructions"]).Contains("SHARED_DEVELOPER")) write = true;
                    if (param["sandbox"] != (write ? "workspace-write" : "read-only") || param["approvalPolicy"] != "never") return;
                    Reply(id, new { thread = new { id = "t" }, model = param.ContainsKey("model") ? param["model"] ?? "fixture" : "fixture",
                        approvalPolicy = "never", sandbox = new { type = write ? "workspaceWrite" : "readOnly" } });
                    break;
                case "turn/start":
                    string task = param["input"][0]["text"];
                    Event("item/started", new { threadId = "t", turnId = "one", item = new { type = "agentMessage", id = "progress", phase = "commentary", text = "" } });
                    Event("item/agentMessage/delta", new { threadId = "t", turnId = "one", itemId = "progress", delta = "进度" });
                    Event("item/completed", new { threadId = "t", turnId = "other", item = new { type = "agentMessage", id = "foreign", phase = "final_answer", text = "wrong turn" } });
                    Reply(id, new { turn = new { id = "one" } });
                    var progress = new { type = "agentMessage", id = "progress", phase = "commentary", text = "进度 · 正在核验任务范围" };
                    Event("item/completed", new { threadId = "t", turnId = "one", item = progress });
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
                    else if (task.StartsWith("用户需求\nPLUGIN_CARD/") && task.Contains("分派给多名"))
                    {
                        result = json.Serialize(new { assignments = new[] { new { id = "web", task = "test card" } } });
                    }
                    else if (directory == "result" && task.StartsWith("用户需求\nPLUGIN_CARD/") && task.Contains("仅完成下列分工"))
                    {
                        string card = task.Split('\n')[1].Substring("PLUGIN_CARD/".Length);
                        if (!new[] { "seed", "left", "right", "join", "interrupted", "retry", "collision", "revert" }.Contains(card)) return;
                        if (card != "seed" && File.ReadAllText("seed.txt") != "base") return;
                        if (card == "join" && (!File.Exists("left.txt") || !File.Exists("right.txt"))) return;
                        if (card == "retry" && File.ReadAllText("interrupted.txt") != "saved") return;
                        if (card == "revert") File.Delete("seed.txt");
                        else if (card == "collision") File.WriteAllText("left.txt", "collision");
                        else File.WriteAllText(card + ".txt", card == "seed" ? "base" : "saved");
                        if (card == "interrupted") return;
                        result = "fixture " + Environment.CurrentDirectory;
                    }
                    else if (task.Contains("SHARED_HANDOFF") && task.Contains("分派给多名"))
                    {
                        // Deliberately reverse the roster and put QA first.
                        result = json.Serialize(new { assignments = new[] {
                            new { id = "qa", task = "verify relay" }, new { id = "api", task = "append relay" },
                            new { id = "web", task = "create relay" } } });
                    }
                    else if (directory == "result" && task.Contains("SHARED_HANDOFF") && task.Contains("仅完成下列分工"))
                    {
                        if (task.Contains("create relay")) File.WriteAllText("relay.txt", "web");
                        else if (task.Contains("append relay"))
                        {
                            if (File.ReadAllText("relay.txt") != "web") return;
                            File.AppendAllText("relay.txt", "+api");
                            if (task.Contains("INTERRUPT_RELAY"))
                            {
                                File.WriteAllText("partial.txt", "partial");
                                return;
                            }
                        }
                        else if (task.Contains("verify relay"))
                        {
                            if (File.ReadAllText("relay.txt") != "web+api") return;
                            File.WriteAllText("checked.txt", "qa");
                        }
                        else if (!task.Contains("qty") || !File.Exists("checked.txt")) return;
                        result = "shared fixture";
                    }
                    else if (directory.StartsWith("dev-"))
                    {
                        Thread.Sleep(900);
                        if (directory == "dev-3" && task.Contains("AUTO_FIX") &&
                            (!File.Exists("dev-1.txt") || !File.Exists("dev-2.txt") || !task.Contains("single-fare")))
                            throw new InvalidOperationException("Missing integrated version or defect");
                        if (task.Contains("FIX_REVIEW"))
                        {
                            if (!File.Exists("dev-1.txt") || !File.Exists("dev-2.txt") || !task.Contains("fixture rejected"))
                                throw new InvalidOperationException("Missing code or feedback");
                            File.WriteAllText(directory + ".revised.txt", "updated");
                        }
                        else if (directory != "dev-3" || !task.Contains("UNCHANGED")) File.WriteAllText(task.Contains("CONFLICT") ? "common.txt" : directory + ".txt", directory);
                        if (task.Contains("PARTIAL_FAIL")) return;
                        result = "offline fixture " + directory;
                    }
                    else if (task.Contains("仅作只读判断"))
                    {
                        if (task.Contains("LEAD_CONSULT"))
                            result = json.Serialize(new { route = "consult", summary = "请前端和接口成员分别核对空状态与异常响应。",
                                assignments = new[] { new { id = "web", task = WebTask }, new { id = "api", task = ApiTask } } });
                        // Deliberately request development even without authorization to exercise the host's check.
                        else if (task.Contains("LEAD_WRITE"))
                            result = json.Serialize(new { route = "develop", summary = "需要开发团队修改项目。", assignments = new object[0] });
                        else
                            result = json.Serialize(new { route = "answer", summary = "已核对项目，当前问题无需分工。", assignments = new object[0] });
                    }
                    else if (task.Contains("按以下分工只读分析"))
                        result = task.Contains(WebTask) ? WebReport : task.Contains(ApiTask) ? ApiReport : "缺少明确分工。";
                    else if (task.Contains("只读核对各成员报告"))
                        result = task.Contains(WebReport) && task.Contains(ApiReport)
                            ? "前端与接口已完成只读核对。建议先补齐空状态提示，再验证异常响应。"
                            : "缺少成员报告，无法汇总。";
                    else if (task.Contains("只读分析需求与项目"))
                        result = task.Contains("TEST_LONG") ? "长回复开头\n" + new string('文', 16000) + "\n长回复末尾"
                            : "测试项目结构清晰，建议补充构建与异常处理测试。";
                    else if (task.Contains("ISSUE_POLICY") && task.Contains("只读审核"))
                    {
                        result = json.Serialize(new { pass = false, issuesOnly = true, summary = "reviewed with issues", findings = new[] {
                            new { id = "qty", title = "count", priority = task.Contains("URGENT") ? "P1" : "P2",
                                failedTests = 0, kind = "missing", owner = "api", proof = "one test", status = "open" } } });
                    }
                    else if (task.Contains("ISSUE_POLICY") && task.Contains("只读核对 git diff"))
                        result = json.Serialize(new { pass = false, issuesOnly = !task.Contains("VETO"), summary = "final" });
                    else if (task.Contains("AUTO_FIX") && task.Contains("只读审核"))
                    {
                        if (!File.Exists("dev-1.txt") || !File.Exists("dev-2.txt") || !task.Contains("整合版本"))
                            throw new InvalidOperationException("Reviewer did not see integrated code");
                        var pass = File.Exists("dev-3.txt");
                        result = json.Serialize(new { pass, summary = pass ? "fixed" : "reproduce single fare", findings = new[] {
                            new { id = "single-fare", priority = "P2", failedTests = 0, title = "single fare", kind = "regression", owner = "api",
                                proof = "test one row", status = pass ? "resolved" : "open" } } });
                    }
                    else if (task.Contains("MUTATE_AFTER_CHECK") && task.Contains("只读审核"))
                    {
                        File.WriteAllText("unexpected.txt", "changed after verification");
                        result = json.Serialize(new { pass = true, summary = "pretend success", findings = new object[0] });
                    }
                    else if (task.Contains("分派给多名"))
                    {
                        result = json.Serialize(new { assignments = new[] {
                            new { id = task.Contains("INVALID") ? "unknown" : "web", task = "edit first" },
                            new { id = "api", task = "edit second" } } });
                    }
                    else
                    {
                        bool fail = (task.Contains("用户需求\nBLOCK") && task.Contains("只读评估")) ||
                            (task.Contains("REJECT") && !task.Contains("FIX_REVIEW") && task.Contains("只读审核"));
                        result = json.Serialize(new { pass = !fail, findings = new object[0], summary = fail ? "fixture rejected" : "fixture passed" });
                    }
                    var answer = new { type = "agentMessage", id = "final", phase = "final_answer", text = result };
                    bool noAnswer = task.Contains("TEST_COMMENTARY_ONLY");
                    bool onlyItems = task.Contains("TEST_TURN_ITEMS_ONLY");
                    bool onlyDelta = task.Contains("TEST_DELTA_ONLY");
                    if (!noAnswer && !onlyItems)
                    {
                        Event("item/agentMessage/delta", new { threadId = "t", turnId = "one", itemId = "final", delta = result.Substring(0, result.Length / 2) });
                        Event("item/agentMessage/delta", new { threadId = "t", turnId = "one", itemId = "final", delta = result.Substring(result.Length / 2) });
                        if (!onlyDelta) Event("item/completed", new { threadId = "t", item = answer });
                    }
                    Event("turn/completed", new { threadId = "t", turn = new { id = "one", status = "completed",
                        items = onlyDelta || noAnswer ? new object[] { progress } : new object[] { progress, answer } } });
                    break;
                default: throw new Exception("Unexpected RPC method");
            }
        }
    }
}
