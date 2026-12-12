using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace AgentDeck
{
    sealed class ConsoleHost : IDisposable
    {
        readonly object gate = new object();
        readonly string home, config, history;
        readonly CancellationTokenSource shutdown = new CancellationTokenSource();
        readonly List<Run> records = new List<Run>();
        CancellationTokenSource stop;
        Team team;
        ProjectEnvironment setup;
        readonly string projectFile;
        readonly LocalProviders providers;
        string project;
        Diagnostics env;
        Run current;
        Task job;
        string warning;
        public bool Busy { get { lock (gate) return stop != null; } }

        public ConsoleHost(string root, string initialProject = "")
        {
            home = root;
            config = Path.Combine(home, "team.json");
            history = Path.Combine(home, "history");
            Directory.CreateDirectory(history);
            team = File.Exists(config) ? Json.Read<Team>(File.ReadAllText(config)) : Team.Default();
            team.Validate();
            foreach (var path in Directory.GetFiles(history, "*.json").OrderByDescending(x => x).Take(30))
            {
                try { records.Add(Json.Read<Run>(File.ReadAllText(path))); }
                catch (Exception ex) { warning = "部分历史无法读取 · " + ex.Message; }
            }
            current = records.FirstOrDefault();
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
            Probe();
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

        void InitializeProject(bool reuse = false)
        {
            Json.Require(!Busy && env.ready, "请等待当前任务结束，并确认 Codex 已连接");
            var a = team.initializer;
            if (!reuse && a.provider != "codex") LocalProviders.Key(Provider.Find(a.provider), providers.For(a));
            setup.Begin(reuse);
            stop = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
            job = Task.Run(() => {
                try { setup.Initialize(team, providers, stop.Token); }
                finally { lock (gate) { stop.Dispose(); stop = null; } }
            });
        }

        void Start(Map request)
        {
            Json.Require(stop == null, "已有任务正在执行");
            Json.Require(env.ready, "请先完成环境检查");
            Json.Require(request.Str("repo") == "" || request.Str("repo") == project, "默认项目已变更，请重新验证");
            var repo = ProjectDirectory.Verify(project, shutdown.Token);
            Json.Require(setup.State.status == "idle" || setup.State.status == "ready", "项目环境尚未就绪，请前往配置与迁移重新初始化");
            providers.Verify(team);
            string task = request.Str("task").Trim();
            Json.Require(task.Length > 0 && task.Length <= 16000, "请输入 1 至 16000 字的任务描述");
            current = new Run { repo = Path.GetFullPath(repo), task = task };
            stop = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
            var scheduler = new Scheduler(team, current, gate, stop, Path.Combine(home, "work"), providers, setup);
            job = Task.Run(() => {
                scheduler.Execute();
                lock (gate)
                {
                    records.Insert(0, current);
                    if (records.Count > 30) records.RemoveAt(30);
                    try { Json.Save(Path.Combine(history, current.id + ".json"), current); }
                    catch (Exception ex) { warning = "记录保存失败 · " + ex.Message; }
                    stop.Dispose();
                    stop = null;
                }
            });
        }

        public string Handle(string route, string body)
        {
            if (route == "/browse")
            {
                string initial;
                lock (gate) initial = project;
                return Json.Encode(new { repo = ProjectDirectory.Browse(initial) });
            }
            if (route == "/project" || route == "/verify" || route == "/initialize")
            {
                string requested;
                var data = Json.Read<Map>(body);
                lock (gate) requested = route == "/verify" ? project : data.Str("repo");
                var path = ProjectDirectory.Verify(requested, shutdown.Token);
                lock (gate)
                {
                    if (route == "/project")
                    {
                        Json.Require(!Busy, "任务执行期间不可切换默认项目");
                        Json.Save(projectFile, new { repo = path });
                        project = path;
                        setup = new ProjectEnvironment(home, project, gate);
                        if (Object.Equals(data.Get("initialize"), true) && setup.State.status != "ready") InitializeProject();
                    }
                    else
                    {
                        Json.Require(requested == project, "默认项目已变更，请重新验证");
                        if (route == "/initialize") InitializeProject(Object.Equals(data.Get("reuse"), true));
                    }
                }
                return Json.Encode(new { repo = path });
            }
            if (route == "/provider" || route == "/test-provider" || route == "/forget-provider")
            {
                var request = Json.Read<Map>(body);
                var provider = Provider.Find(request.Str("id"));
                ProviderConfig config;
                lock (gate)
                {
                    Json.Require(!Busy, "任务执行期间不可调整模型服务");
                    config = route == "/forget-provider" ? provider.Default() : providers.Prepare(provider, request);
                    if (route != "/test-provider")
                    {
                        providers.Save(provider, config);
                        return "{}";
                    }
                }
                return Json.Encode(ModelApi.Test(provider, config, shutdown.Token));
            }
            lock (gate)
            {
                switch (route)
                {
                    case "/state":
                        return Json.Encode(new { team, env, current, warning, setup = setup.State, busy = Busy, home, project, providers = providers.Views(),
                            history = records.Select(r => r.Brief()) });
                    case "/history":
                        var id = Json.Read<Map>(body).Str("id");
                        return Json.Encode(records.Single(r => r.id == id));
                    case "/config":
                        Json.Require(!Busy, "请等待本轮任务结束后再改动团队");
                        var fresh = Json.Read<Team>(body);
                        fresh.Validate();
                        Json.Save(config, fresh);
                        team = fresh;
                        break;
                    case "/start": Start(Json.Read<Map>(body)); break;
                    case "/stop": if (stop != null) stop.Cancel(); break;
                    case "/check": Probe(); break;
                    default: throw new InvalidOperationException("请求地址无效");
                }
                return "{}";
            }
        }

        public void Dispose()
        {
            shutdown.Cancel();
            if (job != null) job.Wait(5000);
        }
    }
}
