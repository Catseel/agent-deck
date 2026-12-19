using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Web.Script.Serialization;
using AgentDeck;

[assembly: System.Reflection.AssemblyVersion("20.19.2.0")]

// csc /nologo /codepage:65001 /r:System.Web.Extensions.dll /out:artifacts\ProjectScanTests.exe src\ProjectScan.cs tests\ProjectScanTests.cs
static class ProjectScanTests
{
    static readonly string Fixture = Path.Combine(Path.GetTempPath(), "Agent Producer 环境-" + Guid.NewGuid().ToString("N"));
    static readonly string Root = Path.Combine(Fixture, "project");
    static readonly string Data = Path.Combine(Fixture, "data");
    static readonly Dictionary<string, string> Variables = new Dictionary<string, string>();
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
        return ProjectScan.Inspect(Root, CancellationToken.None, Data, ReadVariable);
    }

    static string ReadVariable(string key, EnvironmentVariableTarget target)
    {
        string value;
        return Variables.TryGetValue(target + ":" + key, out value) ? value : null;
    }

    static string Package(string prefix, string version, bool corepack = false)
    {
        var dir = corepack ? prefix : Path.Combine(prefix, "node_modules", "pnpm");
        var cli = Path.Combine(dir, "bin", "pnpm.cjs");
        Put(Path.Combine(dir, "package.json"), "{\"name\":\"pnpm\",\"version\":\"" + version + "\"}");
        Put(cli, "throw new Error('offline scan must never run this file')");
        return cli;
    }

    static void CheckDiscovery(string marker)
    {
        var roaming = Path.Combine(Fixture, "Roaming");
        var local = Path.Combine(Fixture, "Local");
        var home = Path.Combine(Fixture, "custom home");
        var global = Path.Combine(roaming, "npm");
        var managed = Path.Combine(Data, @"AgentDeckTools\pnpm\10.34.5");
        var corepack = Path.Combine(Fixture, "Corepack");
        string pin = "10.34.5";
        Put("frontend/package.json", "{\"engines\":{\"node\":\">=18\"},\"packageManager\":\"pnpm@" + pin + "\"}");
        Put("bin/pnpm.cmd", "@echo off\r\necho fail>\"" + marker + "\"");
        Package(Path.Combine(Root, "bin"), pin);
        Variables["Process:PATH"] = @"relative;\\invalid\share;C:relative;" + Path.Combine(Root, "bin") + ";" + Path.Combine(Fixture, @"external\node_modules\.bin");
        Package(Path.Combine(Fixture, @"external\node_modules\.bin"), pin);
        Check(Item(Inspect(), "pnpm").status == "missing", "ignore relative, UNC, repository and node_modules paths");

        Package(global, "10.33.0");
        Variables["Process:APPDATA"] = roaming;
        var mismatch = Item(Inspect(), "pnpm");
        Check(mismatch.status == "warn" && mismatch.version == "10.33.0" && mismatch.detail.Contains(pin), "global version mismatch");
        Variables["Process:LOCALAPPDATA"] = local;
        var cached = Package(Path.Combine(local, @"pnpm\.tools\pnpm\10.34.5"), pin);
        var matched = Item(Inspect(), "pnpm");
        Check(matched.status == "ok" && matched.version == pin && matched.detail.Contains("缓存") && matched.detail.Contains("10.33.0"),
            "project pin from pnpm version cache takes priority over global installation");
        File.Delete(cached);
        Check(Item(Inspect(), "pnpm").status == "warn", "no cache hit for package.json without a CLI");
        Package(managed, "10.33.0");
        Check(Item(Inspect(), "pnpm").status == "warn", "cache directory name must agree with manifest");
        var managedCli = Package(managed, pin);
        Check(Item(Inspect(), "pnpm").detail.Contains("Agent Producer"), "managed pnpm cache outside PATH");
        Check(ProjectScan.PnpmCandidates(pin, Data).Contains(managedCli) &&
            !ProjectScan.PnpmCandidates("10.33.0", Data).Contains(managedCli) &&
            !ProjectScan.PnpmCandidates(@"..\10.34.5", Data).Any(), "installer gets only exact CLI candidates");
        Check(!ProjectScan.PnpmCandidates(pin, Data, Data).Contains(managedCli), "installer ignores project-controlled package");
        Check(!ProjectScan.PnpmCandidates(pin, Data, managed).Contains(managedCli), "ignore project in pnpm cache subdirectory");
        File.Delete(managedCli);
        var relocated = Package(Path.Combine(Data, @"pnpm\.tools\pnpm\10.34.5"), pin);
        Check(Item(Inspect(), "pnpm").status == "ok" && ProjectScan.PnpmCandidates(pin, Data).Contains(relocated),
            "pnpm version cache under custom data root");
        File.Delete(relocated);
        Variables["User:COREPACK_HOME"] = corepack;
        var packed = Package(Path.Combine(corepack, @"v1\pnpm\10.34.5"), pin, true);
        Check(Item(Inspect(), "pnpm").detail.Contains("Corepack"), "Corepack user variable");
        File.Delete(packed);
        packed = Package(Path.Combine(local, @"node\corepack\v1\pnpm\10.34.5"), pin, true);
        Check(Item(Inspect(), "pnpm").detail.Contains("Corepack"), "default Corepack cache");
        File.Delete(packed);
        Package(home, pin);
        foreach (var key in new[] { "User:PATH", "Machine:PATH", "User:PNPM_HOME", "Process:PNPM_HOME" })
        {
            Variables[key] = "\"" + home + "\"";
            Check(Item(Inspect(), "pnpm").version == pin, "stale process PATH and " + key);
            Variables.Remove(key);
        }

        var node = Path.Combine(Data, @"AgentDeckTools\node\20.19.2\node.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(node));
        File.Copy(typeof(ProjectScanTests).Assembly.Location, node);
        File.Copy(typeof(JavaScriptSerializer).Assembly.Location, Path.Combine(home, "node.exe"));
        Variables["Machine:PATH"] = home;
        var runtime = Item(Inspect(), "Node.js");
        Check(runtime.status == "ok" && runtime.version.StartsWith("20.19.2") &&
            ProjectScan.NodeCandidates(Data).Contains(node), "compatible managed Node preferred over old PATH entry");
        Check(!ProjectScan.NodeCandidates(Data, Data).Contains(node), "installer ignores project-controlled node.exe");
        Check(!ProjectScan.NodeCandidates(Data, Path.GetDirectoryName(node)).Contains(node), "ignore project in Node cache subdirectory");
        Check(!File.Exists(marker), "offline checks never run commands");
        Variables.Clear();
    }

    public static int Main()
    {
        try
        {
            Directory.CreateDirectory(Root);
            var empty = Inspect();
            Check(!empty.git && empty.manifests.Length == 0 && !empty.truncated, "empty plain folder");
            Check(Item(empty, "依赖清单").status == "info", "no dependencies assumed");
            Check(empty.path == Root && DateTimeOffset.Parse(empty.checkedAt) <= DateTimeOffset.Now, "path and timestamp");
            Put("src/Program.cs");
            Check(Inspect().items.Any(i => i.name == "C# 编译器"), "C# without project file");
            var path = Path.Combine(Fixture, "bin");
            var marker = Path.Combine(Fixture, "executed.txt");
            Put(Path.Combine(path, "pnpm.cmd"), "@echo off\r\necho fail>\"" + marker + "\"");
            Package(path, "9.3.2");
            Variables["Process:PATH"] = path;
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
            Check(ProjectScan.MatchesNode("22.18.0", ">=22.19.0 <25") == false, "reject installed Node below compound minimum");
            Check(ProjectScan.MatchesNode("22.19.0", ">= 22.19.0 < 25") == true, "inclusive minimum with spaces");
            Check(ProjectScan.MatchesNode("25.0.0", ">=22.19.0 <25") == false, "exclusive maximum");
            const string ranges = ">=20.19 <21 || >=22.19.0 <25";
            Check(ProjectScan.MatchesNode("20.19.2", ranges) == true, "first allowed range");
            Check(ProjectScan.MatchesNode("24.24.0", ranges) == true, "second allowed range");
            Check(ProjectScan.MatchesNode("22.18.0", ranges) == false, "gap between alternative ranges");
            Check(ProjectScan.MatchesNode("22.18.0", ">=18 || ^25") == null &&
                ProjectScan.MatchesNode("22.18.0", ">=18 || ") == null, "unsupported or incomplete range remains unknown");
            CheckDiscovery(marker);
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
            Check(Item(full, "前端依赖").status == "warn" && Item(full, "前端依赖").detail.Contains("隔离缓存"), "dependency gap independent of cache");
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
            if (Directory.Exists(Fixture)) Directory.Delete(Fixture, true);
        }
    }
}
