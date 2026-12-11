using System.IO;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace AiroSharePlay.Core;

/// <summary>
/// Connects to the built-in AiroSharePlayService (\\.\pipe\nekodrop) that manages the
/// user-mode Wi-Fi radio and awdl0 virtual adapter for native AirDrop.
/// </summary>
public sealed class ServiceBridge : IDisposable
{
    readonly CancellationTokenSource _cts = new();
    readonly object _sendGate = new();
    readonly SemaphoreSlim _reconnectNow = new(0, 1);

    sealed record Command(string Line, TaskCompletionSource<bool>? Written);
    static readonly Command ClientOpen = new("""{"do":"client-open"}""", null);
    static readonly Command ClientQuit = new("""{"do":"client-quit"}""", null);

    ChannelWriter<Command>? _outbox;
    int _started;
    volatile TaskCompletionSource<bool>? _quitAck;

    public event Action<JsonObject>? State;
    public event Action<bool>? Connected;
    public event Action<JsonObject>? Reply;

    public JsonObject? LastState { get; private set; }
    public bool IsConnected { get; private set; }

    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) == 0) _ = Task.Run(Loop);
    }

    async Task Loop()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                using var pipe = new NamedPipeClientStream(".", "nekodrop", PipeDirection.InOut, PipeOptions.Asynchronous);
                await pipe.ConnectAsync(3000, _cts.Token);
                if (!IsTrustedPipeServer(pipe))
                {
                    AppLogger.Write("service", "Refused untrusted \\\\.\\pipe\\nekodrop server");
                    await Task.Delay(2000, _cts.Token);
                    continue;
                }

                using var session = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
                var queue = Channel.CreateBounded<Command>(new BoundedChannelOptions(64) { SingleReader = true });
                var sender = WriteCommands(pipe, queue, session.Token);
                lock (_sendGate)
                {
                    _outbox = queue.Writer;
                    queue.Writer.TryWrite(_quitAck is null ? ClientOpen : ClientQuit);
                }

                try
                {
                    IsConnected = true;
                    Connected?.Invoke(true);
                    while (await reader.ReadLineAsync(session.Token) is string line)
                    {
                        if (JsonNode.Parse(line) is not JsonObject o) continue;
                        var ev = (string?)o["event"];
                        if (ev == "state")
                        {
                            LastState = o;
                            State?.Invoke(o);
                        }
                        else if (ev == "client-quit")
                        {
                            _quitAck?.TrySetResult(true);
                        }
                        else
                        {
                            Reply?.Invoke(o);
                        }
                    }
                }
                finally
                {
                    lock (_sendGate) _outbox = null;
                    queue.Writer.TryComplete();
                    session.Cancel();
                    await sender;
                }
            }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested) { break; }
            catch (Exception) { }

            IsConnected = false;
            Connected?.Invoke(false);
            try { await _reconnectNow.WaitAsync(2500, _cts.Token); } catch (OperationCanceledException) { break; }
        }
    }

    static async Task WriteCommands(NamedPipeClientStream pipe, Channel<Command> queue, CancellationToken token)
    {
        Command? current = null;
        try
        {
            await foreach (var cmd in queue.Reader.ReadAllAsync(token))
            {
                current = cmd;
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                var bytes = Encoding.UTF8.GetBytes(cmd.Line + "\n");
                await pipe.WriteAsync(bytes.AsMemory(), timeout.Token);
                cmd.Written?.TrySetResult(true);
                current = null;
            }
        }
        catch (IOException) { }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        finally
        {
            queue.Writer.TryComplete();
            current?.Written?.TrySetResult(false);
            while (queue.Reader.TryRead(out var pending)) pending.Written?.TrySetResult(false);
            pipe.Dispose();
        }
    }

    bool TrySend(JsonObject command, TaskCompletionSource<bool>? written = null)
    {
        lock (_sendGate)
        {
            return !_cts.IsCancellationRequested && _quitAck is null && _outbox is { } writer &&
                   writer.TryWrite(new Command(command.ToJsonString(), written));
        }
    }

    public async Task<bool> QuitAsync()
    {
        TaskCompletionSource<bool> ack;
        ChannelWriter<Command>? writer = null;
        lock (_sendGate)
        {
            if (_quitAck is null)
            {
                _quitAck = new(TaskCreationOptions.RunContinuationsAsynchronously);
                writer = _outbox;
                _reconnectNow.Release();
            }
            ack = _quitAck;
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            if (writer is not null)
            {
                try { await writer.WriteAsync(ClientQuit, timeout.Token); }
                catch (ChannelClosedException) { }
            }
            return await ack.Task.WaitAsync(timeout.Token);
        }
        catch (OperationCanceledException) { return false; }
    }

    public void Wake(bool retry = false, bool fromBle = false) =>
        TrySend(new JsonObject { ["do"] = "wake", ["retry"] = retry, ["fromBle"] = fromBle });

    public void Touch() => TrySend(new JsonObject { ["do"] = "touch" });
    public void SetPanelVisible(bool visible) => TrySend(new JsonObject { ["do"] = "panel-visible", ["on"] = visible });
    public void TransferDone() => TrySend(new JsonObject { ["do"] = "transfer-done" });
    public void RequestStatus() => TrySend(new JsonObject { ["do"] = "status" });

    public Task<bool> SetModeAsync(string mode)
    {
        var written = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        return TrySend(new JsonObject { ["do"] = "mode", ["mode"] = mode }, written)
            ? written.Task
            : Task.FromResult(false);
    }

    static readonly SecurityIdentifier LocalSystemSid = new(WellKnownSidType.LocalSystemSid, null);
    static readonly SecurityIdentifier AdministratorsSid = new(WellKnownSidType.BuiltinAdministratorsSid, null);

    static bool IsTrustedPipeServer(NamedPipeClientStream pipe)
    {
        try
        {
            var owner = pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
            return owner is not null && (owner == LocalSystemSid || owner == AdministratorsSid);
        }
        catch (Exception) { return false; }
    }

    public void Dispose() => _cts.Cancel();
}
