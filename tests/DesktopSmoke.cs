using System;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Web.Script.Serialization;

// This test loads the built EXE and drives the same WebView2 control used by its desktop window.
// No hooks, automation ports or fixture code are included in the release.
class DesktopSmoke
{
    const BindingFlags Internal = BindingFlags.Static | BindingFlags.NonPublic;
    static dynamic view;
    static string output;
    static readonly JavaScriptSerializer serializer = new JavaScriptSerializer();

    static async Task<string> Eval(string expression)
    {
        Task<string> script = view.CoreWebView2.ExecuteScriptAsync(expression);
        return await script;
    }

    static async Task Expect(string condition)
    {
        int attempts = view.CoreWebView2 == null ? 330 : 120;
        for (int i = 0; i < attempts; ++i)
        {
            if (view.CoreWebView2 != null && await Eval("Boolean(" + condition + ")") == "true") return;
            await Task.Delay(140);
        }
        if (view.CoreWebView2 == null) throw new Exception("WebView2 did not finish starting before the deadline");
        throw new Exception(condition + " not met: " + await Eval("(dialog.open?dialog:document.body).innerText.slice(0,350)"));
    }

    static Task<string> Click(string id)
    {
        return Eval("document.querySelector('[data-do=\"" + id + "\"]').click()");
    }

    static async Task Capture(string name)
    {
        await Task.Delay(250);
        var type = ((object)view.CoreWebView2).GetType().Assembly.GetType("Microsoft.Web.WebView2.Core.CoreWebView2CapturePreviewImageFormat");
        dynamic png = Enum.Parse(type, "Png");
        using (var file = File.Create(Path.Combine(output, name + ".png")))
        {
            Task capture = view.CoreWebView2.CapturePreviewAsync(png, file);
            await capture;
        }
    }

