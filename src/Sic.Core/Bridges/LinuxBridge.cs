using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Sic.Core.Agents;
using Sic.Core.Limits;
using Sic.Core.Teams;

namespace Sic.Core.Bridges;

/// <summary>Joins a local connection to a stream of the bridge, and reads what a local connection is for.</summary>
public static class BridgeRelay
{
    /// <summary>How long a local connection may stay open after the far end has said all it will.</summary>
    public static readonly TimeSpan Linger = TimeSpan.FromSeconds(5);

    private const int LongestKind = 16;

    /// <summary>Says what a local connection is for: its first line, before anything else.</summary>
    public static async Task WriteKindAsync(Stream stream, string kind, CancellationToken cancellationToken)
    {
        await stream.WriteAsync(Encoding.ASCII.GetBytes(kind + "\n"), cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The kind a local connection names, one <c>sic</c> may open; null for anything else. Read a byte at a time: what follows the line is
    /// for the far end, and this is a dozen bytes once.
    /// </summary>
    public static async Task<string?> ReadKindAsync(Stream stream, CancellationToken cancellationToken)
    {
        var (line, one) = (new StringBuilder(), new byte[1]);
        while (line.Length <= LongestKind && await stream.ReadAsync(one, cancellationToken).ConfigureAwait(false) == 1)
        {
            if (one[0] != (byte)'\n') { line.Append((char)one[0]); continue; }
            var kind = line.ToString();
            return BridgeKind.Opener(kind) == BridgeSide.Linux ? kind : null;
        }
        return null;
    }

    /// <summary>
    /// Copies both ways until both have ended, each end passed on as it comes; <paramref name="endLocal"/> ends the local one's reading
    /// side. When either fails, both do.
    /// </summary>
    public static async Task RunAsync(Stream local, Action endLocal, BridgeStream far, CancellationToken cancellationToken = default)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, far.Aborted);
        var up = CopyAsync(local, far, far.CompleteWrites);
        var down = CopyAsync(far, local, endLocal);
        try
        {
            if (await Task.WhenAny(up, down).ConfigureAwait(false) is var first) await first.ConfigureAwait(false);
            // The far end answered and ended; a client that keeps its side open after that has nobody to talk to.
            if (down.IsCompleted) await up.WaitAsync(Linger, stop.Token).ConfigureAwait(false);
            else await down.ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or OperationCanceledException or TimeoutException or InvalidOperationException or SocketException)
        {
            far.Abort();
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            await local.DisposeAsync().ConfigureAwait(false);
            await far.DisposeAsync().ConfigureAwait(false);
            await Task.WhenAll(Settled(up), Settled(down)).ConfigureAwait(false);
        }

        async Task CopyAsync(Stream from, Stream to, Action end)
        {
            await from.CopyToAsync(to, 32 * 1024, stop.Token).ConfigureAwait(false);
            end();
        }

        static Task Settled(Task task) => task.ContinueWith(static done => _ = done.Exception, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }
}

/// <summary>
/// <c>sic bridge</c>: SicTerm's end on a Linux host, over its own standard input and output, whatever carries them. It listens at a socket
/// only its user can open and passes each connection on as a stream of the bridge, with who the kernel says is at the other end; it runs
/// nothing of a pane's, and reads files only as a <see cref="BridgeKind.Stat"/> looks at one, and as its agents' histories are read
/// for SicTerm (<see cref="AgentRequests"/>). Panes do not depend on it: when it ends,
/// their shells go on, and the next bridge finds their supervisors by the sockets they left beside its own.
/// </summary>
public static class LinuxBridge
{
    /// <summary>How long a new bridge waits for the one before it to let go of the instance.</summary>
    private static readonly TimeSpan LockWait = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan KindLimit = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan StatLimit = TimeSpan.FromSeconds(5);
    private const int StatsAtOnce = 8;
    internal const int RequestsAtOnce = 6;

