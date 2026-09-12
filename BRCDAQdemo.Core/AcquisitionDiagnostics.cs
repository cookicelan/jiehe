using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace BRCDAQdemo.Core
{
    // Opt-in, bounded, background-written telemetry. Never controls hardware or changes a result.
    public static class AcquisitionDiagnostics
    {
        private static readonly ConcurrentQueue<string> Pending = new ConcurrentQueue<string>();
        private static readonly ConcurrentDictionary<int, string> Processes = new ConcurrentDictionary<int, string>();
        private static readonly object FileLock = new object();
        private static readonly string LogPath;
        private static int _queued;
        private static long _dropped;
        public static bool Enabled { get; }

        static AcquisitionDiagnostics()
        {
            try
            {
                Enabled = File.Exists(Path.Combine(AppContext.BaseDirectory, "diagnostics.enabled"));
                if (!Enabled) return;
                using (var process = Process.GetCurrentProcess())
                {
                    LogPath = Path.Combine(AppContext.BaseDirectory, "logs", "diagnostics",
                        DateTime.Now.ToString("yyyyMMdd_HHmmss_fff", CultureInfo.InvariantCulture) + "_" + process.Id + ".log");
                    Processes[process.Id] = "application";
                }
                var writer = new Thread(WriterLoop) { IsBackground = true, Name = "Acquisition diagnostics writer" };
                writer.Start();
                AppDomain.CurrentDomain.ProcessExit += (_, __) => Flush();
                Event("diagnostics.started", "runtime=" + Environment.Version + "; logical_processors=" + Environment.ProcessorCount);
            }
            catch { Enabled = false; }
        }

        public static void Event(string name, string detail = "")
        {
            if (!Enabled) return;
            try
            {
                if (Interlocked.Increment(ref _queued) > 8192)
                {
                    Interlocked.Decrement(ref _queued);
                    Interlocked.Increment(ref _dropped);
                    return;
                }
                Pending.Enqueue(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)
                    + "\t" + Stopwatch.GetTimestamp() + "\tthread=" + Thread.CurrentThread.ManagedThreadId
                    + "\t" + name + "\t" + Escape(detail));
            }
            catch { }
        }

        public static void Error(string name, Exception error) => Event(name, error.ToString());
        private static string Escape(string text) => (text ?? "").Replace("\\", "\\\\").Replace("\r", "\\r").Replace("\n", "\\n").Replace("\t", "\\t");
        private static string Milliseconds(long begin, long end) => ((end - begin) * 1000d / Stopwatch.Frequency).ToString("F3", CultureInfo.InvariantCulture);

        public static IDisposable Measure(string name, string detail = "") => Enabled ? new Timing(name, detail) : EmptyTiming.Instance;

        public static void Completed(string name, long begin, double minimumMilliseconds = 0)
        {
            if (!Enabled) return;
            long end = Stopwatch.GetTimestamp();
            if ((end - begin) * 1000d / Stopwatch.Frequency >= minimumMilliseconds)
                Event(name, "elapsed_ms=" + Milliseconds(begin, end));
        }

        // Capture worker queueing, native-call time and the caller's context-resume delay separately.
        public static async Task<T> RunAsync<T>(string name, Func<T> operation, CancellationToken token, string detail = "")
        {
            if (!Enabled) return await Task.Run(operation, token);
            long queued = Stopwatch.GetTimestamp(), started = 0, finished = 0;
            Event(name + ".queued", detail);
            try
            {
                return await Task.Run(() =>
                {
                    started = Stopwatch.GetTimestamp();
                    Event(name + ".begin", detail + "; worker_queue_ms=" + Milliseconds(queued, started));
                    try { return operation(); }
                    catch (Exception ex) { Error(name + ".error", ex); throw; }
                    finally
                    {
                        finished = Stopwatch.GetTimestamp();
                        Event(name + ".end", detail + "; operation_ms=" + Milliseconds(started, finished));
                    }
                }, token);
            }
            finally
            {
                long resumed = Stopwatch.GetTimestamp();
                Event(name + ".resumed", detail + "; total_ms=" + Milliseconds(queued, resumed)
                    + "; context_resume_ms=" + (finished == 0 ? "not_executed" : Milliseconds(finished, resumed))
                    + "; cancellation_requested=" + token.IsCancellationRequested);
            }
        }

        public static Task RunAsync(string name, Action operation, CancellationToken token, string detail = "") =>
            RunAsync(name, () => { operation(); return true; }, token, detail);

        public static void TrackProcess(Process process, string role)
        {
            if (!Enabled || process == null) return;
            try { Processes[process.Id] = role; Event("process.tracked", "role=" + role + "; pid=" + process.Id); }
            catch { }
        }

        private static void WriterLoop()
        {
            while (true)
            {
                try { SampleResources(); Flush(); }
                catch { }
                Thread.Sleep(1000);
            }
        }

        private static void SampleResources()
        {
            foreach (KeyValuePair<int, string> item in Processes)
            {
                try
                {
                    using (var process = Process.GetProcessById(item.Key))
                    {
                        Event("resources.process", "role=" + item.Value + "; pid=" + item.Key
                            + "; cpu_total_ms=" + process.TotalProcessorTime.TotalMilliseconds.ToString("F0", CultureInfo.InvariantCulture)
                            + "; working_bytes=" + process.WorkingSet64 + "; private_bytes=" + process.PrivateMemorySize64
                            + "; threads=" + process.Threads.Count + "; handles=" + process.HandleCount);
                    }
                }
                catch { Processes.TryRemove(item.Key, out _); }
            }
            ThreadPool.GetAvailableThreads(out int workers, out int io);
            ThreadPool.GetMaxThreads(out int maxWorkers, out int maxIo);
            Event("resources.runtime", "worker_available=" + workers + "; worker_max=" + maxWorkers
                + "; io_available=" + io + "; io_max=" + maxIo + "; managed_bytes=" + GC.GetTotalMemory(false)
                + "; gc0=" + GC.CollectionCount(0) + "; gc1=" + GC.CollectionCount(1) + "; gc2=" + GC.CollectionCount(2));
            try
            {
                var memory = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
                if (GlobalMemoryStatusEx(ref memory))
                    Event("resources.memory", "load_percent=" + memory.Load + "; physical_total_bytes=" + memory.TotalPhysical
                        + "; physical_available_bytes=" + memory.AvailablePhysical + "; commit_available_bytes=" + memory.AvailablePageFile);
            }
            catch { }
        }

        public static void Flush()
        {
            if (!Enabled) return;
            try
            {
                lock (FileLock)
                {
                    var text = new StringBuilder();
                    while (Pending.TryDequeue(out string line))
                    {
                        Interlocked.Decrement(ref _queued);
                        text.AppendLine(line);
                    }
                    long dropped = Interlocked.Exchange(ref _dropped, 0);
                    if (dropped != 0) text.AppendLine("diagnostics.dropped=" + dropped);
                    if (text.Length == 0) return;
                    Directory.CreateDirectory(Path.GetDirectoryName(LogPath));
                    File.AppendAllText(LogPath, text.ToString(), Encoding.UTF8);
                }
            }
            catch { }
        }

        private sealed class Timing : IDisposable
        {
            private readonly string _name, _detail;
            private readonly long _started = Stopwatch.GetTimestamp();
            public Timing(string name, string detail) { _name = name; _detail = detail; Event(name + ".begin", detail); }
            public void Dispose() => Event(_name + ".end", _detail + "; elapsed_ms=" + Milliseconds(_started, Stopwatch.GetTimestamp()));
        }
        private sealed class EmptyTiming : IDisposable
        {
            public static readonly EmptyTiming Instance = new EmptyTiming();
            public void Dispose() { }
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct MemoryStatus
        {
            public uint Length, Load;
            public ulong TotalPhysical, AvailablePhysical, TotalPageFile, AvailablePageFile, TotalVirtual, AvailableVirtual, AvailableExtendedVirtual;
        }
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
    }
}
