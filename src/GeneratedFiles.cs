using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;

namespace AgentDeck
{
    // pnpm has long paths and junctions. Walk only real directories, never targets of links.
    static class GeneratedFiles
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct Entry
        {
            public FileAttributes flags;
            public System.Runtime.InteropServices.ComTypes.FILETIME created, accessed, written;
            public uint high, low, tag, reserved;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string name;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)] public string alternate;
        }

        [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr FindFirstFile(string path, out Entry data);
        [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool FindNextFile(IntPtr handle, out Entry data);
        [DllImport("kernel32")] static extern bool FindClose(IntPtr handle);
        [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool RemoveDirectory(string path);
        [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool DeleteFile(string path);

        public static void Plain(string path)
        {
            for (var dir = new DirectoryInfo(path); dir != null; dir = dir.Parent)
                Json.Require(dir.Exists && (dir.Attributes & FileAttributes.ReparsePoint) == 0, "路径不存在或经过目录链接 · " + dir.FullName);
        }

        public static long Size(string path)
        {
            Plain(path);
            return Visit(@"\\?\" + Path.GetFullPath(path), false);
        }

        public static void Remove(string parent, string name)
        {
            Json.Require(name == "node_modules" || name == "bin" || name == "obj", "仅可清理构建目录");
            var path = Path.Combine(parent, name);
            Plain(path);
            Visit(@"\\?\" + Path.GetFullPath(path), true);
        }

        static long Visit(string path, bool remove)
        {
            Entry file;
            var handle = FindFirstFile(path + @"\*", out file);
            if (handle == new IntPtr(-1)) throw new Win32Exception();
            long size = 0;
            try
            {
                do
                {
                    if (file.name == "." || file.name == "..") continue;
                    var child = path + "\\" + file.name;
                    bool dir = (file.flags & FileAttributes.Directory) != 0;
                    if ((file.flags & FileAttributes.ReparsePoint) == 0 && dir)
                        size += Visit(child, remove);
                    else
                    {
                        if (!dir) size += ((long)file.high << 32) + file.low;
                        if (remove && !(dir ? RemoveDirectory(child) : DeleteFile(child))) throw new Win32Exception();
                    }
                } while (FindNextFile(handle, out file));
                if (Marshal.GetLastWin32Error() != 18) throw new Win32Exception();
            }
            finally { FindClose(handle); }
            if (remove && !RemoveDirectory(path)) throw new Win32Exception();
            return size;
        }
    }
}
