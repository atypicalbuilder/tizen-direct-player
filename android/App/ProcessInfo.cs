using System;
using System.IO;
using System.Linq;
using System.Threading;
using Android.App;
using Android.Content;
using Android.OS;
using Ru7100.Core.App;

namespace Ru7100.Droid.App
{
    /// Process and storage facts for dev.diagnostics, in the same shape as the TV's (Program.cs).
    internal static class ProcessInfo
    {
        public const string CrashFile = "last-crash.txt";
        private static long expectedUnobserved;
        private static object device;

        public static ExitHistory.Summary PreviousExit { get; set; }
        /// Android's own record of how the previous process ended (API 30+), e.g. "low memory" or "crash".
        public static string PreviousExitReason { get; set; }

        public static long ExpectedUnobserved => Interlocked.Read(ref expectedUnobserved);
        public static void CountExpectedUnobserved() => Interlocked.Increment(ref expectedUnobserved);

        /// Resident memory of this process in MB (/proc/self/status VmRSS), or -1.
        public static int ReadRssMb()
        {
            try
            {
                foreach (var line in File.ReadLines("/proc/self/status"))
                    if (line.StartsWith("VmRSS:", StringComparison.Ordinal))
                        return int.Parse(line.Substring(6).Trim().Split(' ')[0]) / 1024;
            }
            catch (Exception) { }
            return -1;
        }

        public static string ReadLastCrash(string data)
        {
            try { var path = Path.Combine(data, CrashFile); return File.Exists(path) ? File.ReadAllText(path) : null; }
            catch (Exception error) { return "unreadable: " + error.Message; }
        }

        /// Free space and the app's own disk use per data subfolder (MB).
        public static object StorageReport(string data)
        {
            long Size(string dir)
            {
                try { return new DirectoryInfo(dir).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length); }
                catch (Exception) { return -1; }
            }
            try
            {
                var folders = Directory.GetDirectories(data).ToDictionary(Path.GetFileName, d => Size(d) / (1024 * 1024));
                var files = Directory.GetFiles(data).Sum(f => new FileInfo(f).Length) / (1024 * 1024);
                var stat = new StatFs(data);
                return new { freeMb = stat.AvailableBytes / (1024 * 1024), totalMb = stat.TotalBytes / (1024 * 1024), dataFoldersMb = folders, dataFilesMb = files };
            }
            catch (Exception error) { return new { error = error.Message }; }
        }

        public static string ReadSystemExitReason(Context context)
        {
            if (Build.VERSION.SdkInt < BuildVersionCodes.R) return null;
            try
            {
                var manager = context.GetSystemService(Context.ActivityService) as ActivityManager;
                var reasons = manager?.GetHistoricalProcessExitReasons(context.PackageName, 0, 1);
                if (reasons == null || reasons.Count == 0) return null;
                var last = reasons[0];
                return last.Reason + (string.IsNullOrEmpty(last.Description) ? "" : " " + last.Description) +
                    " at " + DateTimeOffset.FromUnixTimeMilliseconds(last.Timestamp).UtcDateTime.ToString("O");
            }
            catch (Exception error) { return "unreadable: " + error.Message; }
        }

        public static object Device(Context context)
        {
            if (device != null) return device;
            string audio = null;
            bool lowRam = false;
            try { audio = AndroidX.Media3.ExoPlayer.Audio.AudioCapabilities.GetCapabilities(context)?.ToString(); } catch (Exception) { }
            try { lowRam = (context.GetSystemService(Context.ActivityService) as ActivityManager)?.IsLowRamDevice == true; } catch (Exception) { }
            return device = new
            {
                model = Build.Manufacturer + " " + Build.Model,
                sdk = (int)Build.VERSION.SdkInt,
                abi = Build.SupportedAbis?.FirstOrDefault(),
                is64Bit = System.Environment.Is64BitProcess,
                lowRam,
                audioCapabilities = audio,
            };
        }
    }
}
