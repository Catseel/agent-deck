using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace AgentDeck
{
    // Display names may change. Only the normalized project path selects the data and window.
    sealed class DesktopProfile
    {
        public readonly string Home, Project, Name, EventName;

        DesktopProfile(string root, string project, string name)
        {
            Project = project;
            Name = name;
            Home = root;
            EventName = @"Local\AgentDeck.Studio.Show";
            if (project.Length == 0) return;
            string key;
            using (var sha = SHA256.Create())
            {
                var digest = sha.ComputeHash(Encoding.UTF8.GetBytes(project.ToUpperInvariant()));
                key = BitConverter.ToString(digest, 0, 16).Replace("-", "");
            }
            Home = Path.Combine(root, "projects", key);
            EventName += "." + key;
        }

        public static DesktopProfile Resolve(string[] args, string localData)
        {
            var root = Path.Combine(localData, "AgentDeckStudio");
            if (args.Length == 0) return new DesktopProfile(root, "", "");

            const string syntax = "请使用 AgentProducer.exe --project \"本地项目绝对路径\" [--name \"显示名称\"]";
            if (args.Length != 2 && args.Length != 4) throw new ArgumentException(syntax);
            string project = null, name = null;
            for (int i = 0; i < args.Length; i += 2)
            {
                if (args[i] == "--project" && project == null) project = args[i + 1];
                else if (args[i] == "--name" && name == null) name = args[i + 1].Trim();
                else throw new ArgumentException(syntax);
            }
            if (project == null || (name != null && (name.Length == 0 || name.Length > 80 || name.Any(Char.IsControl))))
                throw new ArgumentException(syntax);
            // Verify before looking up an instance. A missing target must not open the last project.
            project = ProjectDirectory.Verify(project, CancellationToken.None);
            return new DesktopProfile(root, project, name ?? Path.GetFileName(project));
        }
    }
}
