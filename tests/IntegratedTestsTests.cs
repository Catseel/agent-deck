using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace AgentDeck
{
    static class IntegratedTestsTests
    {
        static readonly string root = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "验收 fixture-" + Guid.NewGuid().ToString("N"));
        static readonly string script = Path.Combine(root, @"tools\testing\run-tests.ps1");
        static readonly string summary = Path.Combine(root, @"tests\artifacts\test-summary.json");
        static readonly string[] suites = { "frontend-function", "frontend-module", "backend-function",
            "backend-module", "backend-functional", "database-function" };

        static string Fixture(bool fail = false, bool missing = false, bool inconsistent = false)
        {
            return Json.Encode(new {
                Scope = "critical", RunId = "20261216-162806-896", CompletedAtUtc = DateTime.UtcNow.ToString("O"),
                Passed = !fail, Suites = new { Total = 6, Passed = fail ? 5 : 6, Failed = fail ? 1 : 0 },
                Tests = new { Total = 7, Passed = inconsistent ? 99 : fail ? 5 : 6, Failed = fail ? 1 : 0, Skipped = 1 },
                Results = suites.Take(missing ? 5 : 6).Select(s => new {
                    Id = s, Critical = true, Status = fail && s == "backend-module" ? "failed" : "passed",
                    Passed = fail && s == "backend-module" ? 0 : 1, Failed = fail && s == "backend-module" ? 1 : 0,
                    Total = s == "backend-module" ? 2 : 1, Skipped = s == "backend-module" ? 1 : 0,
                    Error = "sensitive=should-not-appear"
                }).ToArray()
            });
        }

        static void Write(string name, string value)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(name));
            File.WriteAllText(name, value);
        }

        static void Assert(bool ok, string message)
        {
            if (!ok) throw new Exception(message);
        }

        static void Reject(Action action, string expected)
        {
            try { action(); }
            catch (InvalidOperationException ex)
            {
                Assert(ex.Message.Contains(expected) && !ex.Message.Contains("should-not-appear"), ex.Message);
                return;
            }
            throw new Exception("Gate accepted invalid evidence · " + expected);
        }

        static string Execute(CancellationToken token, int timeout = 1)
        {
            var vars = new Dictionary<string,string> { { "DOTNET_ROOT", root }, { "NUGET_PACKAGES", root } };
            return IntegratedTests.Execute(root, vars, token, timeout, x => {});
        }

        static void Reports()
        {
            var start = DateTime.UtcNow.AddSeconds(-1);
            Write(summary, Fixture());
            Assert(IntegratedTests.ReadReport(summary, start, 0).Contains("6 通过"), "missing statistics");
            Reject(() => IntegratedTests.ReadReport(summary, DateTime.UtcNow.AddHours(1), 0), "过期");
            Reject(() => IntegratedTests.ReadReport(summary, start, 1), "退出码 1");
            Write(summary, "{should-not-appear");
            Reject(() => IntegratedTests.ReadReport(summary, start, 0), "报告格式无效");
            Write(summary, Fixture(missing:true));
            Reject(() => IntegratedTests.ReadReport(summary, start, 0), "套件不完整");
            Write(summary, Fixture(inconsistent:true));
            Reject(() => IntegratedTests.ReadReport(summary, start, 0), "计数无效");
            Write(summary, Fixture(fail:true));
            Write(Path.Combine(root, @"tests\artifacts\test-results\20261216-162806-896\backend-module.trx"),
                "<r><UnitTestResult testName='Example.MustPass(should-not-appear)' outcome='Failed'/></r>");
            Reject(() => IntegratedTests.ReadReport(summary, start, 1), "Example.MustPass");
            try { IntegratedTests.ReadReport(summary, start, 1); throw new Exception("Expected failed suite"); }
            catch (IntegratedTests.TestFailures ex) { Assert(ex.Count == 1, "Wrong classified test count"); }
            foreach (int code in new[] { 1, 2 })
            {
                Write(summary, Fixture(fail:true, inconsistent:code == 1));
                try { IntegratedTests.ReadReport(summary, start, code); throw new Exception("Invalid report accepted"); }
                catch (IntegratedTests.TestFailures) { throw new Exception("Runner failure classified as releasable"); }
                catch (InvalidOperationException) {}
            }
        }

        static void Commands()
        {
            // This test executable doubles as an offline fake dotnet host.
            File.Copy(typeof(IntegratedTestsTests).Assembly.Location, Path.Combine(root, "dotnet.exe"));
            Write(Path.Combine(root, @"miniapp\tests\smoke.test.cjs"), "require('node:test')('local', () => {})");
            Write(script, "exit 0");
            Reject(() => Execute(CancellationToken.None, 0), "超时");
            Reject(() => Execute(CancellationToken.None), "未生成新的有效报告");
            Write(script, @"param([string]$Scope,[switch]$NoRestore,[int]$TestTimeoutSeconds)
if($Scope -ne 'critical' -or !$NoRestore -or $TestTimeoutSeconds -ne 300){exit 9}
$report = '" + Fixture() + @"' | ConvertFrom-Json
$report.CompletedAtUtc = [DateTime]::UtcNow.ToString('O')
$report | ConvertTo-Json -Depth 6 | Set-Content tests\artifacts\test-summary.json -Encoding UTF8");
            var result = Execute(CancellationToken.None);
            Assert(result.Contains("小程序 1 通过") && result.Contains("critical 6 通过"), result);
            Write(Path.Combine(root, @"miniapp\tests\smoke.test.cjs"), "throw Error('should-not-appear')");
            Reject(() => Execute(CancellationToken.None), "小程序 0 通过、1 失败");
        }

        static void CancelTree()
        {
            var signal = Path.Combine(root, "running.pid");
            Write(script, @"$p = Start-Process -WindowStyle Hidden -FilePath ""$PSHOME\powershell.exe"" -ArgumentList '-NoProfile -NonInteractive -Command Start-Sleep -Seconds 30' -PassThru
[IO.File]::WriteAllText((Join-Path $PWD 'running.pid.tmp'), $p.Id.ToString())
Rename-Item -LiteralPath 'running.pid.tmp' -NewName 'running.pid'
Start-Sleep -Seconds 30");
            using (var stop = new CancellationTokenSource())
            {
                var job = Task.Run(() => Execute(stop.Token));
                try
                {
                    Assert(SpinWait.SpinUntil(() => File.Exists(signal) || job.IsCompleted, 20000) && File.Exists(signal),
                        "test child did not start");
                    using (var child = Process.GetProcessById(Int32.Parse(File.ReadAllText(signal))))
                    {
                        stop.Cancel();
                        try { job.GetAwaiter().GetResult(); throw new Exception("cancellation ignored"); }
                        catch (OperationCanceledException) {}
                        Assert(child.WaitForExit(5000), "test process survived cancellation");
                    }
                }
                finally { stop.Cancel(); }
            }
        }

        static int Main(string[] args)
        {
            if (args.Length > 0 && args[0] == "restore")
                return args.Length == 4 && args[2] == "--source" && args[3] == Environment.GetEnvironmentVariable("NUGET_PACKAGES")
                    && Environment.GetEnvironmentVariable("NuGetAudit") == "false" ? 0 : 33;
            try
            {
                Reports();
                Commands();
                CancelTree();
                Console.WriteLine("PASS integrated tests, fresh report, exit code, counts, redaction, miniapp, timeout, job cancellation");
                return 0;
            }
            finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
        }
    }
}
