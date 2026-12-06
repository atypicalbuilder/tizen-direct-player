// What the phone remembers between runs: where the TV was, its MAC for Wake-on-LAN, the token for Samsung's remote socket, the address entered by hand, and
// the last snapshot (so Home shows something when the TV is unreachable).
using System;
using System.IO;
using Android.Content;
using Direct.Phone.Client;

namespace Direct.Phone.App
{
    public sealed class PhoneStore
    {
        private readonly ISharedPreferences prefs;
        private readonly string snapshotFile;

        public PhoneStore(Context context)
        {
            prefs = context.GetSharedPreferences("direct-phone", FileCreationMode.Private);
            snapshotFile = Path.Combine(context.FilesDir.AbsolutePath, "snapshot.json");
        }

        public TvAddress CachedAddress
        {
            get => TvAddress.Parse(prefs.GetString("tv.address", null));
            set => Put("tv.address", value?.ToString());
        }

        public TvAddress ManualAddress
        {
            get => TvAddress.Parse(prefs.GetString("tv.manual", null));
            set => Put("tv.manual", value?.ToString());
        }

        public string Mac
        {
            get => prefs.GetString("tv.mac", null);
            set { if (!string.IsNullOrEmpty(value)) Put("tv.mac", value); }
        }

        /// The token the TV issued when someone chose Allow for the phone on Samsung's remote socket.
        public string SamsungToken
        {
            get => prefs.GetString("tv.samsungToken", null);
            set { if (!string.IsNullOrEmpty(value)) Put("tv.samsungToken", value); }
        }

        public string TvName
        {
            get => prefs.GetString("tv.name", null);
            set { if (!string.IsNullOrEmpty(value)) Put("tv.name", value); }
        }

        public string SnapshotJson
        {
            get
            {
                try { return File.Exists(snapshotFile) ? File.ReadAllText(snapshotFile) : null; }
                catch (Exception) { return null; }
            }
            set
            {
                try
                {
                    var temp = snapshotFile + ".part";
                    File.WriteAllText(temp, value ?? "");
                    File.Move(temp, snapshotFile, true);
                }
                catch (Exception) { }
            }
        }

        private void Put(string key, string value)
        {
            var edit = prefs.Edit();
            if (value == null) edit.Remove(key); else edit.PutString(key, value);
            edit.Apply();
        }
    }
}