    static async Task Test(string home, string project)
    {
        await Expect("document.querySelector('.graph') && typeof state==='object' && state!==null");
        await Expect("!state.env.checking");
        await Expect("state.env.ready && state.env.sandbox && state.project==='' && state.usage.all.total.tokens===0");
        await Expect("[...document.querySelectorAll('nav button')].map(el=>el.textContent.trim()).join('|')==='总览|Agent 管理|模型中心|任务管理|配置与迁移|Token 用量'");
        await Expect("document.querySelectorAll('.people button').length===7 && document.querySelector('.connection').innerText.includes('Codex 已连接')");
        await Expect("document.querySelectorAll('.node').length===7 && document.querySelector('.graph').innerText.includes('整合验收') && getComputedStyle(document.querySelector('.brand'),'::after').content.includes('AP') && document.querySelector('.brand').textContent.trim()==='Agent Producer' && document.title.startsWith('Agent Producer')");
        await Expect("location.origin==='https://agentdeck.invalid' && !dialog.open");
        Console.WriteLine("PASS EXE assets, virtual origin, six roles, local integration check, Codex handshake");
        Console.WriteLine("Brand height, content and container widths: " + await Eval("((el)=>[el.offsetHeight,el.scrollWidth,el.clientWidth])(document.querySelector('.brand'))"));
        await Expect("document.querySelector('.brand').offsetHeight<=36 && document.querySelector('.brand').scrollWidth<=document.querySelector('.brand').clientWidth");
        await Capture("desktop");
        Form window = view.FindForm();
        var originalSize = window.ClientSize;
        foreach (var size in new[] { new Size(1140,740), new Size(820,620) })
        {
            window.ClientSize = size;
            await Expect("window.innerWidth===" + size.Width + " && document.documentElement.scrollWidth <= document.documentElement.clientWidth && document.querySelector('.connection').getBoundingClientRect().bottom<=innerHeight && document.querySelector('.people').offsetHeight>0");
        }
        window.ClientSize = originalSize;
        await Expect("window.innerWidth===" + originalSize.Width);
        Console.WriteLine("PASS compact and narrow window layouts");
        await Click("nav:models");
        await Expect("document.querySelectorAll('.source').length===7");
        await Capture("desktop-models");
        await Click("provider:local");
        await Expect("dialog.open && document.querySelector('#list-models') && !document.querySelector('[name=key]').required");
        await Eval("document.querySelectorAll('[data-preset]')[1].click()");
        await Expect("document.querySelector('[name=address]').value==='http://127.0.0.1:1234/v1'");
        await Capture("desktop-local");
        await Eval("document.querySelector('#default-model').value='fixture:ui';document.querySelector('#connection-form').requestSubmit()");
        await Expect("!dialog.open && document.querySelector('[data-do=\\\"apply-team:local\\\"]')");
        await Click("apply-team:local");
        await Eval("document.querySelector('#apply-team-form').requestSubmit()");
        await Expect("!dialog.open && state.team.agents.every(a=>a.provider==='local') && state.team.initializer.provider==='local'");
        await Click("apply-team:codex");
        await Eval("document.querySelector('#apply-team-form').requestSubmit()");
        await Expect("!dialog.open && state.team.agents.every(a=>a.provider==='codex')");
        Console.WriteLine("PASS local presets, keyless settings and full team routing");
        await Click("provider:claude");
        await Expect("dialog.open && document.querySelector('[name=key]').type==='password'");
        await Click("cancel");
        await Click("nav:team");
        await Click("agent:web");
        await Eval("document.querySelector('[name=name]').value='交互设计';document.querySelector('[name=budget]').value='45678';document.querySelector('#member').requestSubmit()");
        await Expect("!dialog.open && document.querySelector('.people').innerText.includes('交互设计') && state.team.agents.find(a=>a.id==='web').budget===45678");
        if (!File.ReadAllText(Path.Combine(home,"team.json")).Contains("45678")) throw new Exception("Save failed");
        Console.WriteLine("PASS provider settings and persistent team POST");
        await Click("nav:settings");
        await Expect("state.performance.mode==='auto' && state.performance.physicalMiB>0");
        await Click("memory:low");
        await Expect("state.performance.low && state.performance.mode==='low' && state.performance.parallel===1 && state.team.parallel===3");
        await Expect("document.querySelector('#memory-panel').innerText.includes('逐个执行')");
        if (view.CoreWebView2.MemoryUsageTargetLevel.ToString() != "Low") throw new Exception("WebView2 target is not Low");
        await Capture("desktop-memory");
        await Click("memory:standard");
        await Expect("!state.performance.low && state.performance.parallel===3");
        if (view.CoreWebView2.MemoryUsageTargetLevel.ToString() != "Normal") throw new Exception("WebView2 target not restored");
        await Click("memory:auto");
        await Expect("state.performance.mode==='auto'");
        Console.WriteLine("PASS memory selector, WebView2 low and normal targets, preserved parallelism");
        await Click("project");
        await Expect("document.querySelector('#project-form').innerText.includes('检查环境')");
        await Capture("desktop-import");
        await Eval("document.querySelector('[name=repo]').value=" + serializer.Serialize(project) + ";document.querySelector('#project-form').requestSubmit()");
        await Expect("!dialog.open && state.project===" + serializer.Serialize(project));
        await Expect("document.querySelector('.setup') && state.team.initializer.role==='initializer'");
        await Expect("state.scan && state.scan.items.some(x=>x.name==='Git') && state.scan.items.some(x=>x.name==='C# 编译器')");
        await Expect("state.setup.status==='idle' && !state.busy && state.usage.all.total.tokens===0");
        await Capture("desktop-setup");
        await Click("setup-agent");
        await Expect("dialog.open && document.querySelector('#member [name=name]').value==='项目初始化'");
        await Click("cancel");
        await Eval("location.reload()");
        await Task.Delay(500);
        await Expect("document.querySelector('.graph') && state.team.agents.find(a=>a.id==='web').budget===45678");
        await Click("task");
        await Expect("document.querySelector('#repo-result.ready') && !document.querySelector('#launch-button').disabled");
        await Expect("document.querySelector('[name=repo]').type==='hidden'");
        await Capture("desktop-task");
        await Eval("const launch=document.querySelector('#launch');launch.elements.reader.value='web';launch.elements.task.value='检查项目结构与构建条件，列出需要补齐的测试。';launch.requestSubmit(launch.querySelector('[value=draft]'))");
        await Expect("!dialog.open && state.drafts.length===1 && view==='history'");
        await Capture("desktop-drafts");
        await Eval("document.querySelector('.draft-row .record').click()");
        await Expect("document.querySelector('#launch').elements.reader.value==='web'");
        await Click("cancel");
        await Click("nav:usage");
        await Expect("state.usage.all.total.tokens===0 && document.querySelectorAll('.token-table').length===2");
        await Click("scope:project");
        await Expect("meterScope==='project'");
        await Capture("desktop-usage");
        Console.WriteLine("PASS auto scan, draft, reader, usage and project filter");
        await Eval("window.__denied=false;fetch('/state',{method:'POST',body:'{}'}).then(r=>window.__denied=r.status===403)");
        await Expect("window.__denied");
        await Eval("window.__blocked=false;fetch('https://example.invalid/').catch(()=>window.__blocked=true)");
        await Expect("window.__blocked");
        Console.WriteLine("PASS project, reload, task verification, unauthorized and external request rejection");
    }

