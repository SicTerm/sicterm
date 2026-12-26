using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32.SafeHandles;

namespace Sic.RigDriver;

/// <summary>A call the rig refused: its code and reason, as the rig answered them.</summary>
internal sealed class RigCallException(string method, string code, string message, JsonNode? details) : Exception(method + ": " + code + ": " + message)
{
    public string Method { get; } = method;
    public string Code { get; } = code;
    public string Reason { get; } = message;
    public JsonNode? Details { get; } = details;
}

/// <summary>
/// The driver's end of the rig pipe: the current user's alone (<see cref="PipeOptions.CurrentUserOnly"/>), served by the very process
/// the driver started (checked with GetNamedPipeServerProcessId, so a pipe another process opened first under the name is refused),
/// one JSON line out and one back per call, each with a time limit.
/// </summary>
internal sealed class RigClient : IAsyncDisposable
{
    private const int MaxLine = 4 << 20;
    private readonly NamedPipeClientStream _pipe;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private int _next;

    private RigClient(NamedPipeClientStream pipe) => _pipe = pipe;

    /// <summary>Connects within <paramref name="budget"/>, while <paramref name="process"/> runs; the pipe's server must be that process.</summary>
    public static async Task<RigClient> ConnectAsync(string pipeName, RigProcess process, TimeSpan budget, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + budget;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!process.Running) throw new RigCallException("connect", "exited", "SicTerm exited before it opened the rig pipe.", null);
            var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            try
            {
                await pipe.ConnectAsync(500, cancellationToken).ConfigureAwait(false);
                if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var server) || server != (uint)process.Id)
                {
                    await pipe.DisposeAsync().ConfigureAwait(false);
                    throw new RigCallException("connect", "wrong_server", "The rig pipe is served by another process than the SicTerm the driver started.", null);
                }
                return new RigClient(pipe);
            }
            catch (TimeoutException)
            {
                await pipe.DisposeAsync().ConfigureAwait(false);
                if (DateTime.UtcNow >= deadline) throw new TimeoutException("SicTerm did not open the rig pipe within " + budget.TotalSeconds + " seconds.");
            }
            catch (IOException)
            {
                // The single instance is busy or between clients: try again shortly.
                await pipe.DisposeAsync().ConfigureAwait(false);
                if (DateTime.UtcNow >= deadline) throw new TimeoutException("The rig pipe stayed busy for " + budget.TotalSeconds + " seconds.");
                await Task.Delay(200, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Calls <paramref name="method"/>; its result, or a <see cref="RigCallException"/> with the rig's code and reason.</summary>
    public async Task<JsonNode?> CallAsync(string method, JsonObject? parameters, TimeSpan timeout, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(timeout);
            var id = "d" + Interlocked.Increment(ref _next);
            var request = new JsonObject { ["id"] = id, ["method"] = method, ["params"] = parameters ?? new JsonObject() };
            try
            {
                await _pipe.WriteAsync(Encoding.UTF8.GetBytes(request.ToJsonString() + "\n"), limit.Token).ConfigureAwait(false);
                await _pipe.FlushAsync(limit.Token).ConfigureAwait(false);
                var line = await ReadLineAsync(limit.Token).ConfigureAwait(false) ?? throw new RigCallException(method, "closed", "SicTerm closed the rig pipe.", null);
                var answer = JsonNode.Parse(line) as JsonObject ?? throw new RigCallException(method, "bad_answer", "The rig's answer was not a JSON object.", null);
                if (answer["id"]?.GetValueKind() != JsonValueKind.String || answer["id"]!.GetValue<string>() != id)
                    throw new RigCallException(method, "bad_answer", "The rig answered another request.", null);
                if (answer["ok"]?.GetValueKind() == JsonValueKind.True) return answer["result"];
                throw new RigCallException(method, Str(answer, "code") ?? "failed", Str(answer, "error") ?? "Refused.", answer["details"]?.DeepClone());
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException(method + " got no answer within " + timeout.TotalSeconds + " seconds.");
            }
        }
        finally { _gate.Release(); }
    }

    private readonly byte[] _chunk = new byte[64 * 1024];
    private readonly MemoryStream _pending = new();

    /// <summary>One line, from what is left of the last read and as many more reads as it takes.</summary>
    private async Task<string?> ReadLineAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            var bytes = _pending.GetBuffer();
            var newline = Array.IndexOf(bytes, (byte)'\n', 0, (int)_pending.Length);
            if (newline >= 0)
            {
                var line = Encoding.UTF8.GetString(bytes, 0, newline);
                var rest = bytes.AsSpan(newline + 1, (int)_pending.Length - newline - 1).ToArray();
                _pending.SetLength(0);
                _pending.Write(rest);
                return line;
            }
            if (_pending.Length >= MaxLine) throw new InvalidDataException("A rig answer longer than " + MaxLine + " bytes.");
            var read = await _pipe.ReadAsync(_chunk, cancellationToken).ConfigureAwait(false);
            if (read == 0) return null;
            _pending.Write(_chunk, 0, read);
        }
    }

    internal static string? Str(JsonNode? node, string name) =>
        node is JsonObject obj && obj[name]?.GetValueKind() == JsonValueKind.String ? obj[name]!.GetValue<string>() : null;

    public async ValueTask DisposeAsync()
    {
        await _pipe.DisposeAsync().ConfigureAwait(false);
        _gate.Dispose();
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint serverProcessId);
}
