using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Web.Script.Serialization;
using AgentDeck;

// csc /nologo /codepage:65001 /r:System.Web.Extensions.dll /out:artifacts\ProjectScanTests.exe src\ProjectScan.cs tests\ProjectScanTests.cs
static class ProjectScanTests
{
    static readonly string Root = Path.Combine(Path.GetTempPath(), "Agent Deck 环境-" + Guid.NewGuid().ToString("N"));
    static int checks;

    static void Check(bool ok, string message)
    {
        if (!ok) throw new Exception(message);
        checks++;
    }
    static void Put(string relative, string text = "")
    {
        var path = Path.Combine(Root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        File.WriteAllText(path, text);
    }
    static ScanItem Item(ProjectScan scan, string name)
    {
        return scan.items.Single(i => i.name == name);
    }
    static ProjectScan Inspect()
    {
        return ProjectScan.Inspect(Root, CancellationToken.None);
    }

    public static int Main()
    {
        string old = Environment.GetEnvironmentVariable("PATH");
        try
        {
            Directory.CreateDirectory(Root);
            var empty = Inspect();
            Check(!empty.git && empty.manifests.Length == 0 && !empty.truncated, "empty plain folder");
            Check(Item(empty, "依赖清单").status == "info", "no dependencies assumed");
            Check(empty.path == Root && DateTimeOffset.Parse(empty.checkedAt) <= DateTimeOffset.Now, "path and timestamp");
            Put("src/Program.cs");
            Check(Inspect().items.Any(i => i.name == "C# 编译器"), "C# without project file");
            var path = Path.Combine(Root, "bin");
            var marker = Path.Combine(Root, "executed.txt");
            Put("bin/pnpm.cmd", "@echo off\r\necho fail>\"" + marker + "\"");
            Put("bin/node_modules/pnpm/package.json", "{\"version\":\"9.3.2\"}");
            Environment.SetEnvironmentVariable("PATH", path);
            Put("frontend/package.json",
                "{\"engines\":{\"node\":\">=18\"},\"packageManager\":\"pnpm@9.3.2+sha512." + new string('b',128) +
                "\",\"dependencies\":{\"project\":\"secret-sample-do-not-emit\"}}");
            Put("frontend/pnpm-lock.yaml");
            Put("frontend/node_modules/ignored/Cargo.toml");
            Put("dist/go.mod");
            Put("vendor/pom.xml");
            Put(".venv/requirements.txt");
            Put(".env", "CREDENTIAL=secret-sample-do-not-emit");
            Put("client/项目/project.config.json");
            var web = Inspect();
            Check(web.manifests.Length == 3 && web.manifests.Contains("client/项目/project.config.json"), "skip output and dependency trees");
            Check(Item(web, "Node.js").status == "missing" && Item(web, "Node.js").detail.Contains(">=18"), "node engine");
            Check(Item(web, "pnpm").version == "9.3.2" && Item(web, "pnpm").status == "ok", "pinned manager");
            Check(web.items.All(i => i.name != "npm" && i.name != "前端依赖"), "avoid falsely reporting missing installed directories");
            Check(Item(web, "微信开发者工具").status == "info" && !File.Exists(marker), "no tool execution");
            var json = new JavaScriptSerializer().Serialize(web);
            Check(json.Contains("pnpm") && !json.Contains("secret-sample-do-not-emit"), "serialize metadata only");
            Put("ui/package.json", "{\"devDependencies\":{\"foo\":\"1.0.0\"}}");
            Put(".git", "gitdir: .hidden");
            Put("api/service.csproj", "<Project><TargetFramework>net9.0</TargetFramework></Project>");
            Put("global.json", "{\"sdk\":{\"version\":\"99.1.2\"}}");
            Put("backend/go.mod");
            Put("backend/requirements.txt");
            Put("backend/Cargo.toml");
            Put("backend/pom.xml");
            Put("Dockerfile");
            var full = Inspect();
            Check(full.git && Item(full, "Git").status == "missing", "gitfile detected separately from Git executable");
            Check(Item(full, "前端依赖").status == "warn", "dependency gap");
            Check(Item(full, ".NET SDK").status != "ok" && Item(full, ".NET SDK").detail.Contains("99.1.2"), "global.json SDK pin");
            Check(Item(full, ".NET SDK").detail.Contains("net9.0"), ".NET target metadata");
            foreach (var name in new[] { "Go", "Python", "Rust / Cargo", "Java JDK", "Maven", "Docker" })
                Check(Item(full, name).detail.Length > 0, name);
            Put("bad/package.json", "{not json");
            Put("large/package.json", new string('a', 270000));
            Put("a/b/c/d/e/f/g/Gemfile");
            var bad = Inspect();
            Check(bad.truncated && Item(bad, "清单解析").status == "warn", "bounded read and invalid JSON");
            Check(!bad.manifests.Any(f => f.EndsWith("Gemfile")), "bounded depth");
            for (int i = 0; i < 265; i++) Put("many/" + i + ".csproj");
            var large = Inspect();
            Check(large.truncated && large.manifests.Length <= 256, "bounded manifest count");
            try { ProjectScan.Inspect(Root, new CancellationToken(true)); throw new Exception("expected cancellation"); }
            catch (OperationCanceledException) { checks++; }
            try { ProjectScan.Inspect(Path.Combine(Root, "missing"), CancellationToken.None); throw new Exception("invalid directory"); }
            catch (DirectoryNotFoundException) { checks++; }
            Console.WriteLine("ProjectScan: " + checks + " checks passed");
            return 0;
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", old);
            if (Directory.Exists(Root)) Directory.Delete(Root, true);
        }
    }
}
