using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Channels;
using Microsoft.Win32.SafeHandles;

namespace Sic.Core.Terminals;

/// <summary>Owns one real Windows pseudoconsole and its initially suspended child process.</summary>
public sealed class ConPtySession : IAsyncDisposable
{
    private readonly object _consoleGate = new();
    private readonly Process _process;
    private readonly SafeFileHandle _job;
    private readonly FileStream _input;
    private readonly SemaphoreSlim _inputGate = new(1, 1);
    private readonly FileStream _output;
    private readonly CancellationTokenSource _discardOutput = new();
    private readonly Channel<byte[]> _channel = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(128)
    {
        SingleReader = true,
        SingleWriter = true,
        FullMode = BoundedChannelFullMode.Wait,
        AllowSynchronousContinuations = false
    });
    private readonly Task _readTask;
    private readonly bool _packaged;
    private IntPtr _console;
    private int _disposed;
    private bool _received;

    public ChannelReader<byte[]> Output => _channel.Reader;
    /// <summary>What the output read so far says, whoever has taken it from <see cref="Output"/> yet.</summary>
    public OutputWatch Watch { get; }

    /// <summary>The most answers that may wait to be written: past it the program reads none, and no more are given.</summary>
    private const int MostOwed = 64;
    private readonly ConcurrentQueue<string> _answers = new();
    private Task _answering = Task.CompletedTask;
    private int _owed;

    /// <summary>The next answer the program was given to a question in its output (<see cref="OutputWatch.Answer"/>), for whoever takes the output; it is there before the output that asked.</summary>
    public bool TryTakeAnswer([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? answer) => _answers.TryDequeue(out answer);

    public Task<int> Completion { get; }
    public int ProcessId { get; }
    /// <summary>
    /// The console host this session's pseudoconsole runs in, <see cref="ConsoleHost.Packaged"/> or <see cref="ConsoleHost.Inbox"/>;
    /// its resize and close go to the same host.
    /// </summary>
    public string Host => _packaged ? ConsoleHost.Packaged : ConsoleHost.Inbox;

    private ConPtySession(IntPtr console, bool packaged, SafeFileHandle input, SafeFileHandle output, Process process, SafeFileHandle job, Appearance.TerminalPalette palette)
    {
        Watch = new(palette);
        _console = console;
        _packaged = packaged;
        _process = process;
        _job = job;
        ProcessId = process.Id;
        // Unbuffered too: every write is flushed at once (a keystroke, a paste), so a buffer would only copy each one first.
        _input = new FileStream(input, FileAccess.Write, 0, isAsync: false);
        // Unbuffered: ReadOutput reads into its own buffer, as large as the pipe, so a burst comes out in a few reads rather than many.
        _output = new FileStream(output, FileAccess.Read, 1, isAsync: false);
        Watch.Answer = Answer;
        // ConPTY pipes are synchronous. Keep the reader off both the UI and writer threads.
        _readTask = Task.Factory.StartNew(ReadOutput, CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Completion = ObserveExitAsync();
    }

    /// <summary>Writes an answer in its turn, on another thread: the one that reads the output must go on, or the program could neither write nor read.</summary>
    private void Answer(string answer)
    {
        if (Volatile.Read(ref _owed) >= MostOwed) return;
        Interlocked.Increment(ref _owed);
        _answers.Enqueue(answer);
        _answering = WriteAsync(_answering);

        async Task WriteAsync(Task before)
        {
            await before.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            // A program that asked and ended at once has no input left to answer into.
            try { await WriteInputAsync(answer).ConfigureAwait(false); }
            catch (Exception exception) when (exception is IOException or InvalidOperationException or NotSupportedException) { }
            finally { Interlocked.Decrement(ref _owed); }
        }
    }

    public async Task WriteInputAsync(string input, CancellationToken cancellationToken = default)
    {
        await _inputGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0 || _inputClosed || Completion.IsCompleted, this);
            await _input.WriteAsync(Encoding.UTF8.GetBytes(input), cancellationToken).ConfigureAwait(false);
            await _input.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _inputGate.Release();
        }
    }

    /// <summary>
    /// Writes <paramref name="input"/> only if <paramref name="guard"/> still holds once this write owns the input gate, right
    /// before its bytes are committed: no keystroke, paste or other write can come between the check and the write. The guard runs
    /// on a thread of its own, never the caller's, so it reads only thread-safe values (counts, generations): it may read a file, and a
    /// window's thread held up by that would be the one the keys and reports it looks for are waiting on. Never retried: the outcome says whether
    /// nothing was written, the bytes went, or a failure mid-write leaves it unknown.
    /// </summary>
    public Task<GuardedWrite> WriteInputGuardedAsync(string input, Func<bool> guard, CancellationToken cancellationToken = default) =>
        GuardedAsync(async () => await Task.Run(guard, CancellationToken.None).ConfigureAwait(false) ? input : null, null, cancellationToken);

    /// <summary>
    /// <see cref="WriteInputGuardedAsync"/> for text that is made ready only once this write owns the input gate, and that may be given up until its bytes
    /// are committed: the gate is let go at once then, whatever it waits for, and nothing is written.
    /// </summary>
    /// <param name="allowed">Whether it may go at all. It may take its time, and ask the window's thread.</param>
    /// <param name="prepare">The text as the program is to have it now, asked for only once <paramref name="allowed"/> has answered, so it is of nothing older; null when it cannot go in.</param>
    /// <param name="stands">Whether what <paramref name="prepare"/> went by is so still, right before the bytes. On no thread in particular, and it must not wait.</param>
    /// <param name="written">
    /// Run once the bytes have gone and before the gate opens, so a write that waits behind this one (an Enter for a prompt that has changed) finds counted
    /// what this counts. On no thread in particular; it must not wait, for the window's thread least of all. Not run for a write that was refused, and run
    /// for one that broke off, since some of its bytes may be there.
    /// </param>
    public Task<GuardedWrite> WriteInputClaimedAsync(WriteClaim claim, Func<Task<bool>> allowed, Func<Task<string?>> prepare, Func<bool> stands, Action written) =>
        GuardedAsync(async () =>
        {
            if (claim.GivenUp.IsCompleted) return null;
            var ready = Task.Run(async () => await allowed().ConfigureAwait(false) ? await prepare().ConfigureAwait(false) : null, CancellationToken.None);
            if (await Task.WhenAny(ready, claim.GivenUp).ConfigureAwait(false) != ready) return null;
            return await ready.ConfigureAwait(false) is { } text && stands() && claim.Take() ? text : null;
        }, written, CancellationToken.None);

    /// <param name="ready">With the gate held: what to write; null for nothing.</param>
    private async Task<GuardedWrite> GuardedAsync(Func<Task<string?>> ready, Action? written, CancellationToken cancellationToken)
    {
        try { await _inputGate.WaitAsync(cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) { return GuardedWrite.RejectedBeforeWrite; }
        catch (ObjectDisposedException) { return GuardedWrite.RejectedBeforeWrite; }
        try
        {
            if (Volatile.Read(ref _disposed) != 0 || _inputClosed || Completion.IsCompleted || cancellationToken.IsCancellationRequested) return GuardedWrite.RejectedBeforeWrite;
            string? input;
            try { input = await ready().ConfigureAwait(false); }
            catch (Exception exception) when (exception is not OutOfMemoryException) { input = null; }
            if (input is null) return GuardedWrite.RejectedBeforeWrite;
            var outcome = await CommitAsync(Encoding.UTF8.GetBytes(input)).ConfigureAwait(false);
            written?.Invoke();
            return outcome;
        }
        finally
        {
            _inputGate.Release();
        }
    }

    private async Task<GuardedWrite> CommitAsync(byte[] bytes)
    {
        try
        {
            // Not cancellable from here: bytes half written and then dropped would be worse than the whole write.
            await _input.WriteAsync(bytes, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or NotSupportedException or InvalidOperationException)
        {
            return GuardedWrite.Uncertain;
        }
        try
        {
            await _input.FlushAsync(CancellationToken.None).ConfigureAwait(false);
            return GuardedWrite.Written;
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or NotSupportedException or InvalidOperationException)
        {
            // Every byte was handed over; only its flush failed: the program may have them.
            return GuardedWrite.FlushFailed;
        }
    }

    public void Resize(int columns, int rows)
    {
        ValidateSize(columns, rows);
        lock (_consoleGate)
        {
            ObjectDisposedException.ThrowIf(_console == IntPtr.Zero, this);
            var size = new ConPtyNative.Coord(checked((short)columns), checked((short)rows));
            Marshal.ThrowExceptionForHR(_packaged ? ConPtyNative.ConptyResizePseudoConsole(_console, size) : ConPtyNative.ResizePseudoConsole(_console, size));
        }
    }

    /// <summary>Starts the request in the packaged console host, or in Windows' own when the packaged one cannot be used (<see cref="ConsoleHost"/>).</summary>
    public static ConPtySession Start(TerminalLaunchRequest request) => OperatingSystem.IsWindows() ? Start(request, preferPackaged: true)
        : throw new PlatformNotSupportedException("Terminals run on Windows' console host.");

    /// <summary>
    /// Creates the pseudoconsole in the packaged host when <paramref name="preferPackaged"/> and the process has not fallen back,
    /// else in Windows' own. A packaged create that fails where Windows' own then succeeds makes the fallback for the rest of the
    /// process; one that fails in both hosts is reported as the packaged host's error and changes nothing.
    /// </summary>
    private static int CreatePseudoConsole(ConPtyNative.Coord size, SafeFileHandle input, SafeFileHandle output, bool preferPackaged,
        out IntPtr console, out bool packaged)
    {
        packaged = preferPackaged && ConsoleHost.UsePackaged();
        if (packaged)
        {
            int result;
            try { result = ConPtyNative.ConptyCreatePseudoConsole(size, input, output, ConPtyNative.GlyphWidthGraphemes, out console); }
            catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
            {
                ConsoleHost.FallBack("conpty.dll did not load: " + exception.Message);
                packaged = false;
                return ConPtyNative.CreatePseudoConsole(size, input, output, 0, out console);
            }
            if (result >= 0) return result;
            var inbox = ConPtyNative.CreatePseudoConsole(size, input, output, 0, out console);
            if (inbox < 0)
            {
                console = IntPtr.Zero;
                return result;
            }
            ConsoleHost.FallBack(ConsoleHost.CreateFailure(result));
            packaged = false;
            return inbox;
        }
        return ConPtyNative.CreatePseudoConsole(size, input, output, 0, out console);
    }

    private static void ClosePseudoConsole(IntPtr console, bool packaged)
    {
        if (packaged) ConPtyNative.ConptyClosePseudoConsole(console);
        else ConPtyNative.ClosePseudoConsole(console);
    }

    /// <summary>For tests: <paramref name="preferPackaged"/> false starts in Windows' own host without recording a fallback.</summary>
    internal static ConPtySession Start(TerminalLaunchRequest request, bool preferPackaged)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateSize(request.Columns, request.Rows);
        if (!Path.IsPathFullyQualified(request.Executable))
        {
            throw new ArgumentException("The executable must be an absolute path resolved before launch.", nameof(request));
        }
        SafeFileHandle? inputRead = null, inputWrite = null, outputRead = null, outputWrite = null;
        IntPtr console = IntPtr.Zero, attributes = IntPtr.Zero, environment = IntPtr.Zero;
        var packaged = false;
        var attributesInitialized = false;
        var processInformation = new ConPtyNative.ProcessInformation();
        ConPtySession? session = null;
        Process? process = null;
        SafeFileHandle? job = null;
        try
        {
            ConPtyNative.Check(ConPtyNative.CreatePipe(out inputRead, out inputWrite, IntPtr.Zero, 0), "CreatePipe(input)");
            // The output pipe takes a whole burst of the host's output at once (the default, 4 KB, cut an agent's screen redraw
            // into dozens of reads, each a trip to the renderer), and ReadOutput's buffer matches it.
            ConPtyNative.Check(ConPtyNative.CreatePipe(out outputRead, out outputWrite, IntPtr.Zero, OutputPipeSize), "CreatePipe(output)");
            Marshal.ThrowExceptionForHR(CreatePseudoConsole(new ConPtyNative.Coord(checked((short)request.Columns), checked((short)request.Rows)),
                inputRead, outputWrite, preferPackaged, out console, out packaged));

            nuint attributeSize = 0;
            _ = ConPtyNative.InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref attributeSize);
            attributes = Marshal.AllocHGlobal(checked((nint)attributeSize));
            ConPtyNative.Check(ConPtyNative.InitializeProcThreadAttributeList(attributes, 1, 0, ref attributeSize), "InitializeProcThreadAttributeList");
            attributesInitialized = true;
            ConPtyNative.Check(ConPtyNative.UpdateProcThreadAttribute(attributes, 0, ConPtyNative.PseudoConsoleAttribute,
                console, (nuint)IntPtr.Size, IntPtr.Zero, IntPtr.Zero), "UpdateProcThreadAttribute");

            var startup = new ConPtyNative.StartupInfoEx
            {
                // Explicit null standard handles prevent redirected parent I/O from bypassing ConPTY.
                // https://github.com/microsoft/terminal/discussions/15814
                StartupInfo = new ConPtyNative.StartupInfo
                {
                    Size = Marshal.SizeOf<ConPtyNative.StartupInfoEx>(),
                    Flags = ConPtyNative.UseStandardHandles
                },
                AttributeList = attributes
            };
            var commandLine = new StringBuilder(WindowsCommandLine.Build(request.Executable, request.Arguments));
            environment = CreateEnvironmentBlock(request.Environment, request.PathPrepend);
            ConPtyNative.Check(ConPtyNative.CreateProcessW(request.Executable, commandLine, IntPtr.Zero, IntPtr.Zero, false,
                ConPtyNative.ExtendedStartupInfoPresent | ConPtyNative.CreateSuspended | ConPtyNative.CreateUnicodeEnvironment, environment,
                request.WorkingDirectory, ref startup, out processInformation), "CreateProcessW");

            job = ConPtyNative.CreateJobObjectW(IntPtr.Zero, null);
            ConPtyNative.Check(!job.IsInvalid, "CreateJobObjectW");
            var limits = new ConPtyNative.JobExtendedLimitInformation
            {
                BasicLimits = new ConPtyNative.JobBasicLimitInformation { LimitFlags = 0x00002000 } // KILL_ON_JOB_CLOSE
            };
            ConPtyNative.Check(ConPtyNative.SetInformationJobObject(job, 9, ref limits,
                (uint)Marshal.SizeOf<ConPtyNative.JobExtendedLimitInformation>()), "SetInformationJobObject");
            // Assign while suspended so descendants cannot escape the owning terminal's lifetime.
            ConPtyNative.Check(ConPtyNative.AssignProcessToJobObject(job, processInformation.ProcessHandle), "AssignProcessToJobObject");
            process = Process.GetProcessById(processInformation.ProcessId);
            _ = process.SafeHandle; // Capture the exact process identity before it is allowed to exit.
            session = new ConPtySession(console, packaged, inputWrite, outputRead, process, job, request.Palette);
            job = null;
            console = IntPtr.Zero;
            inputWrite = null;
            outputRead = null;
            process = null;
            ConPtyNative.Check(ConPtyNative.ResumeThread(processInformation.ThreadHandle) != uint.MaxValue, "ResumeThread");
            return session;
        }
        catch
        {
            if (processInformation.ProcessHandle != IntPtr.Zero)
            {
                _ = ConPtyNative.TerminateProcess(processInformation.ProcessHandle, 1);
            }
            if (session is not null)
            {
                session.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
            throw;
        }
        finally
        {
            if (attributesInitialized) ConPtyNative.DeleteProcThreadAttributeList(attributes);
            if (attributes != IntPtr.Zero) Marshal.FreeHGlobal(attributes);
            if (environment != IntPtr.Zero) Marshal.FreeHGlobal(environment);
            if (processInformation.ThreadHandle != IntPtr.Zero) _ = ConPtyNative.CloseHandle(processInformation.ThreadHandle);
            if (processInformation.ProcessHandle != IntPtr.Zero) _ = ConPtyNative.CloseHandle(processInformation.ProcessHandle);
            inputRead?.Dispose();
            outputWrite?.Dispose();
            inputWrite?.Dispose();
            outputRead?.Dispose();
            process?.Dispose();
            job?.Dispose();
            if (console != IntPtr.Zero) ClosePseudoConsole(console, packaged);
        }
    }

    private static void ValidateSize(int columns, int rows)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(columns, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(columns, short.MaxValue);
        ArgumentOutOfRangeException.ThrowIfLessThan(rows, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(rows, short.MaxValue);
    }

    private static IntPtr CreateEnvironmentBlock(IReadOnlyDictionary<string, string?>? overrides, IReadOnlyList<string>? pathPrepend)
    {
        if ((overrides is null || overrides.Count == 0) && (pathPrepend is null || pathPrepend.Count == 0)) return IntPtr.Zero;
        var environment = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Collections.DictionaryEntry entry in System.Environment.GetEnvironmentVariables())
        {
            environment[(string)entry.Key] = (string)entry.Value!;
        }
        foreach (var (name, value) in overrides ?? new Dictionary<string, string?>())
        {
            if (string.IsNullOrEmpty(name) || name.Contains('=') || name.Contains('\0') || value is not null && value.Contains('\0'))
            {
                throw new ArgumentException("Environment overrides require nonempty names without '=' or NUL and values without NUL.", nameof(overrides));
            }
            // Null takes the variable out of what the child inherits.
            if (value is null) environment.Remove(name);
            else environment[name] = value;
        }
        if (pathPrepend is { Count: > 0 }) environment["PATH"] = PrependPath(pathPrepend, environment.GetValueOrDefault("PATH"));
        var block = string.Join('\0', environment.Select(entry => entry.Key + "=" + entry.Value)) + '\0';
        return Marshal.StringToHGlobalUni(block);
    }

    /// <summary>
    /// <paramref name="folders"/> first, then <paramref name="path"/> without them: a folder already on it moves to the front rather
    /// than appearing twice. Folders compare without case or a trailing separator.
    /// </summary>
    internal static string PrependPath(IReadOnlyList<string> folders, string? path)
    {
        static string Key(string folder) => folder.Trim().TrimEnd('\\', '/');
        var first = folders.Where(folder => folder.Trim().Length > 0).ToList();
        var rest = (path ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Where(entry => !first.Any(folder => string.Equals(Key(folder), Key(entry), StringComparison.OrdinalIgnoreCase)));
        return string.Join(';', first.Concat(rest));
    }

    /// <summary>The output pipe's buffer, and the size of each read from it (<see cref="ReadOutput"/>).</summary>
    private const int OutputPipeSize = 64 * 1024;

    private void ReadOutput()
    {
        Exception? failure = null;
        try
        {
            var buffer = new byte[OutputPipeSize];
            int length;
            while ((length = _output.Read(buffer)) > 0)
            {
                _received = true;
                if (_discardOutput.IsCancellationRequested) continue;
                Watch.Add(buffer.AsSpan(0, length));
                var chunk = buffer[..length];
                if (_channel.Writer.TryWrite(chunk)) continue;
                Watch.Held = true;
                try
                {
                    _channel.Writer.WriteAsync(chunk, _discardOutput.Token).AsTask().GetAwaiter().GetResult();
                }
                catch (OperationCanceledException) when (_discardOutput.IsCancellationRequested)
                {
                    // Keep draining the native pipe while a requested shutdown tears down ConPTY.
                }
                finally { Watch.Held = false; }
            }
        }
        catch (IOException exception) when ((exception.HResult & 0xffff) is 109 or 232)
        {
            // A broken/closing pipe is the normal ConPTY EOF signal.
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            _output.Dispose();
            _channel.Writer.TryComplete(failure);
        }
    }

    private async Task<int> ObserveExitAsync()
    {
        try
        {
            await _process.WaitForExitAsync().ConfigureAwait(false);
            var exitCode = _process.ExitCode;
            var endedOnItsOwn = Volatile.Read(ref _disposed) == 0;
            CloseConsole();
            _job.Dispose();
            await _readTask.ConfigureAwait(false);
            // The reader has finished, so _received is final.
            if (_packaged && endedOnItsOwn && !_received) ConsoleHost.SilentHost(exitCode);
            return exitCode;
        }
        finally
        {
            // Under the input gate, so a write under way finishes before its stream goes: a write that has not begun finds the
            // stream closed and is refused. A write stuck on the pipe holds the gate only so long before the stream goes anyway.
            var held = await _inputGate.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            try { _inputClosed = true; _input.Dispose(); }
            finally { if (held) _inputGate.Release(); }
        }
    }

    // Set under the input gate as the input stream is disposed, once the process has ended.
    private bool _inputClosed;

    private void CloseConsole()
    {
        IntPtr console;
        lock (_consoleGate)
        {
            console = _console;
            _console = IntPtr.Zero;
        }
        if (console != IntPtr.Zero) ClosePseudoConsole(console, _packaged);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _discardOutput.Cancel();
        try
        {
            await Task.Run(CloseConsole).WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            await Completion.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            if (!_process.HasExited) _process.Kill(entireProcessTree: true);
            await Completion.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        }
        finally
        {
            _job.Dispose();
            // The reader and the exit observer use the process and the discard token until they finish; after a teardown that
            // timed out they may still be running, and these are left to the collector rather than disposed under them.
            if (Completion.IsCompleted && _readTask.IsCompleted)
            {
                _process.Dispose();
                _discardOutput.Dispose();
            }
        }
    }
}