    /// <summary>The name of a supervisor's own socket, beside the bridge's.</summary>
    public static string SupervisorSocket(string launch) => "r" + launch[..12] + ".sock";

    public static bool IsSupervisorSocket(string? name) => name is { Length: 18 } && name[0] == 'r' && name.EndsWith(".sock", StringComparison.Ordinal) && BridgeProtocol.IsHex(name[1..13], 12);

    public static async Task<int> RunAsync(string product)
    {
        if (OperatingSystem.IsLinux()) return await ServeAsync(product).ConfigureAwait(false);
        await Console.Error.WriteLineAsync("sic: bridge runs on a Linux host SicTerm connects to.").ConfigureAwait(false);
        return 2;
    }

    [SupportedOSPlatform("linux")]
    private static async Task<int> ServeAsync(string product)
    {
        using var version = LinuxNative.HoldVersion();
        Endpoint? endpoint = null;
        BridgeMux mux;
        try
        {
            mux = await BridgeMux.AcceptAsync(Console.OpenStandardInput(), Console.OpenStandardOutput(), product, async (hello, token) =>
            {
                // Said to SicTerm, which asks again in a moment, as when the bridge before this one is on its way out.
                if (version.IsRefused) throw new BridgeRefusedException(BridgeReason.InstanceBusy, VersionHold.Refusal);
                endpoint = await Endpoint.OpenAsync(hello.Instance, token).ConfigureAwait(false);
                return new BridgeReady(hello.Generation, product, TeamProtocol.Version, LinuxNative.UserId, endpoint.Path, BridgeProtocol.Features);
            }).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or SocketException)
        {
            endpoint?.Dispose();
            LinuxNative.Say("sic bridge: " + exception.Message);
            return 1;
        }
        using (endpoint)
        {
            using var stop = new CancellationTokenSource();
            // Asked to end: the streams that are open have a moment to finish.
            void Leave(PosixSignalContext context) { context.Cancel = true; _ = mux.ShutdownAsync(BridgeLink.Drain); }
            using var hangup = PosixSignalRegistration.Create(PosixSignal.SIGHUP, Leave);
            using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Leave);
            using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, Leave);
            var work = Task.WhenAll(ListenAsync(endpoint!, mux, stop.Token), AnswerAsync(mux, stop.Token), AdoptAsync(endpoint!, mux, stop.Token));
            var end = await mux.Completion.ConfigureAwait(false);
            await stop.CancelAsync().ConfigureAwait(false);
            await mux.DisposeAsync().ConfigureAwait(false);
            try { await work.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); }
            catch (Exception exception) when (exception is TimeoutException or OperationCanceledException or IOException or SocketException) { }
            if (end.Reason != BridgeReason.ProtocolError) return 0;
            LinuxNative.Say("sic bridge: " + end.Message);
            return 1;
        }
    }

    /// <summary>The instance's folder, held by its lock, with the socket the bridge listens at.</summary>
    [SupportedOSPlatform("linux")]
    private sealed class Endpoint(UnixSocketFolder place, SafeFileHandle folder, SafeFileHandle held, Socket socket) : IDisposable
    {
        public string Path => place.Socket;
        public string Folder => place.Path;
        public SafeFileHandle Handle => folder;
        public Socket Socket => socket;

        public static async Task<Endpoint> OpenAsync(string instance, CancellationToken cancellationToken)
        {
            var place = UnixSocketPaths.Select(Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR"), Environment.GetEnvironmentVariable("HOME"), instance, LinuxNative.UserId, LinuxNative.Look, LinuxNative.PrivateGroup());
            var folder = LinuxNative.OpenFolder(place, create: true);
            SafeFileHandle? held = null;
            try
            {
                var began = TimeProvider.System.GetTimestamp();
                while ((held = LinuxNative.TryLock(folder, UnixSocketPaths.LockName)) is null)
                {
                    if (TimeProvider.System.GetElapsedTime(began) > LockWait) throw new BridgeRefusedException(BridgeReason.InstanceBusy, "Another bridge of this SicTerm's is still running.");
                    await Task.Delay(100, cancellationToken).ConfigureAwait(false);
                }
                return new(place, folder, held, await LinuxNative.ListenAsync(folder, UnixSocketPaths.SocketName, cancellationToken).ConfigureAwait(false));
            }
            catch (SocketException exception)
            {
                held?.Dispose();
                folder.Dispose();
                throw new BridgeRefusedException(BridgeReason.UnsafeSocket, "Could not listen at " + place.Socket + ": " + exception.Message);
            }
            catch { held?.Dispose(); folder.Dispose(); throw; }
        }

        public void Dispose()
        {
            // The socket's file goes while the lock is still held, so it is never the next bridge's.
            LinuxNative.Remove(folder, UnixSocketPaths.SocketName);
            socket.Dispose();
            held.Dispose();
            folder.Dispose();
        }
    }

    [SupportedOSPlatform("linux")]
    private static async Task ListenAsync(Endpoint endpoint, BridgeMux mux, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            Socket socket;
            try { socket = await endpoint.Socket.AcceptAsync(stop).ConfigureAwait(false); }
            catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException) { return; }
            catch (SocketException) { await Task.Delay(100, CancellationToken.None).ConfigureAwait(false); continue; }
            _ = ServeLocalAsync(socket, mux, stop);
        }
    }

    [SupportedOSPlatform("linux")]
    private static async Task ServeLocalAsync(Socket socket, BridgeMux mux, CancellationToken stop)
    {
        var local = new NetworkStream(socket, ownsSocket: true);
        try
        {
            var peer = LinuxNative.PeerOf(socket);
            if (peer.Uid != LinuxNative.UserId) return;
            string? kind;
            using (var limit = CancellationTokenSource.CreateLinkedTokenSource(stop))
            {
                limit.CancelAfter(KindLimit);
                kind = await BridgeRelay.ReadKindAsync(local, limit.Token).ConfigureAwait(false);
            }
            if (kind is not null) await BridgeRelay.RunAsync(local, () => socket.Shutdown(SocketShutdown.Send), mux.Open(OpenFor(kind, peer.Uid, peer.Pid, LinuxStatusLine.ProcessOf)), stop).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
        finally { await local.DisposeAsync().ConfigureAwait(false); }
    }

    /// <summary>
    /// What a local connection's stream is opened with: who the kernel says is at the other end and, for a status line, what that process runs
    /// under. Nothing here is of the connection's own telling but the kind it named.
    /// </summary>
    internal static BridgeOpen OpenFor(string kind, uint uid, int pid, Func<int, (int Parent, string? Name)?> processOf)
    {
        if (kind != BridgeKind.StatusLine) return new(kind, uid, pid);
        var (above, agent) = LinuxStatusLine.Ancestors(pid, processOf);
        return new(kind, uid, pid, Above: above, Agent: agent);
    }

    /// <summary>Connects the supervisors an earlier bridge left behind. A socket nobody listens at any more is removed.</summary>
    [SupportedOSPlatform("linux")]
    private static async Task AdoptAsync(Endpoint endpoint, BridgeMux mux, CancellationToken stop)
    {
        foreach (var name in Directory.EnumerateFileSystemEntries(endpoint.Folder).Select(Path.GetFileName).Where(IsSupervisorSocket).ToArray())
        {
            NetworkStream? local = null;
            try
            {
                local = await LinuxNative.ConnectAsync(endpoint.Handle, name!, stop).ConfigureAwait(false);
                var socket = local.Socket;
                var peer = LinuxNative.PeerOf(socket);
                _ = BridgeRelay.RunAsync(local, () => socket.Shutdown(SocketShutdown.Send), mux.Open(new(BridgeKind.Supervisor, peer.Uid, peer.Pid)), stop);
            }
            catch (SocketException exception) when (exception.SocketErrorCode == SocketError.ConnectionRefused) { LinuxNative.Remove(endpoint.Handle, name!); }
            catch (Exception exception) when (exception is IOException or SocketException) { if (local is not null) await local.DisposeAsync().ConfigureAwait(false); }
        }
    }

    [SupportedOSPlatform("linux")]
    private static async Task AnswerAsync(BridgeMux mux, CancellationToken stop)
    {
        using var turns = new SemaphoreSlim(StatsAtOnce);
        using var requests = new SemaphoreSlim(RequestsAtOnce);
        // The work for sub-agents has turns of its own: a reply is not kept waiting by a history being read.
        using var work = new SemaphoreSlim(RequestsAtOnce);
        var machine = new LinuxMachine();
        await foreach (var stream in mux.AcceptAllAsync(stop).ConfigureAwait(false))
        {
            // Each on its own, waiting for its own kind's turn: a long read of a history keeps no look at a folder waiting.
            if (stream.Opened.Kind == BridgeKind.Stat) _ = LookAsync(stream);
            else if (AgentRequests.Serves(stream.Opened.Kind)) _ = AskedAsync(stream, requests, machine, HostFiles.Own, stop);
            else if (stream.Opened.Kind == BridgeKind.Host) _ = AskedAsync(stream, work, machine, HostFiles.Own, stop, new LinuxSide(machine));
            else { stream.Abort(BridgeReason.Unsupported, "Not a kind of stream this helper serves."); await stream.DisposeAsync().ConfigureAwait(false); }
        }

        async Task LookAsync(BridgeStream stream)
        {
            try { await turns.WaitAsync(stop).ConfigureAwait(false); }
            catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException) { return; }
            var path = stream.Opened.Path;
            // A look at a mount that does not answer holds its thread, and with it its turn, until it does; SicTerm does not wait for it.
            var look = Task.Run(() => { try { return BridgeProtocol.IsStatPath(path) ? LinuxNative.StatPath(path!) : new(BridgeStat.Unavailable); } finally { try { turns.Release(); } catch (ObjectDisposedException) { } } }, CancellationToken.None);
            try
            {
                BridgeStat answer;
                try { answer = await look.WaitAsync(StatLimit, stop).ConfigureAwait(false); }
                catch (TimeoutException) { answer = new(BridgeStat.Unavailable); }
                await BridgeLines.WriteAsync(stream, answer, stop).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException or OperationCanceledException) { }
            finally { await stream.DisposeAsync().ConfigureAwait(false); }
        }
    }

    /// <summary>Answers one request about the agents when one of the <paramref name="requests"/> turns is free, and gives the turn back as soon as the stream is reset.</summary>
    internal static async Task AskedAsync(BridgeStream stream, SemaphoreSlim requests, ILinuxMachine machine, HostFiles files, CancellationToken stop, IHostSide? side = null)
    {
        var taken = false;
        try
        {
            using var ended = CancellationTokenSource.CreateLinkedTokenSource(stop, stream.Aborted);
            await requests.WaitAsync(ended.Token).ConfigureAwait(false);
            taken = true;
            if (side is not null) await HostWork.ServeAsync(stream, side, files, ended.Token).ConfigureAwait(false);
            else await AgentRequests.ServeAsync(stream, stream.Opened.Kind, machine, files, ended.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or ArgumentException or ObjectDisposedException or OperationCanceledException or UnauthorizedAccessException)
        {
            // An answer cut short says nothing, and the far end is told it was.
            stream.Abort(BridgeReason.Cancelled, exception is InvalidDataException or ArgumentException ? exception.Message : null);
        }
        finally
        {
            if (taken) try { requests.Release(); } catch (ObjectDisposedException) { }
            await stream.DisposeAsync().ConfigureAwait(false);
        }
    }
}
