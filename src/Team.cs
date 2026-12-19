using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace AgentDeck
{
    static class Json
    {
        static JavaScriptSerializer Codec() { return new JavaScriptSerializer { MaxJsonLength = 32000000 }; }
        public static string Encode(object value) { return Codec().Serialize(value); }
        public static T Read<T>(string data) { return Codec().Deserialize<T>(data); }
        public static object Get(this Map obj, string key)
        {
            object value;
            return obj != null && obj.TryGetValue(key, out value) ? value : null;
        }
        public static string Str(this Map obj, string key) { return obj.Get(key) as string ?? ""; }
        public static Map Child(this Map obj, string key) { return obj.Get(key) as Map; }
        public static string Clip(string text, int max = 8000)
        {
            return text.Length <= max ? text : text.Substring(0, max) + "…";
        }
        public static void Save(string path, object data)
        {
            string tmp = path + ".new";
            File.WriteAllText(tmp, Encode(data), new UTF8Encoding(false));
            if (File.Exists(path)) File.Replace(tmp, path, null);
            else File.Move(tmp, path);
        }
        public static void Require(bool valid, string message)
        {
            if (!valid) throw new InvalidOperationException(message);
        }
    }

    public class Agent
    {
        public string id, name, role, rules, model = "", provider = "codex";
        public bool enabled = true, testDesigner;
        public int budget;
    }

    public class Team
    {
        public int version = 1, parallel = 3, spacing = 2, timeout = 30;
        public string checkMode = "auto";
        public bool sharedWorkspace;
        public bool allowNonBlocking;
        public int maxRounds = 1, totalBudget;
        public List<Agent> agents = new List<Agent>();
        // Separate from the task roster. Older exported teams get this default on load.
        public Agent initializer = new Agent {
            id = "setup", name = "项目初始化", role = "initializer",
            rules = "只读分析项目清单和测试门禁。选择必需的还原入口，区分可选依赖。不要读取凭据，不执行安装命令。"
        };

        public static Team Default()
        {
            var t = new Team();
            t.Add("lead", "任务总管", "manager", "分析需求和验收标准。按模块划分清晰、互不冲突的任务。最终核对实际结果和审核反馈，列出尚未验证的项目。");
            t.Add("web", "前端开发", "developer", "负责界面、交互、可访问性和前端测试。保持现有组件和样式约定。");
            t.Add("api", "后端开发", "developer", "负责服务端、数据处理和接口实现。兼顾兼容性和错误处理，补齐相关测试。");
            t.Add("qa", "测试开发", "developer", "负责独立的自动化测试、边界用例和回归验证。明确记录测试结果。");
            t.Add("review", "代码审核", "reviewer", "审查所有暂存差异，寻找功能缺陷、回归和安全问题。按严重程度列出文件、行号和修复建议。");
            t.Add("env", "环境检查", "environment", "只读检查项目说明、依赖清单、工具版本和构建条件。区分必需条件与可选依赖，不安装软件，不读取密钥。");
            return t;
        }

        void Add(string id, string name, string role, string rules)
        {
            agents.Add(new Agent { id = id, name = name, role = role, rules = rules });
        }

        public void Validate()
        {
            Json.Require(version == 1 && agents != null && agents.Count >= 4 && agents.Count <= 27, "需要 1 至 24 名开发成员和三个固定角色，配置版本须为 1");
            Json.Require(parallel >= 1 && parallel <= 12 && spacing >= 0 && spacing <= 600 && timeout >= 1 && timeout <= 240, "并行数 1–12，启动间隔 0–600 秒，单轮超时 1–240 分钟");
            Json.Require(checkMode == "auto" || checkMode == "critical", "未知的整合验收模式");
            Json.Require(maxRounds >= 1 && maxRounds <= 5 && totalBudget >= 0 && totalBudget <= 100000000, "开发轮数应为 1–5，总预算应为 0–100000000");
            var ids = new HashSet<string> { "local-check" };
            Json.Require(initializer != null && initializer.role == "initializer" && initializer.enabled && initializer.id == "setup", "项目初始化成员无效");
            foreach (Agent a in agents.Concat(new[] { initializer }))
            {
                Json.Require(a != null && Regex.IsMatch(a.id ?? "", @"\A[a-z0-9_-]{1,40}\z") && ids.Add(a.id), "成员 ID 重复或无效");
                Json.Require(!String.IsNullOrWhiteSpace(a.name) && a.name.Length <= 40 && !String.IsNullOrWhiteSpace(a.rules) && a.rules.Length <= 6000, "请输入名称和规则，长度上限分别为 40 和 6000 字");
                Json.Require(a.model != null && a.model.Length <= 128 && !a.model.Any(Char.IsControl) && a.budget >= 0 && a.budget <= 100000000, "模型名或 Token 预算无效");
                if (a.provider != "codex") Provider.Find(a.provider);
                Json.Require(a == initializer || a.role == "developer" || (a.enabled && new[] { "manager", "reviewer", "environment" }.Contains(a.role)), "固定角色不可停用，角色类型须有效");
            }
            foreach (var role in new[] { "manager", "reviewer", "environment" })
                Json.Require(agents.Count(a => a.role == role) == 1, "需各一名总管、审核和环境成员");
            Json.Require(agents.Any(a => a.role == "developer" && a.enabled), "至少启用一名开发成员");
        }
    }

    public class Step
    {
        public string id, role, name, phase, model, provider, status = "queued", detail = "", result = "", path;
        public string assignment = "", started, ended;
        public int replyVersion, round;
        public string baseTree = "";
        internal ReplyMessage[] replies;
        public long tokens, input, output, cached;
        public bool metered, attempted, partial, integrated;
        public int budget;

        internal Step ForPolling()
        {
            var summary = (Step)MemberwiseClone();
            summary.result = "";
            return summary;
        }
    }

    public class Entry
    {
        public string time = DateTime.Now.ToString("HH:mm:ss");
        public string actor, text;
    }

    public sealed class Finding
    {
        public string id, title, kind, owner, proof, status;
        public string priority = "";
        public int firstRound, verifiedRound, failedTests;
    }

    public class Run
    {
        public string id = DateTime.Now.ToString("yyyyMMdd-HHmmss-") + Guid.NewGuid().ToString("N").Substring(0, 6);
        public string repo, task, path, branch, revision, reader = "", status = "running", stage = "prepare", outcome = "";
        public bool allowDevelopment, lowMemory, sharedWorkspace;
        public string pluginId = "", pluginKey = "";
        public string[] pluginParents = new string[0];
        internal string[] pluginInputs = new string[0];
        internal string pluginBaseTree = "";
        public int round, targetPr, reusedReviewRound;
        public string targetHead = "", targetBranch = "", targetRepo = "", targetTree = "";
        public bool targetDraft;
        public string checkSummary = "", checkStatus = "", checkedTree = "";
        public List<Finding> findings = new List<Finding>();
        internal bool trustChecks, preferInherited;
        internal int lineageDepth;
        internal string[] mainConflicts = new string[0];
        public string resolutionBase = "";
        public string conflictNotice = "";
        public string parentId = "", adjustment = "", inherited = "", recoveryNotice = "";
        public List<WorkProduct> products = new List<WorkProduct>();
        public string priorInstructions = "", originalTask = "", reviewContext = "", rootId = "";
        public bool autoPublish = true;
        public bool allowNonBlocking, reviewerAllowsIssues, managerAllowsIssues, publishedWithIssues;
        public int failedTests;
        public string commentUrl = "";
        public string commit = "", pullRequest = "", publication = "", reviewedTree = "";
        internal string priorReport = "";
        internal string[] carry = new string[0];
        public string started = DateTime.Now.ToString("o"), ended;
        public bool worktreeMissing { get { return !String.IsNullOrEmpty(ended) && !String.IsNullOrEmpty(path) && !Directory.Exists(path); } }
        public List<Step> steps = new List<Step>();
        public List<Entry> log = new List<Entry>();
        public long Tokens { get { return steps.Sum(s => s.tokens); } }
        internal Run ForPolling()
        {
            var snapshot = (Run)MemberwiseClone();
            snapshot.findings = new List<Finding>(findings);
            snapshot.products = new List<WorkProduct>(products);
            snapshot.steps = steps.Select(s => s.ForPolling()).ToList();
            snapshot.log = log.Take(40).ToList();
            return snapshot;
        }
        public object Brief()
        {
            return new { id, repo, reader, parentId, rootId, targetPr, round, files = products.Sum(x => x.count), subject = Json.Clip(String.IsNullOrEmpty(originalTask) ? task : originalTask, 100), task = Json.Clip(String.IsNullOrEmpty(adjustment) ? task : adjustment, 160), path, started, ended, status, publishedWithIssues, Tokens };
        }
    }
}
