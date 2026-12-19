using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Threading;

// The offline fixture is this runner with Node's version metadata. It is never executed as Node.
[assembly: System.Reflection.AssemblyFileVersion(AgentDeck.PortableNode.Version)]

namespace AgentDeck
{
    static class PortableNodeTests
    {
        static void Require(bool condition, string message)
        {
            if (!condition) throw new Exception(message);
        }

        static void Expect<T>(Action action) where T : Exception
        {
            try { action(); }
            catch (T) { return; }
            throw new Exception("Expected " + typeof(T).Name);
        }

        static byte[] Fixture(string extra, bool npm)
        {
            string root = "node-v" + PortableNode.Version + "-win-x64/";
            using (var buffer = new MemoryStream())
            {
                using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, true))
                {
                    zip.CreateEntry(root);
                    zip.CreateEntryFromFile(typeof(PortableNodeTests).Assembly.Location, root + "node.exe");
                    if (npm) using (var stream = zip.CreateEntry(root + "node_modules/npm/bin/npm-cli.js").Open()) stream.WriteByte(1);
                    if (extra != null) zip.CreateEntry(root + extra);
                }
                return buffer.ToArray();
            }
        }

        static string Install(string root, byte[] bytes, string hash = null, CancellationTokenSource cancel = null)
        {
            if (hash == null) using (var sha = SHA256.Create()) hash = BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "");
            var token = cancel == null ? CancellationToken.None : cancel.Token;
            return PortableNode.Install(root, token, delegate {}, hash, stream =>
            {
                stream.Write(bytes, 0, bytes.Length);
                if (cancel != null) cancel.Cancel();
            });
        }

        static void Offline(string root)
        {
            var bytes = Fixture(null, true);
            var folder = Path.Combine(root, "AgentDeckTools", "node");
            Require(PortableNode.Find(root) == null, "Do not pick up Node on PATH");
            Expect<InvalidDataException>(() => Install(root, bytes, "00"));
            Expect<InvalidDataException>(() => Install(root, Fixture(null, false)));
            foreach (var path in new[] { "../escape", "dir/../../escape", @"..\escape", "C:/escape", "/escape", "node.exe:stream" })
                Expect<InvalidDataException>(() => Install(root, Fixture(path, true)));
            using (var cancel = new CancellationTokenSource())
                Expect<OperationCanceledException>(() => Install(root, bytes, null, cancel));
            Require(Directory.GetFileSystemEntries(folder).Length == 0, "Failed or cancelled install left files");

            string exe = Install(root, bytes);
            Require(exe == Path.Combine(folder, PortableNode.Version, "node.exe"), "Unexpected install path");
            Require(PortableNode.Find(root) == exe, "Cached version not found");
            Require(PortableNode.Ensure(root, CancellationToken.None, s => { throw new Exception("Unexpected download"); }) == exe, "Cache missed");
            File.Delete(Path.Combine(Path.GetDirectoryName(exe), @"node_modules\npm\bin\npm-cli.js"));
            Require(PortableNode.Find(root) == null, "Incomplete cache accepted");
            Require(Install(root, bytes) == exe && PortableNode.Find(root) == exe, "Repair failed");
        }

        static string Run(string exe, string args, string root)
        {
            var start = new ProcessStartInfo(exe, args) { UseShellExecute = false, RedirectStandardOutput = true, WorkingDirectory = root, CreateNoWindow = true };
            start.EnvironmentVariables["npm_config_cache"] = Path.Combine(root, "npm-cache");
            start.EnvironmentVariables["npm_config_update_notifier"] = "false";
            using (var process = Process.Start(start))
            {
                if (!process.WaitForExit(15000)) { process.Kill(); throw new TimeoutException(); }
                Require(process.ExitCode == 0, "Version check failed");
                return process.StandardOutput.ReadToEnd().Trim();
            }
        }

        static void Live(string root)
        {
            string exe = PortableNode.Ensure(root, CancellationToken.None, Console.WriteLine);
            Require(Run(exe, "--version", root) == "v" + PortableNode.Version, "Wrong Node version");
            string npm = Run(exe, "\"" + Path.Combine(Path.GetDirectoryName(exe), @"node_modules\npm\bin\npm-cli.js") + "\" --version", root);
            Require(npm.Length > 0, "npm unavailable");
            Require(PortableNode.Ensure(root, CancellationToken.None, s => { throw new Exception("Unexpected download"); }) == exe, "Cache missed");
            Console.WriteLine("Node.js " + PortableNode.Version + ", npm " + npm + ", cache OK");
        }

        static void Main(string[] args)
        {
            string path = Environment.GetEnvironmentVariable("PATH");
            string root = Path.Combine(Environment.CurrentDirectory, ".tmp-node-" + Guid.NewGuid().ToString("N").Substring(0, 10));
            if (Directory.Exists(root)) throw new Exception("Unexpected test root");
            Directory.CreateDirectory(root);
            try
            {
                if (args.Length == 1 && args[0] == "--live") Live(root);
                else Offline(root);
                Require(Environment.GetEnvironmentVariable("PATH") == path, "Changed PATH");
            }
            finally { Directory.Delete(root, true); }
            Console.WriteLine("PortableNodeTests passed");
        }
    }
}