    static async Task Fixture(string project)
    {
        // Do not submit if the test CLI or project is not the one created by desktop.ps1.
        await Expect("typeof state==='object' && state.env.ready && state.env.models.join(',')==='fixture'");
        await Click("project");
        await Eval("document.querySelector('[name=repo]').value=" + serializer.Serialize(project) + ";document.querySelector('#project-form').requestSubmit()");
        await Expect("state.scan && state.scan.git && state.scan.items.some(x=>x.name==='前端依赖'&&x.status==='warn')");
        await Expect("state.project===" + serializer.Serialize(project) + " && state.usage.all.total.tokens===0");
        await Capture("desktop-check-sample");
        await Eval("document.querySelector('[name=spacing]').value=0;document.querySelector('#limits').requestSubmit()");
        await Expect("state.team.spacing===0");
        await Click("task");
        await Expect("document.querySelector('#repo-result.ready') && !document.querySelector('#launch-button').disabled");
        await Eval("document.querySelector('#launch textarea').value='离线验收 · 检查项目结构'; document.querySelector('#launch [value=draft]').click()");
        await Expect("view==='history' && state.drafts.length===1");
        await Eval("document.querySelector('.draft-row .record').click()");
        await Expect("document.querySelector('#repo-result.ready') && !document.querySelector('#launch-button').disabled");
        await Eval("document.querySelector('#launch-button').click()");
        await Expect("state.current && !state.busy && state.current.status==='done' && !state.drafts.length && state.history.length===1");
        await Click("nav:usage");
        await Expect("state.usage.all.total.tokens===300 && state.usage.all.total.input===240 && state.usage.all.total.output===60 && state.usage.all.total.cached===24");
        await Expect("document.querySelector('.token-metrics b').textContent==='300' && document.querySelector('.token-table').innerText.includes('任务总管')");
        await Capture("desktop-usage-sample");
        await Click("profile-usage");
        await Expect("dialog.open && document.querySelector('#meter-result b').textContent==='300'");
        await Click("cancel");
        await Click("nav:history");
        await Eval("document.querySelector('.record').click()");
        await Expect("document.querySelector('.report') && document.querySelectorAll('.report details').length===7 && state.current.checkedTree===state.current.reviewedTree");
        await Capture("desktop-run-sample");
        Console.WriteLine("PASS offline fixture UI: scan warning, draft to launch, seven phases, 300 tokens, result report");
        await Click("reply:2");
        await Expect("dialog.open && document.querySelectorAll('#reply-form .progress p').length===1 && document.querySelector('.answer p').textContent.includes('offline fixture dev-')");
        await Expect("dialog.innerText.includes('离线验收') && dialog.innerText.includes('本次分工') && !dialog.textContent.includes('wrong turn')");
        await Click("reply-sync");
        await Expect("!document.querySelector('#reply-form').loading && document.querySelectorAll('.answer').length===1");
        await Click("cancel");
        await Click("lead");
        await Expect("document.querySelector('#repo-result.ready') && !document.querySelector('#launch-button').disabled");
        await Expect("document.querySelector('#launch').elements.reader.value==='@lead' && !document.querySelector('#launch').elements.allowDevelopment.checked");
        await Eval("document.querySelector('#launch textarea').value='请分别检查空状态提示与接口异常响应，再给出修复建议。\\n离线验收 · LEAD_CONSULT'");
        await Capture("desktop-lead-sample");
        await Eval("document.querySelector('#launch-button').click()");
        await Expect("!dialog.open && !state.busy && state.history.length===2 && state.current.status==='done' && state.current.steps.map(s=>s.phase).join(',')==='route,consult,consult,synthesis'");
        await Expect("document.querySelector('.latest-reply p').textContent.includes('前端与接口已完成只读核对')");
        await Capture("desktop-summary-sample");
        await Eval("document.querySelector('.record').click()");
        await Expect("selected && selected.reader==='@lead' && document.querySelectorAll('.report .step-link').length===4");
        await Click("reply:3");
        await Expect("dialog.open && document.querySelector('.answer p').textContent.includes('前端与接口已完成只读核对') && document.querySelectorAll('#reply-form .progress p').length===1");
        await Eval("document.querySelector('#reply-form .progress').open=true");
        await Capture("desktop-reply-sample");
        await Click("cancel");
        await Click("reply:1");
        await Expect("dialog.open && document.querySelector('#reply-form .assignment') && document.querySelector('#reply-form .answer')");
        await Capture("desktop-child-sample");
        await Click("cancel");
        await Expect("state.usage.all.total.tokens===500 && !state.current.allowDevelopment");
        Console.WriteLine("PASS history body, original question, deduplication, lead consult, worker and final replies, unchanged usage on read");

        await Click("task");
        await Expect("document.querySelector('#repo-result.ready') && !document.querySelector('#launch-button').disabled");
        await Eval("$('launch').elements.task.value='离线验收 · 为项目列表增加空状态提示，并补充接口异常测试。 REJECT'; $('launch-button').click()");
        await Expect("!dialog.open && !state.busy && state.history.length===3 && state.current.status==='blocked'");
        await Click("filter:attention");
        await Eval("document.querySelector('.record').click()");
        await Expect("selected && selected.status==='blocked' && selected.products[0].count===2");
        await Eval("document.querySelector('.recovery details').open=true");
        await Capture("desktop-review-recovery");
        await Click("patch:result");
        await Expect("dialog.open && document.querySelector('#patch-form .add').textContent.includes('dev-1.txt')");
        await Capture("desktop-recovery-diff");
        await Click("cancel");
        await Eval("document.querySelector('.recovery button').click()");
        await Expect("document.querySelector('#repo-result.ready') && $('launch').elements.inherited.value==='result'");
        await Eval("$('launch').elements.adjustment.value='保留已完成的两个文件，按照审核意见修复接口超时的提示，并重新执行回归测试。';");
        Console.WriteLine("Source selection " + await Eval("[$('task-source')?.value,selected?.id,$('launch').elements.autoPublish?.checked,document.querySelector('.revision pre')?.textContent.slice(0,85)]"));
        await Expect("$('task-source').value===selected.id && $('launch').elements.autoPublish.checked && document.querySelector('.revision pre').textContent.includes('fixture rejected')");
        await Capture("desktop-refine");
        await Capture("desktop-source-publish");
        await Eval("$('launch').querySelector('[value=draft]').click()");
        await Expect("!dialog.open && state.drafts.length===1 && state.drafts[0].parentId===state.current.id");
        await Eval("document.querySelector('.draft-row .record').click()");
        await Expect("document.querySelector('#repo-result.ready') && $('launch').elements.adjustment.value.includes('接口超时') && $('launch').elements.inherited.value==='result'");
        await Eval("$('launch').elements.adjustment.value+=' FIX_REVIEW'; $('launch-button').click()");
        await Expect("!dialog.open && !state.busy && state.history.length===4 && state.current.status==='done' && state.current.parentId===state.history[1].id && !state.drafts.length");
        await Expect("state.usage.all.total.tokens===1100 && state.history[1].status==='blocked'");
        Console.WriteLine("PASS blocked review, preserved files, supplement draft, new run and independent usage");
        await Click("nav:settings");
        await Click("storage-edit");
        await Expect("document.querySelector('#storage-form [name=automatic]').checked");
        await Capture("desktop-storage-settings");
        await Click("cancel");
        await Click("storage-scan");
        await Expect("document.querySelectorAll('#disk-form .disk-item').length>=4");
        await Eval("document.querySelector('#disk-trees').click()");
        await Click("disk-all");
        await Expect("document.querySelector('#disk-form [name=key]:checked') && !document.querySelector('#disk-submit').disabled && document.querySelector('.disk-list').scrollWidth<=document.querySelector('.disk-list').clientWidth");
        await Capture("desktop-storage-cleanup");
        await Click("cancel");
        Console.WriteLine("PASS storage location and cleanup preview");
    }

