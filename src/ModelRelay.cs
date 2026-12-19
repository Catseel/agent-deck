using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace AgentDeck
{
    // One private Responses endpoint per external turn. The CLI owns all tool execution and
    // sandbox decisions. Only text and a small subset of the tools it advertised are forwarded.
    sealed class ModelRelay : IDisposable
    {
        readonly Provider provider;
        readonly ProviderConfig config;
        readonly CancellationToken token;
        readonly LocalPage page;
        readonly bool budgeted;
        readonly Action<Map> report;
        readonly ModelApi.ModelTokens totals = new ModelApi.ModelTokens();
        readonly Dictionary<string, Map> history = new Dictionary<string, Map>();
        readonly HashSet<string> tools = new HashSet<string>();
        readonly HashSet<string> custom = new HashSet<string>();
        static readonly string[] Allowed = { "exec_command", "write_stdin", "shell_command", "shell", "apply_patch", "update_plan" };
        const string Submit = "submit_result";
        public readonly string Model;
        public volatile string Failure;

        public ModelRelay(Agent agent, ProviderConfig config, CancellationToken token, Action<Map> usage = null)
        {
            provider = Provider.Find(agent.provider);
            this.config = config;
            this.token = token;
            report = usage;
            budgeted = agent.budget > 0;
            Model = String.IsNullOrWhiteSpace(agent.model) ? config.model : agent.model;
            page = new LocalPage(null, this);
        }

        public string[] Arguments()
        {
            // Per-process overrides never touch the user's Codex config or contain upstream credentials.
            return new[] { "app-server", "--stdio", "-c", "model_provider=\"agentdeck\"",
                "-c", "model_providers.agentdeck={name=\"Agent Producer\",base_url=\"" + page.ModelUrl +
                    "\",wire_api=\"responses\",requires_openai_auth=false,request_max_retries=0,stream_max_retries=0}" };
        }

        object Tool(string name, string description, object parameters)
        {
            tools.Add(name);
            if (provider.Claude) return new { name, description, input_schema = parameters };
            return new { type = "function", function = new { name, description, parameters } };
        }

        List<object> Toolset(Map input)
        {
            var declarations = new List<object>();
            tools.Clear();
            custom.Clear();
            foreach (var t in ModelApi.Items(input.Get("tools")))
            {
                string name = t.Str("name");
                if (!Allowed.Contains(name)) continue;
                if (t.Str("type") == "function") declarations.Add(Tool(name, t.Str("description"), t.Get("parameters")));
                if (t.Str("type") == "custom" && name == "apply_patch")
                {
                    custom.Add(name);
                    declarations.Add(Tool(name, t.Str("description"), new {
                        type = "object", properties = new { input = new { type = "string", description = "Complete apply_patch patch" } },
                        required = new[] { "input" }
                    }));
                }
            }
            var schema = input.Child("text").Child("format").Child("schema");
            if (schema != null) declarations.Add(Tool(Submit, "Send your final structured answer. Only use it after finishing all checks.", schema));
            return declarations;
        }

        static string Text(object value)
        {
            if (value is string) return (string)value;
            return String.Join("\n", ModelApi.Items(value).Select(x => x.Str("text")));
        }

        Map Request(Map input)
        {
            var declarations = Toolset(input);
            var messages = new List<Map>();
            var instructions = new StringBuilder(input.Str("instructions"));
            var sent = new HashSet<Map>();
            var results = new List<object>();
            foreach (var item in ModelApi.Items(input.Get("input")))
            {
                string type = item.Str("type"), id = item.Str("call_id");
                if (type == "message")
                {
                    string text = Text(item.Get("content"));
                    if (String.IsNullOrWhiteSpace(text)) continue;
                    if (item.Str("role") == "developer" || item.Str("role") == "system") instructions.AppendLine().AppendLine(text);
                    else messages.Add(new Map { {"role",item.Str("role") == "assistant" ? "assistant" : "user"}, {"content",text} });
                }
                else if (type == "function_call" || type == "custom_tool_call")
                {
                    Map original;
                    Json.Require(history.TryGetValue(id, out original), "无法恢复工具调用记录");
                    // Preserve thought signatures and reasoning fields required by some providers.
                    if (sent.Add(original)) messages.Add(original);
                }
                else if (type == "function_call_output" || type == "custom_tool_call_output")
                {
                    string text = Text(item.Get("output"));
                    if (!provider.Claude) messages.Add(new Map { {"role","tool"}, {"tool_call_id",id}, {"content",text} });
                    else
                    {
                        if (messages.Count == 0 || messages.Last().Get("content") != results)
                        {
                            results = new List<object>();
                            messages.Add(new Map { {"role","user"}, {"content",results} });
                        }
                        results.Add(new { type = "tool_result", tool_use_id = id, content = text });
                    }
                }
            }
            if (tools.Contains(Submit))
                instructions.AppendLine().Append("Return the final answer by calling submit_result once, separately from other tools. Do not wrap JSON in Markdown.");
            var request = new Map { {"model",Model}, {"stream",false}, {"messages",messages} };
            if (declarations.Count > 0) request.Add("tools", declarations);
            if (provider.Claude)
            {
                request.Add("system", instructions.ToString());
                request.Add("max_tokens", 8192);
            }
            else if (instructions.Length > 0) messages.Insert(0, new Map { {"role","system"}, {"content",instructions.ToString()} });
            return request;
        }

        static string NewId(string prefix) { return prefix + Guid.NewGuid().ToString("N"); }

        List<Map> Output(Map response)
        {
            Map assistant;
            string text;
            Map[] calls;
            if (provider.Claude)
            {
                var blocks = ModelApi.Items(response.Get("content")).ToArray();
                text = String.Join("\n", blocks.Where(b => b.Str("type") == "text").Select(b => b.Str("text")));
                calls = blocks.Where(b => b.Str("type") == "tool_use").ToArray();
                assistant = new Map { {"role","assistant"}, {"content",blocks} };
            }
            else
            {
                assistant = ModelApi.Message(response);
                text = assistant.Str("content");
                calls = ModelApi.Items(assistant.Get("tool_calls")).ToArray();
            }
            var items = new List<Map>();
            foreach (var call in calls)
            {
                var function = provider.Claude ? call : call.Child("function");
                string name = function.Str("name"), id = call.Str("id");
                Json.Require(tools.Contains(name), "模型请求了未提供的工具");
                // Local servers may restart their numeric IDs on each response and return raw JSON arguments.
                if (provider.Local)
                {
                    if (String.IsNullOrEmpty(id) || history.ContainsKey(id)) call["id"] = id = NewId("call_");
                    if (function.Get("arguments") is Map) function["arguments"] = Json.Encode(function.Get("arguments"));
                }
                string args = provider.Claude ? Json.Encode(call.Get("input")) : function.Str("arguments");
                if (name == Submit)
                {
                    Json.Require(calls.Length == 1, "请将最终结果和操作分开提交");
                    text = args;
                    break;
                }
                Json.Require(id.Length > 0 && !history.ContainsKey(id), "模型返回的工具调用 ID 无效");
                history[id] = assistant;
                bool raw = custom.Contains(name);
                var item = new Map { {"type", raw ? "custom_tool_call" : "function_call"}, {"id",NewId("fc_")},
                    {"call_id",id}, {"name",name}, {"status","completed"} };
                if (raw) item["input"] = Json.Read<Map>(args).Str("input");
                else item["arguments"] = args;
                items.Add(item);
            }
            if (items.Count == 0)
            {
                Json.Require(!String.IsNullOrWhiteSpace(text), provider.Name + " 未返回文本或工具调用");
                if (tools.Contains(Submit))
                {
                    text = text.Trim();
                    if (text.StartsWith("```") && text.EndsWith("```") && text.Contains("\n"))
                        text = text.Substring(text.IndexOf('\n') + 1).TrimEnd('`').Trim();
                    try { Json.Require(Json.Read<Map>(text) != null, "结果为空"); }
                    catch (Exception) { throw new InvalidOperationException(provider.Name + " 未返回所需结构化结果，请换用支持工具调用的模型"); }
                }
                items.Add(new Map { {"type","message"}, {"id",NewId("msg_")}, {"role","assistant"}, {"phase","final_answer"},
                    {"content",new[] { new { type = "output_text", text, annotations = new object[0] } }} });
            }
            return items;
        }

        static void Event(StringBuilder stream, string name, object payload)
        {
            stream.Append("event: ").Append(name).Append("\ndata: ").Append(Json.Encode(payload)).Append("\n\n");
        }

        // Codex may estimate usage for compatible models. Report the provider's actual cumulative
        // figures directly, once per request, even when a later output validation fails.
        object Record(Map response)
        {
            var measured = ModelApi.Usage(response.Child("usage"), provider.Claude);
            if (measured == null) totals.Partial = true;
            else
            {
                totals.Input += measured.Input;
                totals.Output += measured.Output;
                totals.Total += measured.Total;
                totals.Cached += measured.Cached;
                totals.Partial |= measured.Partial;
            }
            if (totals.Total > 0 && report != null) report(totals.Totals());
            Json.Require(measured != null || !budgeted, "服务未上报用量，无法执行 Token 预算");
            return measured == null ? null : measured.Wire();
        }

        public string Respond(string json)
        {
            lock (history)
            {
                token.ThrowIfCancellationRequested();
                Json.Require(Failure == null, "上游请求已失败");
                var request = Request(Json.Read<Map>(json));
                var response = ModelApi.Send(provider, config, request, token);
                var usage = Record(response);
                var output = Output(response);
                string id = NewId("resp_");
                var stream = new StringBuilder();
                Event(stream, "response.created", new { type = "response.created", response = new { id, status = "in_progress" } });
                for (int i = 0; i < output.Count; i++)
                {
                    var item = output[i];
                    var start = new Map(item);
                    if (item.ContainsKey("content")) start["content"] = new object[0];
                    Event(stream, "response.output_item.added", new { type = "response.output_item.added", output_index = i, item = start });
                    Event(stream, "response.output_item.done", new { type = "response.output_item.done", output_index = i, item });
                }
                Event(stream, "response.completed", new { type = "response.completed", response = new { id, output, usage, status = "completed" } });
                return stream.ToString();
            }
        }

        public void Dispose() { page.Dispose(); }
    }
}
