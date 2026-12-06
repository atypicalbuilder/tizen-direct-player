// The TV's own remote keys from the phone (volume up/down, mute), over Samsung's remote socket. Opening that socket
// takes anywhere from a moment to 17 s on the RU7100, so one connection stays open while keys are being pressed and
// closes after a minute without any. Presses made while it connects wait in a short queue and go out in order. A held
// button is a Press and a Release, so the TV repeats the key at its own pace, exactly like a held remote button.
using System;
using System.Collections.Generic;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;

namespace Direct.Phone.Client
{
    public static class TvKeys
    {
        public const string Click = "Click", Press = "Press", Release = "Release";
        public const string VolumeUp = "KEY_VOLUP";
        public const string VolumeDown = "KEY_VOLDOWN";
        public const string Mute = "KEY_MUTE";
    }

    public sealed class SamsungKeys : IDisposable
    {
        /// Presses beyond this many waiting are dropped (a held button while the TV is slow to accept).
        public const int MaxQueued = 12;
        private readonly SamsungTv tv;
        private readonly Func<string> host;
        private readonly object gate = new object();
        private readonly Queue<(string Cmd, string Key)> queue = new Queue<(string Cmd, string Key)>();
        private string held;
        private CancellationTokenSource holdLimit;
        private readonly SemaphoreSlim pressed = new SemaphoreSlim(0);
        private readonly CancellationTokenSource life = new CancellationTokenSource();
        private bool running;

        public SamsungKeys(SamsungTv tv, Func<string> host)
        {
            this.tv = tv ?? throw new ArgumentNullException(nameof(tv));
            this.host = host ?? throw new ArgumentNullException(nameof(host));
        }

        /// A held key is released on its own after this long, so a lost finger-up can't keep the volume climbing.
        public TimeSpan MaxHold { get; set; } = TimeSpan.FromSeconds(8);
        /// How long the socket stays open after the last press.
        public TimeSpan IdleClose { get; set; } = TimeSpan.FromSeconds(60);
        /// The socket could not be opened (the TV is off, nobody chose Allow, or it refused the phone); the waiting
        /// presses were dropped. Raised on a worker thread.
        public event Action<LaunchResult> Failed;
        /// Every key the TV was sent, in order: "KEY_VOLUP" for a tap, "Press KEY_VOLUP" / "Release KEY_VOLUP" for a hold
        /// (raised on a worker thread).
        public event Action<string> Sent;

        /// One tap of the key.
        public void Press(string key) => Enqueue(TvKeys.Click, key);

        /// Holds the key down until Release (or MaxHold): the TV repeats it like a held remote button.
        public void Hold(string key)
        {
            if (string.IsNullOrEmpty(key)) return;
            Release();
            CancellationTokenSource limit;
            lock (gate)
            {
                held = key;
                holdLimit = limit = new CancellationTokenSource();
            }
            Enqueue(TvKeys.Press, key);
            Task.Delay(MaxHold, limit.Token).ContinueWith(t => { if (!t.IsCanceled) Release(); }, TaskScheduler.Default);
        }

        /// Lets go of the held key, if any.
        public void Release()
        {
            string key;
            lock (gate)
            {
                key = held;
                held = null;
                holdLimit?.Cancel();
                holdLimit = null;
            }
            if (key != null) Enqueue(TvKeys.Release, key, always: true);
        }

        private void Enqueue(string cmd, string key, bool always = false)
        {
            if (string.IsNullOrEmpty(key)) return;
            lock (gate)
            {
                // A release always goes in, even past the cap: the TV must not keep a key down.
                if (life.IsCancellationRequested || (!always && queue.Count >= MaxQueued)) return;
                queue.Enqueue((cmd, key));
                if (!running)
                {
                    running = true;
                    Task.Run(PumpAsync);
                    return;
                }
            }
            pressed.Release();
        }

        private async Task PumpAsync()
        {
            ClientWebSocket socket = null;
            var failedSends = 0;
            try
            {
                while (true)
                {
                    (string Cmd, string Key)? next;
                    lock (gate)
                    {
                        if (queue.Count == 0) next = null;
                        else next = queue.Peek();
                    }
                    if (next == null)
                    {
                        // Nothing to send: wait for the next press, or close after IdleClose.
                        var more = await pressed.WaitAsync(IdleClose, life.Token).ConfigureAwait(false);
                        if (more) continue;
                        lock (gate)
                        {
                            if (queue.Count > 0) continue;
                            running = false;
                        }
                        return;
                    }

                    if (socket == null || socket.State != WebSocketState.Open)
                    {
                        socket?.Dispose();
                        socket = null;
                        var target = host();
                        var (opened, result) = target == null
                            ? ((ClientWebSocket)null, LaunchResult.Unreachable)
                            : await tv.OpenRemoteAsync(target, tv.AllowWait, life.Token).ConfigureAwait(false);
                        if (opened == null)
                        {
                            lock (gate) queue.Clear();
                            Failed?.Invoke(result);
                            continue;
                        }
                        socket = opened;
                        _ = DrainAsync(socket);
                    }

                    try
                    {
                        var bytes = System.Text.Encoding.UTF8.GetBytes(SamsungRemote.KeyMessage(next.Value.Key, next.Value.Cmd));
                        using (var cts = CancellationTokenSource.CreateLinkedTokenSource(life.Token))
                        {
                            cts.CancelAfter(TimeSpan.FromSeconds(3));
                            await socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, cts.Token).ConfigureAwait(false);
                        }
                        lock (gate) if (queue.Count > 0) queue.Dequeue();
                        failedSends = 0;
                        Sent?.Invoke(next.Value.Cmd == TvKeys.Click ? next.Value.Key : next.Value.Cmd + " " + next.Value.Key);
                    }
                    catch (Exception error) when (!life.IsCancellationRequested && (error is WebSocketException || error is OperationCanceledException || error is ObjectDisposedException))
                    {
                        // The TV closed the socket (it went to standby, or dropped an idle client): reconnect once
                        // for the same key on the next turn of the loop.
                        socket.Dispose();
                        socket = null;
                        if (++failedSends >= 2)
                        {
                            // A fresh socket failed too: give up on what's waiting rather than loop.
                            failedSends = 0;
                            lock (gate) queue.Clear();
                            Failed?.Invoke(LaunchResult.Unreachable);
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (life.IsCancellationRequested) { }
            finally
            {
                lock (gate) running = false;
                if (socket != null)
                {
                    try
                    {
                        using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1)))
                            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "", cts.Token).ConfigureAwait(false);
                    }
                    catch (Exception) { }
                    socket.Dispose();
                }
            }
        }

        /// Reads whatever the TV sends so the socket notices when the TV closes it.
        private static async Task DrainAsync(ClientWebSocket socket)
        {
            try
            {
                while (socket.State == WebSocketState.Open)
                    if (await SamsungTv.ReceiveAsync(socket, CancellationToken.None).ConfigureAwait(false) == null) break;
            }
            catch (Exception) { }
        }

        public void Dispose()
        {
            lock (gate) holdLimit?.Cancel();
            life.Cancel();
            pressed.Release();
        }
    }
}
