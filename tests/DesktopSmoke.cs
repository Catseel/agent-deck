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
        for (int i = 0; i < 100; ++i)
        {
            if (view.CoreWebView2 != null && await Eval("Boolean(" + condition + ")") == "true") return;
            await Task.Delay(140);
        }
        throw new Exception(condition + " not met: " + await Eval("document.body.innerText.slice(0,350)"));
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
        await Expect("state.env.ready && !state.env.checking");
        await Expect("document.querySelectorAll('.node').length===6 && getComputedStyle(document.querySelector('.brand'),'::after').content.includes('桌面版')");
        await Expect("location.origin==='https://agentdeck.invalid' && !dialog.open");
        Console.WriteLine("PASS EXE assets, virtual origin, six roles, Codex handshake");
        Console.WriteLine("Brand height, content and container widths: " + await Eval("((el)=>[el.offsetHeight,el.scrollWidth,el.clientWidth])(document.querySelector('.brand'))"));
        await Expect("document.querySelector('.brand').offsetHeight<=36 && document.querySelector('.brand').scrollWidth<=document.querySelector('.brand').clientWidth");
        await Capture("desktop");
        Form window = view.FindForm();
        var originalSize = window.ClientSize;
        foreach (var size in new[] { new Size(1140,740), new Size(820,620) })
        {
            window.ClientSize = size;
            await Expect("window.innerWidth===" + size.Width + " && document.documentElement.scrollWidth <= document.documentElement.clientWidth");
        }
        window.ClientSize = originalSize;
        await Expect("window.innerWidth===" + originalSize.Width);
        Console.WriteLine("PASS compact and narrow window layouts");
        await Click("nav:models");
        await Expect("document.querySelectorAll('.source').length===6");
        await Capture("desktop-models");
        await Click("provider:claude");
        await Expect("dialog.open && document.querySelector('[name=key]').type==='password'");
        await Click("cancel");
        await Click("nav:team");
        await Click("agent:web");
        await Eval("document.querySelector('[name=budget]').value='45678';document.querySelector('#member').requestSubmit()");
        await Expect("!dialog.open && state.team.agents.find(a=>a.id==='web').budget===45678");
        if (!File.ReadAllText(Path.Combine(home,"team.json")).Contains("45678")) throw new Exception("Save failed");
        Console.WriteLine("PASS provider settings and persistent team POST");
        await Click("nav:settings");
        await Click("project");
        await Expect("!!document.querySelector('#project-form [name=prepare]')");
        await Capture("desktop-import");
        await Eval("document.querySelector('[name=repo]').value=" + serializer.Serialize(project) + ";document.querySelector('#project-form').requestSubmit()");
        await Expect("!dialog.open && state.project===" + serializer.Serialize(project));
        await Expect("document.querySelector('.setup') && state.team.initializer.role==='initializer'");
        if (Directory.Exists(Path.Combine(home, "env")))
        {
            await Expect("state.setup.status==='ready' && !!document.querySelector('[data-do=repair]')");
            await Eval("document.querySelector('.setup').scrollIntoView()");
            await Expect("document.querySelector('#toast').hidden");
            await Capture("desktop-setup");
            await Click("repair");
            await Expect("dialog.open && dialog.innerText.includes('不调用模型')");
            await Click("cancel");
            Console.WriteLine("PASS prepared project state and no-model repair dialog");
        }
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
        await Click("cancel");
        await Eval("window.__denied=false;fetch('/state',{method:'POST',body:'{}'}).then(r=>window.__denied=r.status===403)");
        await Expect("window.__denied");
        await Eval("window.__blocked=false;fetch('https://example.invalid/').catch(()=>window.__blocked=true)");
        await Expect("window.__blocked");
        Console.WriteLine("PASS project, reload, task verification, unauthorized and external request rejection");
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
        var seed = entry.GetMethod("SeedSettings", Internal);
        var source = Path.Combine(home, "seed");
        Directory.CreateDirectory(source);
        string project = Path.Combine(home,"project.json");
        File.WriteAllText(Path.Combine(source,"project.json"), "{\"repo\":\"\"}");
        File.WriteAllText(Path.Combine(source,"provider-glm.json"), "ignored");
        seed.Invoke(null, new object[] { source, home });
        if (!File.Exists(project) || File.Exists(Path.Combine(home,"provider-glm.json"))) throw new Exception("Incorrect seed");
        File.WriteAllText(Path.Combine(source,"project.json"), "changed");
        seed.Invoke(null,new object[] { source,home });
        if (File.ReadAllText(project).Contains("changed")) throw new Exception("Overwrote settings");
        var loader = entry.GetMethod("PrepareRuntime", Internal).Invoke(null,new object[] { home });
        Console.WriteLine("PASS first launch, profile isolation, embedded SDK");
        int exit = 1;
        using (var host = (IDisposable)Activator.CreateInstance(assembly.GetType("AgentDeck.ConsoleHost"), home, ""))
        using (var window = (Form)Activator.CreateInstance(assembly.GetType("AgentDeck.DesktopWindow"),
            BindingFlags.NonPublic | BindingFlags.Instance, null, new object[] {host, home, loader},null))
        {
            Console.WriteLine("Window constructed");
            view = window.Controls[0];
            window.ShowInTaskbar = false;
            window.ClientSize = new Size(1400, 940);
            window.Shown += async (s, e) => {
                Console.WriteLine("Checking WebView2 startup");
                try { await Test(home, args[3]); exit = 0; }
                catch (Exception ex) { Console.Error.WriteLine(ex); }
                finally { window.Close(); }
            };
            Application.Run(window);
        }
        return exit;
    }
}
