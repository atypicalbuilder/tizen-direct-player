using System;
using System.Collections.Concurrent;
using System.IO;
using System.Text;
using System.Threading;

namespace Ru7100.Droid.App
{
    /// The app's log sinks on Android: logcat (tag RU7100, "player: " lines as warnings like on the TV) plus a rotating
    /// file in the data folder (app-log.txt, the previous 2 MB in app-log-previous.txt), written by one background
    /// thread so no caller ever waits on storage. Read it with `adb shell run-as org.dudi.direct cat files/app-log.txt`.
    internal static class AppLog
    {
        public const string Tag = "RU7100";
        private const string FileName = "app-log.txt";
        private const string PreviousFileName = "app-log-previous.txt";
        private const long MaxBytes = 2L * 1024 * 1024;

        private static readonly BlockingCollection<string> queue = new BlockingCollection<string>(new ConcurrentQueue<string>(), 20000);
        private static string path;
        private static Thread writer;

        /// Starts the file sink (logcat works before this).
        public static void Start(string dataDirectory)
        {
            if (writer != null) return;
            path = Path.Combine(dataDirectory, FileName);
            writer = new Thread(Write) { IsBackground = true, Name = "app-log", Priority = ThreadPriority.BelowNormal };
            writer.Start();
        }

        public static void Write(string line)
        {
            if (line == null) return;
            try
            {
                if (line.StartsWith("player: ", StringComparison.Ordinal)) Android.Util.Log.Warn(Tag, line);
                else Android.Util.Log.Info(Tag, line);
            }
            catch (Exception) { }
            if (writer != null)
                queue.TryAdd(DateTime.UtcNow.ToString("HH:mm:ss.fff") + " " + line);
        }

        /// Blocks up to `ms` for queued lines to reach the file (before a crash ends the process).
        public static void Drain(int ms)
        {
            var until = Environment.TickCount64 + ms;
            while (queue.Count > 0 && Environment.TickCount64 < until)
                Thread.Sleep(10);
        }

        private static void Write()
        {
            var buffer = new StringBuilder();
            foreach (var first in queue.GetConsumingEnumerable())
            {
                buffer.Clear().Append(first).Append('\n');
                while (buffer.Length < 64 * 1024 && queue.TryTake(out var more))
                    buffer.Append(more).Append('\n');
                try
                {
                    var info = new FileInfo(path);
                    if (info.Exists && info.Length > MaxBytes)
                    {
                        var previous = Path.Combine(Path.GetDirectoryName(path) ?? "", PreviousFileName);
                        if (File.Exists(previous)) File.Delete(previous);
                        File.Move(path, previous);
                    }
                    File.AppendAllText(path, buffer.ToString());
                }
                catch (Exception) { }
            }
        }
    }
}
