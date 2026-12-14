using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace AgentDeck
{
    static class MemoryTests
    {
        static void Check(bool valid, string message)
        {
            if (!valid) throw new Exception(message);
        }

        static void TestQueue()
        {
            string name = @"Local\AgentDeck.Test." + Guid.NewGuid().ToString("N");
            var queued = new ManualResetEventSlim();
            var next = new ManualResetEventSlim();
            var cancel = new CancellationTokenSource();
            Task later;
            using (var owner = MemorySlot.Acquire(name, CancellationToken.None, () => { throw new Exception("First should own"); }))
            {
                var cancelled = Task.Run(() => {
                    try
                    {
                        using (MemorySlot.Acquire(name, cancel.Token, () => queued.Set()))
                            throw new Exception("Queued task ran");
                    }
                    catch (OperationCanceledException) {}
                });
                Check(queued.Wait(4000), "Missing queue notification");
                cancel.Cancel();
                Check(cancelled.Wait(4000), "Queued cancellation");
                queued.Reset();
                later = Task.Run(() => {
                    using (MemorySlot.Acquire(name, CancellationToken.None, () => queued.Set())) next.Set();
                });
                Check(queued.Wait(4000) && !next.IsSet, "Concurrent low-memory tasks");
            }
            Check(later.Wait(4000) && next.IsSet, "Queued task not resumed after release");
            Console.WriteLine("PASS exclusive slot, queue cancellation and continuation");
        }

        public static void Main()
        {
            const ulong gb = 1024UL * 1024 * 1024;
            var home = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(),"deck-memory-" + Guid.NewGuid().ToString("N"))).FullName;
            bool warning = false;
            Action<string> warn = text => warning = true;
            var policy = new MemoryPolicy(home, warn, 8 * gb);
            Check(policy.Low && MemoryPolicy.Enabled("auto", 4 * gb), "8 and 4 GB detection");
            Check(!MemoryPolicy.Enabled("auto", 0) && !MemoryPolicy.Enabled("auto", 8 * gb + 1), "Unknown or larger memory");
            Check(!MemoryPolicy.Enabled("standard", 8 * gb) && MemoryPolicy.Enabled("low", 16 * gb), "Manual choice");
            var limits = Json.Read<Map>(Json.Encode(policy.Snapshot(12)));
            Check(Convert.ToInt32(limits.Get("parallel")) == 1 && limits.Str("mode") == "auto", "Automatic effective limit");
            policy.Save("standard");
            var reopened = new MemoryPolicy(home, warn, 8 * gb);
            Check(!reopened.Low && Convert.ToInt32(Json.Read<Map>(Json.Encode(reopened.Snapshot(12))).Get("parallel")) == 12, "Restored limits");
            reopened.Save("low");
            Check(new MemoryPolicy(home, warn, 32 * gb).Low && !warning, "Saved low mode");
            File.WriteAllText(Path.Combine(home,"performance.json"), "{}");
            Check(new MemoryPolicy(home, warn, 8 * gb).Low && warning, "Corrupt settings fallback");
            var real = new MemoryPolicy(Path.GetTempPath() + Guid.NewGuid().ToString("N"), warn);
            Console.WriteLine("PASS 4/8/16/32 GB simulation, manual modes, persisted choice, fallback. System " + Json.Encode(real.Snapshot(3)));
            TestQueue();
        }
    }
}
