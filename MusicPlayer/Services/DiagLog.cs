using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;

namespace MusicPlayer.Services
{
    internal static class DiagLog
    {
        private static readonly string _logPath = Path.Combine(
            AppDomain.CurrentDomain.BaseDirectory, "diag.log");

        // 日志写入排队到后台线程落盘：歌词渲染循环每秒都会记一条诊断，
        // File.AppendAllText 的打开/写入/关闭是同步磁盘 I/O，
        // 留在 UI 线程会造成每秒一次的周期性卡顿（滚动掉帧来源之一）。
        private static readonly BlockingCollection<string> _queue = new();

        static DiagLog()
        {
            var worker = new Thread(Consume)
            {
                IsBackground = true,
                Name = "DiagLog"
            };
            worker.Start();
        }

        internal static void Log(string category, string message)
        {
            try
            {
                _queue.Add($"[{DateTime.Now:HH:mm:ss.fff}] [{category}] {message}{Environment.NewLine}");
            }
            catch { /* ignore */ }
        }

        private static void Consume()
        {
            try
            {
                foreach (var line in _queue.GetConsumingEnumerable())
                {
                    try { File.AppendAllText(_logPath, line); }
                    catch { /* ignore */ }
                }
            }
            catch { /* queue completed */ }
        }
    }
}
