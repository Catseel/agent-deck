using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;

namespace AgentDeck
{
    // Resolve once per job. Never fall back to a local checkout after a failed fetch.
    sealed class Workspace
    {
        public readonly string Repository, Revision;

        Workspace(string repository, string revision)
        {
            Repository = repository;
            Revision = revision;
        }

        static bool HasGit(string path)
        {
            string marker = Path.Combine(path, ".git");
            return Directory.Exists(marker) || File.Exists(marker);
        }

        public static Workspace Prepare(string path, string snapshot, CancellationToken token, Action<string> log)
        {
            token.ThrowIfCancellationRequested();
            path = Path.GetFullPath(path).TrimEnd('\\');
            Json.Require(path.Length > 2 && Directory.Exists(path), "请选择有效的项目目录");
            for (var dir = new DirectoryInfo(path); dir != null; dir = dir.Parent)
                Json.Require((dir.Attributes & FileAttributes.ReparsePoint) == 0, "请选择项目真实路径，避免通过链接访问");

            if (!HasGit(path))
            {
                for (var dir = Directory.GetParent(path); dir != null; dir = dir.Parent)
                    Json.Require(!HasGit(dir.FullName), "所选目录在 Git 项目内，请选择仓库根目录");
                Json.Require(!File.Exists(Path.Combine(path, "HEAD")) || !Directory.Exists(Path.Combine(path, "objects")),
                    "不能对裸仓库创建源码快照，请先检出项目");
                log("普通文件夹 · 建立隔离源码快照，不更改原目录");
                int count = Snapshot(path, snapshot, token);
                log("已纳入 " + count + " 个源码和清单文件，忽略链接、依赖、常见敏感文件及不支持的格式");
                return new Workspace(snapshot, Processes.Git(snapshot, token, "rev-parse", "HEAD"));
            }

            Json.Require(Processes.Git(path, token, "rev-parse", "--is-inside-work-tree") == "true", "请选择有效的 Git 工作树");
            var remotes = Processes.Git(path, token, "remote").Split('\r', '\n');
            if (remotes.Contains("origin"))
            {
                log("获取最新 origin/main，忽略原目录未提交改动");
                Processes.Git(path, token, "fetch", "origin", "refs/heads/main:refs/remotes/origin/main");
                return new Workspace(path, Processes.Git(path, token, "rev-parse", "--verify", "refs/remotes/origin/main^{commit}"));
            }
            bool main = Processes.Git(path, token, "for-each-ref", "--format=%(refname)", "refs/heads/main")
                .Split('\r', '\n').Contains("refs/heads/main");
            string revision;
            try { revision = Processes.Git(path, token, "rev-parse", "--verify", main ? "refs/heads/main^{commit}" : "HEAD^{commit}"); }
            catch (InvalidOperationException)
            {
                throw new InvalidOperationException("无法读取本地基线，请确认 Git 仓库至少有一次提交");
            }
            log("无 origin · 使用本地 " + (main ? "main" : "HEAD") + " " + revision.Substring(0, 8) + "，忽略未提交改动");
            return new Workspace(path, revision);
        }