    // Keep Git local and supply an offline publication through the normal host
    // loader. All buttons, dialogs and package writes run through desktop APIs.
    static async Task PluginCenter(object host, string project, string example)
    {
        var asm = host.GetType().Assembly;
        var git = asm.GetType("AgentDeck.Processes").GetMethod("Git");
        git.Invoke(null, new object[] {project, System.Threading.CancellationToken.None,
            new[] {"remote","add","origin","https://github.com/example/team-tools.git"}});
        var updated = serializer.Deserialize<System.Collections.Generic.Dictionary<string,object>>(File.ReadAllText(example));
        updated["release"] = "1.1.0";
        updated["description"] = "支持在项目验收清单里添加、保存和勾选交付检查项。";
        var fixture = serializer.Serialize(updated);
        Func<string,string,System.Threading.CancellationToken,string> fetch = (repo, id, stop) => {
            if (repo != "example/team-tools" || id != "review-notes") throw new Exception("Unexpected source");
            return fixture;
        };
        host.GetType().GetField("PluginFetch", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(host, fetch);
        await Click("nav:plugins");
        await Expect("document.querySelector('#plugin-center')");
        await Click("plugin-subscribe:review-notes");
        await Expect("dialog.open && dialog.innerText.includes('example/team-tools')");
        await Eval("document.querySelector('#plugin-confirm').requestSubmit()");
        await Expect("state.plugins[0].available?.release==='1.1.0' && !pluginPending.size && document.querySelector('.update-count')");
        await Eval("document.activeElement.blur()");
        await Capture("desktop-plugin-center");
        await Click("plugin-upgrade:review-notes");
        await Expect("state.plugins[0].release==='1.1.0' && !pluginPending.size && !state.plugins[0].available");
        await Eval("if(dialog.open)dialog.close()");
        await Click("plugin-auto:review-notes");
        await Expect("!state.plugins[0].autoCheck && !pluginPending.size");
        await Eval("if(dialog.open)dialog.close()");
        await Capture("desktop-plugin-upgraded");
        await Click("plugin-rollback:review-notes");
        await Expect("dialog.open && document.querySelector('#plugin-confirm')");
        await Eval("document.querySelector('#plugin-confirm').requestSubmit()");
        await Expect("state.plugins[0].release!=='1.1.0' && !pluginPending.size && state.plugins[0].previous?.release==='1.1.0'");
        await Eval("if(dialog.open)dialog.close()");
        await Click("plugin-refresh:review-notes");
        await Expect("state.plugins[0].available?.release==='1.1.0' && !pluginPending.size");
        updated["release"] = "1.2.0";
        updated["capabilities"] = new[] {"storage","copy"};
        fixture = serializer.Serialize(updated);
        await Click("plugin-refresh:review-notes");
        await Expect("state.plugins[0].available?.release==='1.2.0' && !pluginPending.size");
        await Click("plugin-upgrade:review-notes");
        await Expect("dialog.open && dialog.innerText.includes('剪贴板') && state.plugins[0].release!=='1.2.0'");
        await Click("cancel");
        await Expect("!dialog.open && state.plugins[0].release!=='1.2.0'");
        await Click("plugin-upgrade:review-notes");
        await Expect("dialog.open && document.querySelector('#plugin-confirm')");
        await Eval("document.querySelector('#plugin-confirm').requestSubmit()");
        await Expect("state.plugins[0].release==='1.2.0' && !pluginPending.size");
        Console.WriteLine("PASS desktop plugin center: origin, auto switch, one-click upgrade, rollback, recheck and permission consent");
    }

    static async Task PluginPanel(string file, string shot)
    {
        var example = File.ReadAllText(file);
        var pack = serializer.Deserialize<System.Collections.Generic.Dictionary<string,object>>(example);
        string id = (string)pack["id"];
        await Click("nav:settings");
        await Expect("state.pinned && document.querySelector('#plugin-file')");
        await Eval("window.rpcTest=[];window.rpcCall=pluginCall;pluginCall=async (p,m,d)=>{const v=await window.rpcCall(p,m,d);window.rpcTest.push(m);return v}");
        await Eval("(()=>{const dt=new DataTransfer(),el=document.querySelector('#plugin-file');" +
            "dt.items.add(new File([" + serializer.Serialize(example) + "],'example.applugin.json'));el.files=dt.files;el.dispatchEvent(new Event('change',{bubbles:true}))})()");
        await Expect("dialog.open && document.querySelector('#plugin-preview')");
        await Eval("document.querySelector('#plugin-preview').requestSubmit()");
        await Expect("!dialog.open && state.plugins.length && document.querySelector('#plugin-frame') && window.rpcTest.includes('load')");
        await Expect("document.querySelector('#plugin-frame').contentDocument===null");
        if(id=="bridge-check") await Expect("window.rpcTest.includes('attach') && window.rpcTest.includes('extract') && window.rpcTest.includes('save')");
        await Task.Delay(600);
        await Capture(shot);
        await Eval("window.testFrame=document.querySelector('#plugin-frame');sync(true)");
        await Expect("window.testFrame.isConnected");
        await Click("nav:settings");
        await Click("plugin-toggle:"+id);
        await Expect("!state.plugins[0].enabled && !document.querySelector('.plugin-tab')");
        await Click("plugin-toggle:"+id);
        await Expect("state.plugins[0].enabled && document.querySelector('.plugin-tab')");
        await Eval("window.rpcTest=[]");
        await Click("plugin-open:"+id);
        await Expect("window.rpcTest.includes('load')");
        Console.WriteLine("PASS sandboxed plugin import, bridge, poll stability, disable, reopen: "+id);
    }

    [STAThread]
    public static int Main(string[] args)
    {
        AppDomain.CurrentDomain.UnhandledException += (s,e)=>Console.Error.WriteLine(e.ExceptionObject);
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
        try { return Run(args); }
        catch (Exception e) {Console.Error.WriteLine(e); return 2;}
    }

    static int Run(string[] args)
    {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        string home = args[1];
        output = args[2];
        Directory.CreateDirectory(output);
        var assembly = Assembly.LoadFrom(args[0]);
        var entry = assembly.GetType("AgentDeck.DesktopApp");
        var loader = entry.GetMethod("PrepareRuntime", Internal).Invoke(null,new object[] { home });
        Console.WriteLine("PASS first launch, profile isolation, embedded SDK");
        int exit = 1;
        using (var store = (IDisposable)assembly.GetType("AgentDeck.Storage").GetMethod("Open").Invoke(null, new object[] { home }))
        using (var host = (IDisposable)Activator.CreateInstance(assembly.GetType("AgentDeck.ConsoleHost"), home, args.Length > 5 ? args[3] : ""))
        using (var window = (Form)Activator.CreateInstance(assembly.GetType("AgentDeck.DesktopWindow"),
            BindingFlags.NonPublic | BindingFlags.Instance, null, new object[] {host, home, loader},null))
        {
            Console.WriteLine("Window constructed");
            view = window.Controls[0];
            window.ShowInTaskbar = false;
            window.StartPosition = FormStartPosition.Manual;
            window.Location = new Point(-3400, 0);
            window.ClientSize = new Size(1400, 940);
            window.Shown += async (s, e) => {
                Console.WriteLine("Checking WebView2 startup");
                try {
                    if (args.Length == 6 && args[4] == "plugin")
                    {
                        host.GetType().GetMethod("PinProject", BindingFlags.NonPublic | BindingFlags.Instance)
                            .Invoke(host, new object[] {args[3]});
                        await Expect("typeof state==='object' && state.env.ready && state.env.models.join(',')==='fixture'");
                        await Eval("sync(true)");
                        await Expect("state.pinned");
                        await PluginPanel(args[5], "desktop-plugin");
                    }
                    else if (args.Length == 5 && args[4] == "fixture")
                    {
                        await Fixture(args[3]);
                        host.GetType().GetMethod("PinProject", BindingFlags.NonPublic | BindingFlags.Instance)
                            .Invoke(host, new object[] { args[3] });
                        await Eval("sync(true)");
                        await Expect("state.pinned && document.querySelector('#skill-file')");
                        var example = File.ReadAllText(Path.Combine(Path.GetDirectoryName(typeof(DesktopSmoke).Assembly.Location),
                            "..", "..", "..", "examples", "project-skill.json"));
                        await Eval("document.querySelector('#limits').scrollIntoView({block:'center'})");
                        await Eval("(()=>{const dt=new DataTransfer(),el=document.querySelector('#skill-file');" +
                            "dt.items.add(new File([" + serializer.Serialize(example) + "],'pack.json'));el.files=dt.files;el.dispatchEvent(new Event('change',{bubbles:true}))})()");
                        await Expect("dialog.open && dialog.innerText.includes('文档编辑') && !state.skill");
                        await Capture("desktop-skill-preview");
                        await Eval("document.querySelector('#skill-preview').requestSubmit()");
                        await Expect("!dialog.open && state.skill.enabled && state.team.sharedWorkspace && state.team.agents[1].id==='docs'");
                        await Click("nav:dashboard");
                        await Expect("document.querySelector('.graph').innerText.includes('接力开发')");
                        await Click("nav:settings");
                        await Click("skill-toggle");
                        await Expect("!state.skill.enabled && !state.team.sharedWorkspace && state.team.agents[1].id==='web'");
                        Console.WriteLine("PASS project skill import preview, activation, shared routing and rollback");
                        var samplePlugin = Path.Combine(Path.GetDirectoryName(typeof(DesktopSmoke).Assembly.Location), "..", "..", "..", "examples", "review-notes.applugin.json");
                        await PluginPanel(samplePlugin, "desktop-plugin");
                        await PluginCenter(host, args[3], samplePlugin);
                    }
                    else await Test(home, args[3]);
                    exit = 0;
                }
                catch (Exception ex) { Console.Error.WriteLine(ex); }
                finally { window.Close(); }
            };
            Application.Run(window);
        }
        return exit;
    }
}
