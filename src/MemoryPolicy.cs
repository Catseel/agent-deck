using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace AgentDeck
{
    // Machine-specific preferences live outside the portable team configuration.
    sealed class MemoryPolicy
    {
        [StructLayout(LayoutKind.Sequential)]
        struct MemoryStatus
        {
            public uint length, load;
            public ulong totalPhysical, availablePhysical, totalPageFile, availablePageFile;
            public ulong totalVirtual, availableVirtual, availableExtended;
        }

        [DllImport("kernel32.dll")]
        static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);

        static ulong PhysicalBytes()
        {
            var status = new MemoryStatus { length = (uint)Marshal.SizeOf(typeof(MemoryStatus)) };
            return GlobalMemoryStatusEx(ref status) ? status.totalPhysical : 0;
        }

        readonly string file;
        readonly ulong bytes;
        string mode = "auto";
        public bool Low { get { return Enabled(mode, bytes); } }

        internal static bool Enabled(string choice, ulong total)
        {
            return choice == "low" || (choice == "auto" && total != 0 && total <= 8UL * 1024 * 1024 * 1024);
        }

        static bool Valid(string choice)
        {
            return choice == "auto" || choice == "low" || choice == "standard";
        }

        public MemoryPolicy(string home, Action<string> warning, ulong? physicalBytes = null)
        {
            file = Path.Combine(home, "performance.json");
            bytes = physicalBytes ?? PhysicalBytes();
            if (!File.Exists(file)) return;
            try
            {
                var choice = Json.Read<Map>(File.ReadAllText(file)).Str("mode");
                if (!Valid(choice)) throw new InvalidDataException();
                mode = choice;
            }
            catch (Exception) { warning("无法读取内存设置，本次使用自动模式。"); }
        }

        public void Save(string choice)
        {
            Json.Require(Valid(choice), "请选择有效的内存模式");
            Json.Save(file, new { mode = choice });
            mode = choice;
        }

        public object Snapshot(int requested)
        {
            return new { mode, low = Low, physicalMiB = bytes / 1048576, parallel = Low ? 1 : requested };
        }
    }

    // One task or initialization at a time across low-memory windows in the same
    // Windows session. A mutex is released by Windows even if its owner crashes.
    sealed class MemorySlot : IDisposable
    {
        Mutex mutex;

        public static MemorySlot Enter(bool low, CancellationToken token, Action waiting)
        {
            if (!low) return null;
            return Acquire(@"Local\AgentDeck.Studio.LowMemory", token, waiting);
        }

        internal static MemorySlot Acquire(string name, CancellationToken token, Action waiting)
        {
            token.ThrowIfCancellationRequested();
            var slot = new MemorySlot { mutex = new Mutex(false, name) };
            try
            {
                if (!slot.mutex.WaitOne(0))
                {
                    waiting();
                    if (WaitHandle.WaitAny(new WaitHandle[] { token.WaitHandle, slot.mutex }) == 0)
                        throw new OperationCanceledException(token);
                }
            }
            catch (AbandonedMutexException) { /* This thread now owns the abandoned mutex. */ }
            catch { slot.mutex.Dispose(); throw; }
            return slot;
        }

        public void Dispose()
        {
            if (mutex == null) return;
            mutex.ReleaseMutex();
            mutex.Dispose();
            mutex = null;
        }
    }
}
