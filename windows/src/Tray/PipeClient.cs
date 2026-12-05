using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace DevCon.Tray
{
    /// <summary>An error that goes back to the page as {error, code, status, ...}.</summary>
    sealed class ShellError : Exception
    {
        public string Code { get; }
        public int Status { get; }
        public JsonElement Data { get; }
        public ShellError(string code, string message, int status = 0, JsonElement data = default) : base(message) { Code = code; Status = status; Data = data; }

        public object ToReply()
        {
            var d = new Dictionary<string, object>();
            if (Data.ValueKind == JsonValueKind.Object) foreach (var p in Data.EnumerateObject()) d[p.Name] = p.Value;
            d["error"] = Message; d["code"] = Code;
            if (Status != 0) d["status"] = Status;
            return d;
        }
    }

    /// <summary>The tray's side of \\.\pipe\DevConHost (see Host.PipeServer). Reconnects forever.</summary>
    sealed class PipeClient : IDisposable
    {
        public event Action<string, JsonElement> Event;
        public event Action<bool> ConnectedChanged;
        public bool Connected { get; private set; }

        readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> pending = new ConcurrentDictionary<string, TaskCompletionSource<JsonElement>>();
        readonly CancellationTokenSource cts = new CancellationTokenSource();
        readonly SemaphoreSlim writeLock = new SemaphoreSlim(1, 1);
        StreamWriter writer;
        int seq;

        public void Start() => _ = Task.Run(Loop);

        async Task Loop()
        {
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    using var p = new NamedPipeClientStream(".", Const.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
                    await p.ConnectAsync(3000, cts.Token);
                    using var reader = new StreamReader(p, Encoding.UTF8);
                    writer = new StreamWriter(p, new UTF8Encoding(false)) { AutoFlush = true };
                    SetConnected(true);
                    while (!cts.IsCancellationRequested)
                    {
                        var line = await reader.ReadLineAsync(cts.Token);
                        if (line == null) break;
                        JsonElement m;
                        try { m = J.Parse(line); } catch { continue; }
                        var re = m.Str("re");
                        if (re != null)
                        {
                            if (pending.TryRemove(re, out var tcs))
                            {
                                if (m.Bool("ok")) tcs.TrySetResult(m.Prop("data"));
                                else
                                {
                                    var d = m.Prop("data");
                                    tcs.TrySetException(new ShellError(d.Str("code") ?? "error", d.Str("error") ?? "Failed", 0, d));
                                }
                            }
                        }
                        else if (m.Str("ev") != null)
                        {
                            try { Event?.Invoke(m.Str("ev"), m.Prop("data")); } catch (Exception e) { Log.Write("pipe event: " + e); }
                        }
                    }
                }
                catch (OperationCanceledException) when (cts.IsCancellationRequested) { break; }
                catch (TimeoutException) { }
                catch (Exception e) { if (Connected) Log.Write("pipe: " + e.Message); }
                writer = null;
                SetConnected(false);
                foreach (var k in pending.Keys.ToList())
                    if (pending.TryRemove(k, out var t)) t.TrySetException(new ShellError("host_offline", "Lost the connection to the DevCon Host service"));
                try { await Task.Delay(3000, cts.Token); } catch { break; }
            }
        }

        void SetConnected(bool c)
        {
            if (Connected == c) return;
            Connected = c;
            try { ConnectedChanged?.Invoke(c); } catch { }
        }

        public async Task<JsonElement> Call(string op, object args = null, int timeoutMs = 20000)
        {
            var w = writer;
            if (!Connected || w == null) throw new ShellError("host_offline", "The DevCon Host service isn't running on this PC (reinstall or start the \"DevCon Host\" service).");
            var id = Interlocked.Increment(ref seq).ToString();
            var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            pending[id] = tcs;
            await writeLock.WaitAsync();
            try { await w.WriteLineAsync(J.S(new { id, op, args = args ?? new { } })); }
            finally { writeLock.Release(); }
            var done = await Task.WhenAny(tcs.Task, Task.Delay(timeoutMs));
            if (done != tcs.Task) { pending.TryRemove(id, out _); throw new ShellError("busy", "The DevCon Host service didn't answer"); }
            return await tcs.Task;
        }

        public void Dispose() { cts.Cancel(); }
    }
}
