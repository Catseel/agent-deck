using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Threading;

namespace AgentDeck
{
    internal static class PortableNode
    {
        // https://nodejs.org/en/blog/release/v24.24.0#shasums (Windows x64 ZIP)
        internal const string Version = "24.24.0";
        const string Sha256 = "97cde0e6f2bfc44422cdb37ea507ca06f257b8bd70852ee532d44684e46561fc";
        const string Package = "node-v" + Version + "-win-x64";
        const string Archive = "v" + Version + "/" + Package + ".zip";
        static readonly SemaphoreSlim installer = new SemaphoreSlim(1, 1);

        static string Target(string dataRoot)
        {
            string tools = Path.Combine(Path.GetFullPath(dataRoot), "AgentDeckTools");
            string parent = Path.Combine(tools, "node");
            if (Directory.Exists(tools)) RejectLink(tools);
            if (Directory.Exists(parent)) RejectLink(parent);
            return Path.Combine(parent, Version);
        }

        static void RejectLink(string path)
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("便携 Node.js 缓存路径不能是链接");
        }

        static string Check(string folder)
        {
            var exe = Path.Combine(folder, "node.exe");
            var npm = Path.Combine(folder, @"node_modules\npm\bin\npm-cli.js");
            if (!File.Exists(exe) || !File.Exists(npm) || new FileInfo(npm).Length == 0) return null;
            RejectLink(folder);
            RejectLink(exe);
            for (string path = npm; !String.Equals(path, folder, StringComparison.OrdinalIgnoreCase); path = Path.GetDirectoryName(path))
                RejectLink(path);
            return FileVersionInfo.GetVersionInfo(exe).FileVersion == Version ? exe : null;
        }

        internal static string Find(string dataRoot)
        {
            if (String.IsNullOrWhiteSpace(dataRoot)) return null;
            try { return Check(Target(dataRoot)); }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
            catch (System.ComponentModel.Win32Exception) { return null; }
        }

        internal static string Ensure(string dataRoot, CancellationToken token, Action<string> log)
        {
            return Install(dataRoot, token, log, Sha256, stream =>
            {
                log("正在从 nodejs.org 下载便携 Node.js " + Version + "（Windows x64），将校验 SHA-256");
                try { Download("https://nodejs.org/dist/" + Archive, stream, token); }
                catch (WebException)
                {
                    token.ThrowIfCancellationRequested();
                    log("Node.js 官网下载失败，改用 cdn.npmmirror.com 镜像，仍校验官网 SHA-256");
                    stream.SetLength(0);
                    Download("https://cdn.npmmirror.com/binaries/node/" + Archive, stream, token);
                }
            });
        }

        static void Download(string url, Stream output, CancellationToken token)
        {
            var request = (HttpWebRequest)WebRequest.Create(url);
            request.AllowAutoRedirect = false;
            request.Timeout = request.ReadWriteTimeout = 30000;
            using (token.Register(request.Abort))
            using (var response = (HttpWebResponse)request.GetResponse())
            {
                if (response.StatusCode != HttpStatusCode.OK) throw new WebException("Node.js 下载未返回完整安装包");
                using (var input = response.GetResponseStream())
                {
                    var buffer = new byte[81920];
                    int count;
                    while ((count = input.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        token.ThrowIfCancellationRequested();
                        if (output.Length + count > 100 * 1024 * 1024) throw new InvalidDataException("Node.js 安装包超过大小限制");
                        output.Write(buffer, 0, count);
                    }
                }
            }
        }

        static void Extract(Stream stream, string stage, CancellationToken token)
        {
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Read, true))
            {
                foreach (var entry in zip.Entries)
                {
                    token.ThrowIfCancellationRequested();
                    if (entry.FullName == Package + "/") continue;
                    if (!entry.FullName.StartsWith(Package + "/", StringComparison.Ordinal))
                        throw new InvalidDataException("Node.js 安装包目录不正确");
                    string relative = entry.FullName.Substring(Package.Length + 1).TrimEnd('/');
                    foreach (var part in relative.Split('/'))
                        if (part.Length == 0 || part.EndsWith(".") || part.EndsWith(" ") || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                            throw new InvalidDataException("Node.js 安装包包含非法路径");
                    string path = Path.GetFullPath(Path.Combine(stage, relative));
                    if (!path.StartsWith(stage + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Node.js 安装包路径越界");
                    if (entry.Name.Length == 0) Directory.CreateDirectory(path);
                    else
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(path));
                        entry.ExtractToFile(path);
                    }
                }
            }
        }

        // Both browser and desktop initializers share the same versioned installation.
        internal static string Install(string dataRoot, CancellationToken token, Action<string> log, string sha256, Action<Stream> download)
        {
            installer.Wait(token);
            try
            {
                string cached = Find(dataRoot);
                if (cached != null) return cached;
                if (!Environment.Is64BitOperatingSystem) throw new PlatformNotSupportedException("便携 Node.js 需要 64 位 Windows");
                string target = Target(dataRoot);
                string stage = Path.Combine(Path.GetDirectoryName(target), Path.GetRandomFileName());
                if (Directory.Exists(stage)) throw new IOException("Node.js 临时目录已存在，请重试");
                Directory.CreateDirectory(stage);
                RejectLink(stage);
                try
                {
                    using (var stream = new FileStream(stage + ".zip", FileMode.CreateNew, FileAccess.ReadWrite,
                        FileShare.None, 81920, FileOptions.DeleteOnClose))
                    {
                        download(stream);
                        token.ThrowIfCancellationRequested();
                        stream.Position = 0;
                        using (var hash = SHA256.Create())
                            if (!String.Equals(BitConverter.ToString(hash.ComputeHash(stream)).Replace("-", ""), sha256, StringComparison.OrdinalIgnoreCase))
                                throw new InvalidDataException("Node.js 安装包 SHA-256 校验失败，已取消安装");
                        stream.Position = 0;
                        log("Node.js 安装包校验通过，正在解压");
                        Extract(stream, stage, token);
                    }
                    if (Check(stage) == null) throw new InvalidDataException("Node.js 版本不匹配或缺少 npm-cli.js");
                    token.ThrowIfCancellationRequested();
                    cached = Find(dataRoot);
                    if (cached != null) return cached;
                    if (Directory.Exists(target))
                    {
                        RejectLink(target);
                        var backup = target + ".old-" + Path.GetRandomFileName();
                        Directory.Move(target, backup);
                        log("原 Node.js 缓存不完整，已保留在 " + backup);
                    }
                    Directory.Move(stage, target);
                    return Path.Combine(target, "node.exe");
                }
                catch
                {
                    token.ThrowIfCancellationRequested();
                    throw;
                }
                finally { if (Directory.Exists(stage)) Directory.Delete(stage, true); }
            }
            finally { installer.Release(); }
        }
    }
}