        // Ordinary folders have no tracked-file boundary. Copy only known source formats
        // into a new, private repository, never 'git init' or 'git add' in the original.
        static readonly HashSet<string> Skipped = new HashSet<string>(
            "node_modules bower_components vendor miniprogram_npm packages venv env __pycache__ build out dist bin obj target coverage artifacts tmp temp logs cache release releases".Split(' '),
            StringComparer.OrdinalIgnoreCase);
        static readonly HashSet<string> Extensions = new HashSet<string>(
            ("cs csproj props targets sln slnx fs fsproj vb vbproj xaml resx c cpp cc cxx h hpp cmake rs go java kt kts scala gradle " +
             "js jsx mjs cjs ts tsx mts cts vue svelte astro html htm css scss less sass wxml wxss wxs wxts " +
             "py pyi pyx sh ps1 bat cmd rb php swift dart lua gd glsl shader sql proto graphql md mdx rst txt").Split(' '),
            StringComparer.OrdinalIgnoreCase);
        static readonly HashSet<string> Manifests = new HashSet<string>(
            ("Makefile Dockerfile package.json package-lock.json pnpm-lock.yaml pnpm-workspace.yaml yarn.lock bun.lock " +
             "tsconfig.json jsconfig.json project.config.json app.json sitemap.json global.json packages.lock.json " +
             "pyproject.toml poetry.lock uv.lock Pipfile Pipfile.lock Cargo.toml Cargo.lock go.mod go.sum pom.xml composer.json composer.lock " +
             "gradlew Gemfile Gemfile.lock pubspec.yaml pubspec.lock").Split(' '), StringComparer.OrdinalIgnoreCase);
        static readonly Regex Sensitive = new Regex(
            @"(^|[-_. ])(env|secrets?|tokens?|private|passwords?|passwd|credentials?|cookies?|api[-_]?keys?|keys?|id_rsa|id_ed25519|service[-_]?account|auth|local)([-_. ]|$)",
            RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        static int Snapshot(string source, string dest, CancellationToken token)
        {
            dest = Path.GetFullPath(dest);
            Json.Require(!Directory.Exists(dest) && !File.Exists(dest)
                && !dest.StartsWith(source + "\\", StringComparison.OrdinalIgnoreCase), "快照目录已存在或与项目重叠");
            Directory.CreateDirectory(dest);
            Processes.Git(dest, token, "init", "--template=", "-b", "main");
            Directory.CreateDirectory(Path.Combine(dest, ".git", "info"));
            File.WriteAllLines(Path.Combine(dest, ".git", "info", "exclude"),
                new[] { "node_modules/", "miniprogram_npm/", "obj/", "bin/", "dist/", "target/", "build/", ".venv/", "__pycache__/", ".env*", "*.key", "*.pem" });
            var pending = new Stack<string>();
            pending.Push("");
            var files = new List<string>();
            int scanned = 0, count = 0;
            long bytes = 0;
            while (pending.Count != 0)
            {
                string relative = pending.Pop();
                foreach (var entry in new DirectoryInfo(Path.Combine(source, relative)).EnumerateFileSystemInfos())
                {
                    token.ThrowIfCancellationRequested();
                    Json.Require(++scanned <= 100000, "目录过大，请选择单个项目或使用 Git 仓库");
                    string name = entry.Name;
                    string file = Path.Combine(relative, name);
                    if (name.Equals(".gitignore", StringComparison.OrdinalIgnoreCase))
                    {
                        Json.Require((entry.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0,
                            "请使用普通 .gitignore 文件，不能是链接或目录");
                        Copy(source, dest, file, ref bytes);
                        continue;
                    }
                    if (name.StartsWith(".") || Sensitive.IsMatch(name) ||
                        (entry.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System)) != 0) continue;
                    if ((entry.Attributes & FileAttributes.Directory) != 0)
                    {
                        if (!Skipped.Contains(name) && !HasGit(entry.FullName)) pending.Push(file);
                    }
                    else if (Manifests.Contains(name) || Extensions.Contains(entry.Extension.TrimStart('.')))
                        files.Add(file.Replace('\\', '/'));
                }
            }
            var ignored = Processes.Ignored(dest, files, token);
            foreach (string file in files)
            {
                token.ThrowIfCancellationRequested();
                if (ignored.Contains(file)) continue;
                Json.Require(++count <= 20000, "超过两万个源码文件，请使用 Git 仓库");
                Copy(source, dest, file, ref bytes);
            }
            Processes.Git(dest, token, "add", "-A", "--", ".");
            Processes.Git(dest, token, "-c", "user.name=Agent Producer", "-c", "user.email=local@agentdeck.invalid",
                "-c", "commit.gpgSign=false", "-c", "core.hooksPath=NUL", "commit", "--allow-empty", "-m", "Local source snapshot");
            return count;
        }

        static void Copy(string source, string dest, string relative, ref long bytes)
        {
            string target = Path.Combine(dest, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target));
            using (var input = File.OpenRead(Path.Combine(source, relative)))
            {
                bytes += input.Length;
                Json.Require(input.Length <= 8 * 1024 * 1024 && bytes <= 256 * 1024 * 1024,
                    "源码快照超过 8 MiB 单文件或 256 MiB 总大小限制，请使用 Git 仓库");
                using (var output = File.Open(target, FileMode.CreateNew)) input.CopyTo(output);
            }
        }
    }
}
