using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace AgentDeck
{
    public sealed class Draft
    {
        public string id, task, repo, reader, saved, parentId, adjustment, inherited;
        public bool autoPublish = true;
        public int targetPr;
    }

    sealed partial class ConsoleHost : IDisposable
    {
        readonly object gate = new object();
        readonly string home, config, history;
        List<WorktreeStorage.Item> preview = new List<WorktreeStorage.Item>();
        bool managing;
        IEnumerable<string> Homes { get { return Storage.Current == null ? new[] { home } : Storage.Current.Homes(home); } }
        readonly CancellationTokenSource shutdown = new CancellationTokenSource();
        // The board keeps only summaries. Reopen older reports on demand, except
        // when a failed write left the in-memory version as the only usable copy.
        sealed class HistoryRecord
        {
            public readonly string Id;
            public readonly object Brief;
            readonly string file;
            readonly Run fallback;
            List<WorkProduct> discovered;
            string notice;

            public Run WithProducts(string home, string project)
            {
                var run = Read();
                Json.Require(run.repo == project, "请切换回来源项目再继续");
                if (discovered == null)
                {
                    if (run.products.Count == 0 && String.IsNullOrEmpty(run.recoveryNotice) && Directory.Exists(run.path))
                    {
                        var origin = Storage.Current == null ? home : Storage.Current.Homes(home).FirstOrDefault(h =>
                            String.Equals(run.path, Path.Combine(h, "work", run.id, "result"), StringComparison.OrdinalIgnoreCase));
                        if (origin != null) Recovery.Capture(home, run, origin);
                    }
                    discovered = run.products;
                    notice = run.recoveryNotice;
                }
                run.products = discovered;
                run.recoveryNotice = notice;
                return run;
            }

            public HistoryRecord(Run run, string file)
            {
                Id = run.id;
                Brief = run.Brief();
                this.file = file;
                if (file == null || run.steps.Any(s => s.replies != null)) fallback = run;
            }

            public Run Read()
            {
                if (fallback != null) return fallback;
                var run = Json.Read<Run>(File.ReadAllText(file));
                Json.Require(run != null && run.id == Id, "任务记录已发生变化，请重新打开");
                return run;
            }
        }
        readonly List<HistoryRecord> records = new List<HistoryRecord>();
        readonly List<Draft> drafts = new List<Draft>();
        readonly string draftFile;
        readonly UsageLedger ledger;
        readonly ReplyStore replies;
        readonly MemoryPolicy memory;
        public bool LowMemory { get { lock (gate) return memory.Low; } }
        ProjectConversations conversations;
        string pinned;
        ProjectScan scan;
        string scanError;
        bool scanning, cacheVerified;
        CancellationTokenSource scanJob;
        CancellationTokenSource stop;
        Team team;
        ProjectSkill skill;
        string SkillFile { get { return Path.Combine(home, "project-skill.json"); } }
        ProjectEnvironment setup;
        readonly string projectFile;
        readonly LocalProviders providers;
        string project;
        Diagnostics env;
        Run current;
        Task job;
        string warning;
        public bool Busy { get { lock (gate) return stop != null || managing; } }

        public ConsoleHost(string root, string initialProject = "")
        {
            home = root;
            config = Path.Combine(home, "team.json");
            history = Path.Combine(home, "history");
            Directory.CreateDirectory(history);
            memory = new MemoryPolicy(home, message => warning = message);
            conversations = new ProjectConversations(memory.Low);
            replies = new ReplyStore(home);
            ledger = new UsageLedger(home, message => warning = message);
            draftFile = Path.Combine(home, "drafts.json");
            if (File.Exists(draftFile)) drafts = Json.Read<List<Draft>>(File.ReadAllText(draftFile));
            team = BaseTeam();
            foreach (var path in Directory.GetFiles(history, "*.json").OrderByDescending(x => x).Take(30))
            {
                try
                {
                    var record = Json.Read<Run>(File.ReadAllText(path));
                    records.Add(new HistoryRecord(record, path));
                    if (current == null) current = record;
                }
                catch (Exception ex) { warning = "部分历史无法读取 · " + ex.Message; }
            }
            projectFile = Path.Combine(home, "project.json");
            project = File.Exists(projectFile) ? Json.Read<Map>(File.ReadAllText(projectFile)).Str("repo") :
                (current == null ? "" : current.repo);
            if (String.IsNullOrEmpty(project) && !String.IsNullOrWhiteSpace(initialProject))
            {
                try
                {
                    project = ProjectDirectory.Verify(initialProject, shutdown.Token);
                    Json.Save(projectFile, new { repo = project });
                }
                catch (Exception ex) { warning = "首次导入未完成 · " + ex.Message; }
            }
            providers = new LocalProviders(home);
            setup = new ProjectEnvironment(home, project, gate);
            if (!String.IsNullOrEmpty(project)) ScanProject();
            Probe();
        }

        Team BaseTeam()
        {
            var baseTeam = File.Exists(config) ? Json.Read<Team>(File.ReadAllText(config)) : Team.Default();
            baseTeam.Validate();
            return baseTeam;
        }

        void SaveSkill(ProjectSkill next)
        {
            next.team.Validate();
            var active = next.enabled ? next.team : BaseTeam();
            Json.Save(SkillFile, next);
            skill = next;
            team = active;
        }

        internal void PinProject(string path)
        {
            var verified = ProjectDirectory.Verify(path, shutdown.Token);
            lock (gate)
            {
                Json.Require(!Busy && String.Equals(project, verified, StringComparison.OrdinalIgnoreCase),
                    "快捷方式与本地配置指向不同项目，已取消打开。请重新创建项目入口。");
                pinned = project;
                LoadPlugins();
                StartPluginTimer();
                if (File.Exists(SkillFile))
                {
                    try
                    {
                        var installed = Json.Read<ProjectSkill>(File.ReadAllText(SkillFile));
                        installed.team.Validate();
                        skill = installed;
                        if (skill.enabled) team = skill.team;
                    }
                    catch (Exception) { warning = "项目技能包读取失败，已使用原团队。请检查配置后重新导入。"; }
                }
            }
        }

        void ScanProject()
        {
            if (scanJob != null) scanJob.Cancel();
            var source = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
            scanJob = source;
            var path = project;
            var profile = setup.State;
            scanning = true;
            cacheVerified = false;
            scan = null;
            scanError = "";
            Task.Run(() => {
                ProjectScan result = null;
                string error = "";
                bool verified = false;
                var root = Storage.Current == null ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) : Storage.Current.Root;
                try { result = ProjectScan.Inspect(ProjectDirectory.Verify(path, source.Token), source.Token, root); }
                catch (Exception ex) { error = ex.Message; }
                if (result != null && profile.status == "ready" && profile.frontend != null)
                {
                    try { verified = EnvironmentTools.CacheIntact(profile, root, root, path); }
                    catch (Exception) { /* An unreadable cache must not hide the original dependency warning. */ }
                }
                lock (gate)
                {
                    if (source == scanJob)
                    {
                        cacheVerified = verified && profile == setup.State;
                        scan = result;
                        scanning = false;
                        scanError = error;
                        scanJob = null;
                    }
                    source.Dispose();
                }
            });
        }

        void DraftAction(Map req, bool remove)
        {
            string id = req.Str("id");
            var item = drafts.FirstOrDefault(d => d.id == id);
            Json.Require(id == "" || item != null, "该草稿已不存在");
            var next = drafts.Where(d => d != item).ToList();
            if (!remove)
            {
                string text = req.Str("task").Trim();
                Json.Require(text.Length > 0 && text.Length <= 16000 && next.Count < 100, "任务需为 1 至 16000 字，最多保留 100 条草稿");
                Json.Require(req.Str("repo") == project && project != "", "请确认当前项目目录");
                var adjustment = req.Str("adjustment").Trim();
                Json.Require(adjustment.Length <= 4000, "补充要求最多 4000 字");
                next.Insert(0, new Draft { targetPr = TargetNumber(req), autoPublish = !Object.Equals(req.Get("autoPublish"), false), parentId = req.Str("parentId"), adjustment = adjustment, inherited = req.Str("inherited"), id = item == null ? Guid.NewGuid().ToString("N") : id, repo = project,
                    reader = req.Str("reader"), task = text, saved = DateTime.Now.ToString("o") });
            }
            Json.Save(draftFile, next);
            drafts.Clear();
            drafts.AddRange(next);
        }

        void RequireRuntime(IEnumerable<Agent> members)
        {
            Json.Require(env.sandbox && (env.ready || members.All(a => a.provider != "codex")),
                env.error ?? "请等待 Git 和 Codex CLI 检查完成");
        }

        void Probe()
        {
            if (env != null && env.checking) return;
            env = new Diagnostics();
            Task.Run(() => {
                var d = Codex.Check(home, shutdown.Token);
                lock (gate) env = d;
            });
        }

        void InitializeProject(bool reuse = false, bool automatic = false, bool npmMirror = false)
        {
            Json.Require(!Busy, "请等待当前任务结束");
            var a = team.initializer;
            bool useModel = !reuse && !automatic;
            if (useModel) RequireRuntime(new[] { a });
            if (useModel && a.provider != "codex") LocalProviders.Key(Provider.Find(a.provider), providers.For(a));
            setup.Begin(reuse, automatic);
            string id = Guid.NewGuid().ToString("N");
            setup.Checkpoint = () => { if (useModel) ledger.Setup(id, project, a, setup.State); };
            stop = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
            job = Task.Run(() => {
                try { setup.Initialize(team, providers, stop.Token, memory.Low, npmMirror); }
                finally
                {
                    lock (gate)
                    {
                        setup.Checkpoint();
                        stop.Dispose();
                        stop = null;
                        if (!shutdown.IsCancellationRequested) ScanProject();
                    }
                }
            });
        }

        HistoryRecord FindRecord(string id)
        {
            var previous = records.FirstOrDefault(r => r.Id == id);
            if (previous != null) return previous;
            // A saved adjustment draft may outlive the 30 records on the task board.
            Json.Require(System.Text.RegularExpressions.Regex.IsMatch(id ?? "", @"\A\d{8}-\d{6}-[a-f0-9]{6}\z"), "无效的来源任务");
            var file = Path.Combine(history, id + ".json");
            Json.Require(File.Exists(file), "来源任务不存在，原草稿仍保留");
            var run = Json.Read<Run>(File.ReadAllText(file));
            Json.Require(run.id == id, "来源任务标识不一致");
            Json.Require(pinned == null || run.repo == pinned, "任务不属于当前项目");
            return new HistoryRecord(run, file);
        }

        Run Previous(string id)
        {
            var run = FindRecord(id).WithProducts(home, project);
            Json.Require(Recovery.Eligible(run), "仅未完成的任务可以继续修复");
            // Read explicit parent links from older histories. Never infer the source from date or list position.
            var cursor = run;
            var visited = new System.Collections.Generic.HashSet<string> { run.id };
            while (!String.IsNullOrEmpty(cursor.parentId) && visited.Add(cursor.parentId) && visited.Count <= 64)
            {
                Run parent;
                try { parent = FindRecord(cursor.parentId).Read(); }
                catch (Exception) { break; }
                if (parent.repo != run.repo) break;
                if (String.IsNullOrEmpty(run.reviewContext)) run.reviewContext = Recovery.Review(parent);
                if (String.IsNullOrEmpty(run.originalTask)) run.originalTask = parent.originalTask;
                cursor = parent;
            }
            if (String.IsNullOrEmpty(run.originalTask)) run.originalTask = cursor.task;
            if (String.IsNullOrEmpty(run.rootId)) run.rootId = cursor.id;
            run.lineageDepth = visited.Count;
            return run;
        }

        static int TargetNumber(Map request)
        {
            var value = request.Get("targetPr");
            if (value == null) return 0;
            Json.Require(value is int && (int)value >= 0, "PR 编号必须是正整数，留空表示不指定");
            return (int)value;
        }

        void Start(Map request)
        {
            Json.Require(stop == null, "已有任务正在执行");
            Json.Require(request.Str("repo") == "" || request.Str("repo") == project, "默认项目已变更，请重新验证");
            var repo = ProjectDirectory.Verify(project, shutdown.Token);
            string reader = request.Str("reader");
            var members = team.agents.Where(a => a.enabled && (reader == "" || (reader == "@lead" ? a.role == "manager" : reader == a.id))).ToArray();
            Json.Require(members.Length > 0, "只读任务的成员不存在或已停用，请重新选择");
            RequireRuntime(members);
            foreach (var a in members.Where(a => a.provider != "codex"))
                LocalProviders.Key(Provider.Find(a.provider), providers.For(a));
            string task = request.Str("task").Trim();
            Json.Require(task.Length > 0 && task.Length <= 16000, "请输入 1 至 16000 字的任务描述");
            var next = new Run { repo = Path.GetFullPath(repo), task = task, reader = reader };
            string parent = request.Str("parentId");
            next.targetPr = TargetNumber(request);
            next.preferInherited = Object.Equals(request.Get("preferInherited"), true);
            next.trustChecks = Object.Equals(request.Get("trustChecks"), true);
            next.autoPublish = !Object.Equals(request.Get("autoPublish"), false);
            if (parent == "" && reader == "" && System.Text.RegularExpressions.Regex.IsMatch(task, @"(上一[条轮次个]|上次|上轮).{0,24}(审核|没[有能]*通过|未通过|修复)|继续修复上"))
                throw new InvalidOperationException("请选择要接续的任务，核对原需求和文件数后再启动。");
            if (parent != "")
            {
                var prior = Previous(parent);
                Recovery.Configure(home, next, prior, request.Str("inherited"), request.Str("adjustment").Trim());
                next.resolutionBase = prior.resolutionBase;
                if (next.carry.Length != 0) next.conflictNotice = prior.conflictNotice;
            }
            if (reader == "" || (reader == "@lead" && Object.Equals(request.Get("allowDevelopment"), true)))
            {
                if (next.autoPublish && next.targetPr == 0 && System.Text.RegularExpressions.Regex.IsMatch(task + " " + next.originalTask,
                    @"(?i)(?:当前|现有|已有|这个|该|原)\s*(?:的\s*)?PR(?![a-z])|(?:修复|更新|继续|完善|修改|补充|审核|fix|update|review)\s*(?:PR\s*#?\s*[1-9]\d*|https://github\.com/[^/\s]+/[^/\s]+/pull/\d+)"))
                    throw new InvalidOperationException("任务涉及已有 PR，请先填写目标 PR 编号，避免错误创建新 PR。");
            }
            else Json.Require(next.targetPr == 0, "指定目标 PR 时请选择团队开发或允许总管派发开发");
            var draft = drafts.FirstOrDefault(d => d.id == request.Str("id"));
            if (draft != null && draft.repo == repo) DraftAction(request, true);
            next.allowDevelopment = reader == "@lead" && Object.Equals(request.Get("allowDevelopment"), true);
            StartJob(next, team);
        }

        void StartJob(Run next, Team activeTeam)
        {
            current = next;
            stop = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
            current.sharedWorkspace = activeTeam.sharedWorkspace;
            var scheduler = new Scheduler(activeTeam, current, gate, stop, Path.Combine(home, "work"), providers, setup,
                () => ledger.TaskRun(current), step => {
                    try { replies.Archive(current, step); }
                    catch (Exception ex) { warning = "阶段对话保存失败 · " + ex.Message; }
                }, memory.Low);
            job = Task.Run(() => {
                scheduler.Execute();
                // Snapshot outside the host lock so the UI can still poll a large interrupted workspace.
                var snapshot = next.ForPolling();
                Recovery.Capture(home, snapshot, home, !String.IsNullOrEmpty(next.pluginId) && next.reader == "");
                lock (gate)
                {
                    current.products = snapshot.products;
                    current.recoveryNotice = snapshot.recoveryNotice;
                    ledger.TaskRun(current);
                    string file = Path.Combine(history, current.id + ".json");
                    try { Json.Save(file, current); }
                    catch (Exception ex) { file = null; warning = "记录保存失败 · " + ex.Message; }
                    records.Insert(0, new HistoryRecord(current, file));
                    if (records.Count > 30) records.RemoveAt(30);
                    managing = file != null && Storage.Current != null;
                }
                try
                {
                    if (managing && Storage.Current.Options.automatic) WorktreeStorage.AfterSave(home, next);
                }
                catch (Exception ex) { lock (gate) warning = "部分工作树已保留 · " + Json.Clip(ex.Message, 300); }
                finally { lock (gate) { managing = false; stop.Dispose(); stop = null; } }
            });
        }

        void RetryPublish(string id)
        {
            Json.Require(!Busy, "请等待当前任务结束");
            var item = Previous(id);
            Json.Require(item.stage == "publish" && item.autoPublish && (String.IsNullOrEmpty(item.pullRequest) || PublishPolicy.PendingComment(item))
                && Homes.Any(h => String.Equals(item.path, Path.Combine(h, "work", item.id, "result"), StringComparison.OrdinalIgnoreCase))
                && System.Text.RegularExpressions.Regex.IsMatch(item.reviewedTree, @"\A[a-f0-9]{40,64}\z"),
                "仅可重试本项目已核验且发布中断的任务");
            Json.Require(Processes.Git(project, shutdown.Token, "rev-parse", "--path-format=absolute", "--git-common-dir") ==
                Processes.Git(item.path, shutdown.Token, "rev-parse", "--path-format=absolute", "--git-common-dir"), "结果工作树不属于此项目");
            stop = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
            item.status = "running";
            item.publication = "正在重新核对已审核的工作树";
            item.ended = null;
            current = item;
            job = Task.Run(() => {
                var status = "failed";
                string result;
                try
                {
                    result = new Publication(item, gate, stop.Token).Send(() => {
                        if (item.products.Count != 0) return;
                        var copy = item.ForPolling();
                        Recovery.ArchiveBeforePublish(home, copy);
                        lock (gate) item.products = copy.products;
                    });
                    status = String.IsNullOrEmpty(item.pullRequest) ? "failed" : "done";
                }
                catch (OperationCanceledException) { status = "stopped"; result = "已停止发布"; }
                catch (Exception ex) { result = "发布未完成 · " + Json.Clip(ex.Message, 800); }
                lock (gate)
                {
                    item.status = status;
                    item.ended = DateTime.Now.ToString("o");
                    item.publication = result;
                    if (!item.publishedWithIssues) item.outcome = item.steps.Where(s => s.phase == "finish").Select(s => s.result).LastOrDefault() ?? result;
                    item.log.Insert(0, new Entry { actor = "调度器", text = result });
                    var path = Path.Combine(history, item.id + ".json");
                    try { Json.Save(path, item); }
                    catch (Exception ex) { path = null; warning = "发布结果保存失败 · " + ex.Message; }
                    records.RemoveAll(r => r.Id == item.id);
                    records.Insert(0, new HistoryRecord(item, path));
                    if (records.Count > 30) records.RemoveAt(30);
                    stop.Dispose();
                    stop = null;
                }
            });
        }

        object Manage(string route, Map request)
        {
            lock (gate)
            {
                Json.Require(!Busy && project != "" && request.Str("repo") == project, "请等待任务结束并确认当前项目");
                managing = true;
            }
            try
            {
                int removed = 0;
                var issues = new List<string>();
                if (route == "/storage-clean")
                {
                    var chosen = request.Get("keys") as System.Collections.IList;
                    Json.Require(chosen != null && chosen.Count > 0 && chosen.Count <= preview.Count, "请先选择要清理的项目");
                    var items = preview.Where(p => chosen.Contains(p.key) && (p.removable || p.generated > 0)
                        && p.project == project).ToArray();
                    Json.Require(items.Length == chosen.Count, "清单已经过期，请重新扫描");
                    preview.Clear();
                    foreach (var item in items)
                    {
                        try { if (WorktreeStorage.Clean(item, Object.Equals(request.Get("trees"), true))) removed++; }
                        catch (Exception ex) { issues.Add(item.name + " · " + Json.Clip(ex.Message, 150)); }
                    }
                }
                preview = WorktreeStorage.Scan(Homes, project);
                return new { entries = preview, removed, issues };
            }
            finally { lock (gate) managing = false; }
        }

        public string Handle(string route, string body)
        {
            if (route.StartsWith("/plugin-", StringComparison.Ordinal)) return PluginRequest(route, body);
            if (route == "/storage-scan" || route == "/storage-clean")
                return Json.Encode(Manage(route, Json.Read<Map>(body)));
            if (route == "/storage-browse")
                return Json.Encode(new { path = ProjectDirectory.Browse("", true) });
            if (route == "/conversations" || route == "/conversation")
            {
                string path;
                ProjectConversations source;
                var data = Json.Read<Map>(body);
                lock (gate)
                {
                    Json.Require(!String.IsNullOrEmpty(project) && data.Str("repo") == project, "项目已切换，请重新打开会话列表");
                    path = project;
                    source = conversations;
                }
                // Reading Codex history never holds the scheduling lock or submits a turn.
                object result = route == "/conversations" ? source.List(path, shutdown.Token) :
                    source.Read(path, data.Str("id"), data.Str("cursor"), shutdown.Token);
                lock (gate)
                {
                    Json.Require(source == conversations && project == path, "项目已切换，已丢弃旧会话");
                    return Json.Encode(result);
                }
            }
            if (route == "/browse")
            {
                string initial;
                lock (gate) initial = project;
                return Json.Encode(new { repo = ProjectDirectory.Browse(initial) });
            }
            if (route == "/project" || route == "/verify" || route == "/initialize" || route == "/install-environment")
            {
                string requested;
                var data = Json.Read<Map>(body);
                lock (gate)
                {
                    requested = route == "/verify" ? project : data.Str("repo");
                    if (route == "/install-environment")
                    {
                        Json.Require(!String.IsNullOrEmpty(project) && requested == project, "默认项目已变更，请重新验证");
                        Json.Require(Object.Equals(data.Get("trusted"), true), "请先确认信任当前项目，再下载安装环境");
                    }
                }
                var path = ProjectDirectory.Verify(requested, shutdown.Token);
                lock (gate)
                {
                    if (route == "/project")
                    {
                        Json.Require(!Busy, "任务执行期间不可切换默认项目");
                        Json.Require(pinned == null || String.Equals(pinned, path, StringComparison.OrdinalIgnoreCase),
                            "此窗口已绑定项目，请通过其他项目入口或主程序打开");
                        conversations = new ProjectConversations(memory.Low);
                        Json.Save(projectFile, new { repo = path });
                        project = path;
                        preview.Clear();
                        setup = new ProjectEnvironment(home, project, gate);
                        ScanProject();
                        if (Object.Equals(data.Get("initialize"), true) && setup.State.status != "ready") InitializeProject();
                    }
                    else
                    {
                        Json.Require(requested == project, "默认项目已变更，请重新验证");
                        if (route == "/initialize") InitializeProject(Object.Equals(data.Get("reuse"), true));
                        if (route == "/install-environment") InitializeProject(false, true, Object.Equals(data.Get("npmMirror"), true));
                    }
                }
                return Json.Encode(new { repo = path });
            }
            if (route == "/provider" || route == "/test-provider" || route == "/forget-provider" || route == "/list-models")
            {
                var request = Json.Read<Map>(body);
                var provider = Provider.Find(request.Str("id"));
                if (route == "/list-models") request["model"] = "discovery";
                ProviderConfig config;
                lock (gate)
                {
                    Json.Require(!Busy, "任务执行期间不可调整模型服务");
                    config = route == "/forget-provider" ? provider.Default() : providers.Prepare(provider, request);
                    if (route != "/test-provider" && route != "/list-models")
                    {
                        providers.Save(provider, config);
                        return "{}";
                    }
                }
                if (route == "/list-models") return Json.Encode(ModelApi.Models(provider, config, shutdown.Token));
                return Json.Encode(ModelApi.Test(provider, config, shutdown.Token, totals => {
                    lock (gate) ledger.Test(provider, config, totals);
                }));
            }
            lock (gate)
            {
                switch (route)
                {
                    case "/storage-save":
                        Json.Require(Storage.Current != null && !Busy, "任务完成后可在正式窗口更改目录");
                        var settings = Json.Read<Map>(body);
                        Storage.Current.Save(settings.Str("path"), project, Object.Equals(settings.Get("automatic"), true));
                        break;
                    case "/state":
                        var storage = Storage.Current;
                        var compact = memory.Low && current != null && Object.Equals(Json.Read<Map>(body).Get("compact"), true);
                        return Json.Encode(new { team, plugins = plugins.Values.Select(p => p.Info).ToArray(),
                            skill = skill == null ? null : new { skill.name, skill.enabled },
                            env, storage = storage == null ? null : new { root = storage.Root, options = storage.Options }, managing, current = compact ? current.ForPolling() : current, warning, setup = setup.State, busy = Busy, home, project, providers = providers.Views(),
                            pinned = pinned != null, scan, scanning, scanError, cacheVerified, lastInstall = setup.LastInstall, drafts = drafts.Select(d => new { d.id, d.repo, d.reader, d.saved, d.parentId, adjustment = Json.Clip(d.adjustment ?? "", 160), task = Json.Clip(d.task, 160) }),
                            performance = memory.Snapshot(team.parallel), usage = ledger.Summary(project), history = records.Select(r => r.Brief) });
                    case "/performance":
                        Json.Require(!Busy, "任务或初始化完成后才能更改内存模式");
                        memory.Save(Json.Read<Map>(body).Str("mode"));
                        conversations = new ProjectConversations(memory.Low);
                        break;
                    case "/profile-usage":
                        Json.Require(pinned == null, "请在默认窗口汇总各工作区用量");
                        return Json.Encode(ledger.AllProfiles());
                    case "/scan":
                        Json.Require(!String.IsNullOrEmpty(project), "请先选择项目文件夹");
                        ScanProject();
                        break;
                    case "/draft": DraftAction(Json.Read<Map>(body), false); break;
                    case "/discard": DraftAction(Json.Read<Map>(body), true); break;
                    case "/read-draft":
                        var draftId = Json.Read<Map>(body).Str("id");
                        return Json.Encode(drafts.Single(d => d.id == draftId));
                    case "/patch":
                        var patch = Json.Read<Map>(body);
                        return Json.Encode(Recovery.Preview(home, Previous(patch.Str("id")), patch.Str("key")));
                    case "/continuation":
                        return Json.Encode(Previous(Json.Read<Map>(body).Str("id")));
                    case "/history":
                        var id = Json.Read<Map>(body).Str("id");
                        var record = FindRecord(id);
                        var past = record.Read();
                        Json.Require(pinned == null || past.repo == pinned, "任务不属于当前项目");
                        return Json.Encode(past.repo == project && Recovery.Eligible(past) ? record.WithProducts(home, project) : past);
                    case "/replies":
                        var query = Json.Read<Map>(body);
                        var runId = query.Str("id");
                        var item = current != null && current.id == runId ? current : FindRecord(runId).Read();
                        int index;
                        Json.Require(item != null && (pinned == null || item.repo == pinned), "任务不存在或已切换项目");
                        Json.Require(Int32.TryParse(Convert.ToString(query.Get("step")), out index), "无效的任务阶段");
                        return Json.Encode(replies.Read(item, index));
                    case "/skill-preview":
                    case "/skill-install":
                        Json.Require(pinned != null && !Busy, "请在绑定项目的空闲窗口导入技能包");
                        var candidate = ProjectSkill.Create(team, body);
                        if (route == "/skill-preview") return Json.Encode(candidate);
                        SaveSkill(candidate);
                        break;
                    case "/skill-toggle":
                        Json.Require(pinned != null && !Busy && skill != null, "当前无法切换项目技能包");
                        SaveSkill(new ProjectSkill { name = skill.name, team = skill.team, enabled = !skill.enabled });
                        break;
                    case "/config":
                        Json.Require(!Busy, "请等待本轮任务结束后再改动团队");
                        var fresh = Json.Read<Team>(body);
                        fresh.Validate();
                        if (skill != null && skill.enabled)
                            SaveSkill(new ProjectSkill { name = skill.name, enabled = true, team = fresh });
                        else
                        {
                            Json.Save(config, fresh);
                            team = fresh;
                        }
                        break;
                    case "/retry-publish": RetryPublish(Json.Read<Map>(body).Str("id")); break;
                    case "/start": Start(Json.Read<Map>(body)); break;
                    case "/stop":
                        var cancellation = Json.Read<Map>(body);
                        if (Object.Equals(cancellation.Get("automatic"), true))
                            Json.Require(cancellation.Str("repo") == project && setup.Running && setup.State.automatic, "安装已结束或项目已变更");
                        if (stop != null) stop.Cancel();
                        break;
                    case "/check": Probe(); break;
                    default: throw new InvalidOperationException("请求地址无效");
                }
                return "{}";
            }
        }

        public void Dispose()
        {
            shutdown.Cancel();
            if (pluginTimer != null) pluginTimer.Dispose();
            if (job != null) job.Wait(5000);
        }
    }
}
