using System;
using System.IO;
using System.Linq;
using System.Threading;
using Map = System.Collections.Generic.Dictionary<string,object>;

namespace AgentDeck
{
    static class PluginTests
    {
        static void Check(bool ok) { if (!ok) throw new Exception("Plugin check failed"); }
        static void Block(Action fn)
        {
            try { fn(); }
            catch (InvalidOperationException) { return; }
            throw new Exception("Unexpected plugin permission");
        }
        static string Pack(string id)
        {
            return Json.Encode(new { package = Json.Encode(new { kind="agent-producer.plugin", version=1, id, name="示例",
                description="测试", html="<main></main>",css="",script="void 0",capabilities=new[]{"storage","attachments"} }) });
        }
        static string Open(ConsoleHost host, string id)
        {
            return Json.Read<Map>(host.Handle("/plugin-open", Json.Encode(new {id}))).Str("session");
        }
        public static void Main()
        {
            var root=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"plugin-"+Guid.NewGuid().ToString("N"));
            var project=Directory.CreateDirectory(Path.Combine(root,"project")).FullName;
            var a=Path.Combine(root,"a");
            var b=Path.Combine(root,"b");
            string id="ap-sample";
            using(var host=new ConsoleHost(a,project))
            using(var other=new ConsoleHost(b,project))
            {
                Block(()=>host.Handle("/plugin-install",Pack(id)));
                host.PinProject(project);
                other.PinProject(project);
                Block(()=>host.Handle("/plugin-install",Pack("../outside")));
                Block(()=>host.Handle("/plugin-install",Pack(id).Replace("storage","shell")));
                Block(()=>host.Handle("/plugin-install",Pack(id).Replace("storage","attachments")));
                host.Handle("/plugin-preview",Pack(id));
                Check(!Directory.Exists(Path.Combine(a,"plugins")));
                host.Handle("/plugin-install",Pack(id));
                Block(()=>Open(other,id));
                var session=Open(host,id);
                Check(host.PluginFrame(session)!=null);
                Func<string,object,string> call=(method,data)=>host.Handle("/plugin-"+method,Json.Encode(new {id,session,data}));
                Block(()=>call("board",new{}));
                Block(()=>call("runs",new{}));
                Block(()=>call("check",new{name="test"}));
                Block(()=>call("task",new{task="unexpected"}));
                var save=new {revision="",value=new{note="only this project"}};
                call("save",save);
                Block(()=>call("save",save));
                Check(call("load",new{}).Contains("only this project"));
                Block(()=>call("attach",new{name="../x.txt",base64="YQ=="}));
                Block(()=>call("attach",new{name="x.exe",base64="YQ=="}));
                Block(()=>call("download",new{id="../other"}));
                string file=Json.Read<Map>(call("attach",new{name="一份资料.txt",base64="YQ=="})).Str("id");
                Check(call("download",new{id=file}).Contains("YQ=="));
                Check(Json.Read<Map>(call("extract",new{id=file})).Str("text")=="a");
                host.Handle("/plugin-install",Pack("ap-another"));
                var isolated=Open(host,"ap-another");
                Block(()=>host.Handle("/plugin-download", Json.Encode(new {id="ap-another",session=isolated,data=new{id=file}})));
                Block(()=>host.Handle("/plugin-extract", Json.Encode(new {id="ap-another",session=isolated,data=new{id=file}})));
                host.Handle("/plugin-toggle",Json.Encode(new{id}));
                Check(host.PluginFrame(session)==null);
                Block(()=>call("load",new{}));
                host.Handle("/plugin-toggle",Json.Encode(new{id}));
                Block(()=>call("load",new{}));
                host.Handle("/plugin-install",Pack(id));
                Block(()=>call("load",new{}));
                Console.WriteLine("PASS permissions, session revocation, optimistic writes, attachment isolation");
            }
            using(var reopened=new ConsoleHost(a,project))
            {
                reopened.PinProject(project);
                var session=Open(reopened,id);
                Check(reopened.Handle("/plugin-load",Json.Encode(new{id,session})).Contains("only this project"));
            }
            Check(!PluginTools.ValidCheck("test --flag") && !PluginTools.ValidCheck("test\n") && !PluginTools.ValidCheck("deploy"));
            Check(PluginTools.ValidCheck("example:check") && PluginTools.ValidCheck("build"));
            Processes.Git(project,CancellationToken.None,"init","-b","main");
            File.WriteAllText(Path.Combine(project,"package.json"),"{\"scripts\":{\"sample:check\":\"node check.cjs\"}}");
            File.WriteAllText(Path.Combine(project,"check.cjs"),"require('fs').writeFileSync('temporary','only here');console.log('test marker')");
            Processes.Git(project,CancellationToken.None,"add","-A");
            Processes.Git(project,CancellationToken.None,"-c","user.name=fixture","-c","user.email=test@example.invalid","commit","-m","fixture");
            var result=Json.Read<Map>(PluginTools.Check(a,project,"sample:check",CancellationToken.None));
            Check(Object.Equals(result.Get("ok"),true)&&result.Str("output").Contains("test marker"));
            Check(!File.Exists(Path.Combine(project,"temporary"))&&!Directory.EnumerateDirectories(Path.Combine(a,"checks")).Any());
            Console.WriteLine("PASS plugin restart, update, named npm check in a disposable Git worktree");
        }
    }
}
