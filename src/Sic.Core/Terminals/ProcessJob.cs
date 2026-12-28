using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Sic.Core.Terminals;

/// <summary>
/// A program that runs without a window and everything it starts, in a job of Windows', so that all of it can be ended and is known to have. It is put
/// there before it runs, so nothing it starts is ever outside, whatever becomes of the process that started it. What is left of it ends with this.
/// </summary>
internal sealed class ProcessJob : IDisposable
{
    /// <summary>How long is waited for what was ended to be gone.</summary>
    internal static readonly TimeSpan MostEnding = TimeSpan.FromSeconds(2);
    private const int BasicAccounting = 1, ExtendedLimit = 9;
    private const uint KillOnJobClose = 0x00002000;
    private const int BrokenPipe = 109;
    /// <summary>What a pipe takes before the program has to wait for what it wrote to be read.</summary>
    private const int PipeSize = 1 << 17;

    private readonly SafeFileHandle _job;
    private readonly Lock _gate = new();
    /// <summary>Who still needs the job, the program and the pipes: the one that started it, until that disposes of it, and each that reads. The last one closes them.</summary>
    private int _users = 1;
    private volatile bool _disposed;
    private readonly Encoding _outputEncoding, _errorEncoding;

    private ProcessJob(SafeFileHandle job, Process program, AnonymousPipeServerStream output, AnonymousPipeServerStream errors, ProcessStartInfo start)
    {
        (_job, Program, Output, Errors) = (job, program, output, errors);
        (_outputEncoding, _errorEncoding) = (start.StandardOutputEncoding ?? Encoding.UTF8, start.StandardErrorEncoding ?? Encoding.UTF8);
    }

    public Process Program { get; }
    internal AnonymousPipeServerStream Output { get; }
    internal AnonymousPipeServerStream Errors { get; }

    /// <summary>For tests: runs when the program is about to be made, and another that is started may take its ends of the pipes too.</summary>
    internal static Action? Making { get => s_making.Value; set => s_making.Value = value; }
    private static readonly AsyncLocal<Action?> s_making = new();
    /// <summary>For tests: runs on the thread that reads, when all of it is there and is about to be made into text.</summary>
    internal static Action? Decoding { get => s_decoding.Value; set => s_decoding.Value = value; }
    private static readonly AsyncLocal<Action?> s_decoding = new();

    /// <summary>
    /// Starts a program as <see cref="Process.Start(ProcessStartInfo)"/> does with its output redirected and nothing to read, but in a job. Of what is
    /// asked for only the file, the arguments, the folder, the variables and the encodings are taken.
    /// </summary>
    /// <exception cref="System.ComponentModel.Win32Exception">It could not be started, or not in a job: then it has not run.</exception>
    public static ProcessJob Start(ProcessStartInfo start)
    {
        AnonymousPipeServerStream? output = null, errors = null;
        SafeFileHandle? job = null;
        Process? program = null;
        IntPtr attributes = IntPtr.Zero, inherited = IntPtr.Zero, environment = IntPtr.Zero;
        var attributesInitialized = false;
        var made = new ConPtyNative.ProcessInformation();
        try
        {
            job = ConPtyNative.CreateJobObjectW(IntPtr.Zero, null);
            ConPtyNative.Check(!job.IsInvalid, "CreateJobObjectW");
            var limits = new ConPtyNative.JobExtendedLimitInformation { BasicLimits = new ConPtyNative.JobBasicLimitInformation { LimitFlags = KillOnJobClose } };
            ConPtyNative.Check(ConPtyNative.SetInformationJobObject(job, ExtendedLimit, ref limits, (uint)Marshal.SizeOf<ConPtyNative.JobExtendedLimitInformation>()), "SetInformationJobObject");

            output = new(PipeDirection.In, HandleInheritability.Inheritable, PipeSize);
            errors = new(PipeDirection.In, HandleInheritability.Inheritable, PipeSize);
            // These two alone, of all that may be inherited as another program is started beside this one.
            IntPtr[] handles = [output.ClientSafePipeHandle.DangerousGetHandle(), errors.ClientSafePipeHandle.DangerousGetHandle()];
            inherited = Marshal.AllocHGlobal(IntPtr.Size * handles.Length);
            Marshal.Copy(handles, 0, inherited, handles.Length);
            nuint size = 0;
            _ = ConPtyNative.InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
            attributes = Marshal.AllocHGlobal(checked((nint)size));
            ConPtyNative.Check(ConPtyNative.InitializeProcThreadAttributeList(attributes, 1, 0, ref size), "InitializeProcThreadAttributeList");
            attributesInitialized = true;
            ConPtyNative.Check(ConPtyNative.UpdateProcThreadAttribute(attributes, 0, ConPtyNative.HandleListAttribute, inherited, (nuint)(IntPtr.Size * handles.Length), IntPtr.Zero, IntPtr.Zero), "UpdateProcThreadAttribute");

            var startup = new ConPtyNative.StartupInfoEx
            {
                StartupInfo = new ConPtyNative.StartupInfo { Size = Marshal.SizeOf<ConPtyNative.StartupInfoEx>(), Flags = ConPtyNative.UseStandardHandles, StandardOutput = handles[0], StandardError = handles[1] },
                AttributeList = attributes
            };
            environment = Marshal.StringToHGlobalUni(string.Join('\0', start.Environment.Where(entry => entry.Value is not null).OrderBy(entry => entry.Key, StringComparer.OrdinalIgnoreCase).Select(entry => entry.Key + "=" + entry.Value)) + '\0');
            Making?.Invoke();
            // No program is named beside the command line, so that Windows looks for it as it does for Process.Start.
            ConPtyNative.Check(ConPtyNative.CreateProcessW(null, new StringBuilder(WindowsCommandLine.Build(start.FileName, start.ArgumentList)), IntPtr.Zero, IntPtr.Zero, true,
                ConPtyNative.ExtendedStartupInfoPresent | ConPtyNative.CreateSuspended | ConPtyNative.CreateUnicodeEnvironment | ConPtyNative.CreateNoWindow, environment,
                start.WorkingDirectory is { Length: > 0 } folder ? folder : null, ref startup, out made), "CreateProcessW");
            // As soon as may be: another program that is started meanwhile has them too (ReadToEndAsync).
            output.DisposeLocalCopyOfClientHandle();
            errors.DisposeLocalCopyOfClientHandle();
            ConPtyNative.Check(ConPtyNative.AssignProcessToJobObject(job, made.ProcessHandle), "AssignProcessToJobObject");
            program = Process.GetProcessById(made.ProcessId);
            _ = program.SafeHandle; // This very process, before it can end.
            var started = new ProcessJob(job, program, output, errors, start);
            ConPtyNative.Check(ConPtyNative.ResumeThread(made.ThreadHandle) != uint.MaxValue, "ResumeThread");
            return started;
        }
        catch
        {
            if (made.ProcessHandle != IntPtr.Zero) _ = ConPtyNative.TerminateProcess(made.ProcessHandle, 1);
            program?.Dispose();
            job?.Dispose();
            output?.Dispose();
            errors?.Dispose();
            throw;
        }
        finally
        {
            // Not closed with the pipes once they were asked for; nothing more happens to those that were closed above.
            output?.DisposeLocalCopyOfClientHandle();
            errors?.DisposeLocalCopyOfClientHandle();
            if (attributesInitialized) ConPtyNative.DeleteProcThreadAttributeList(attributes);
            Marshal.FreeHGlobal(attributes);
            Marshal.FreeHGlobal(inherited);
            Marshal.FreeHGlobal(environment);
            if (made.ThreadHandle != IntPtr.Zero) _ = ConPtyNative.CloseHandle(made.ThreadHandle);
            if (made.ProcessHandle != IntPtr.Zero) _ = ConPtyNative.CloseHandle(made.ProcessHandle);
        }
    }

    /// <summary>
    /// What all of it writes, to the end. That is where no process of it is left and the pipes are empty, though they may never be closed: another
    /// program of SicTerm's, started in the moment this one was, may have been given their other ends as well, and nothing here can tell it to let go.
    /// Read on a thread of its own, which never waits for a pipe, so that it ends soon after <paramref name="stop"/> or <see cref="Dispose"/>. What it
    /// reads from stays open until it has ended, whoever has left by then.
    /// </summary>
    public Task<(string Output, string Errors)> ReadToEndAsync(CancellationToken stop = default)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _users++;
        }
        var said = new TaskCompletionSource<(string, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            (string, string) read = default;
            Exception? failure = null;
            try { read = Read(stop); }
            catch (Exception exception) { failure = exception; }
            // Before it is told, so that who waits for it is the last one.
            finally { Leave(); }
            if (failure is null) said.SetResult(read);
            else if (failure is OperationCanceledException) said.SetCanceled(stop.IsCancellationRequested ? stop : new CancellationToken(true));
            else said.SetException(failure);
        }) { IsBackground = true, Name = "Process output" };
        try { thread.Start(); }
        catch { Leave(); throw; }
        return said.Task;
    }

    private (string Output, string Errors) Read(CancellationToken stop)
    {
        using MemoryStream output = new(), errors = new();
        var buffer = new byte[PipeSize];
        var idle = new SpinWait();
        while (true)
        {
            GoOn(stop);
            // Asked before the pipes are looked in: what the last of it wrote is in them by then. Where Windows does not say, there may be more.
            var gone = Running == 0;
            var (first, second) = (Take(Output, output, buffer), Take(Errors, errors, buffer));
            if (first == Taken.Some || second == Taken.Some) { idle.Reset(); continue; }
            if (first == Taken.Closed && second == Taken.Closed || gone && first != Taken.Unknown && second != Taken.Unknown) break;
            // Until it ends, which is known at once; then for what little is left.
            if (!Program.WaitForExit(5)) idle.Reset(); else idle.SpinOnce();
        }
        Decoding?.Invoke();
        return (Text(output, _outputEncoding, stop), Text(errors, _errorEncoding, stop));
    }

    /// <summary>Ends the reading once nobody wants it any more.</summary>
    private void GoOn(CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        if (_disposed) throw new OperationCanceledException();
    }
    private enum Taken { Some, Nothing, Closed, Unknown }

    /// <summary>Takes what is in a pipe now, if anything is.</summary>
    private static Taken Take(AnonymousPipeServerStream pipe, MemoryStream into, byte[] buffer)
    {
        if (!ConPtyNative.PeekNamedPipe(pipe.SafePipeHandle, IntPtr.Zero, 0, IntPtr.Zero, out var available, IntPtr.Zero)) return Marshal.GetLastWin32Error() == BrokenPipe ? Taken.Closed : Taken.Unknown;
        if (available == 0) return Taken.Nothing;
        into.Write(buffer, 0, pipe.Read(buffer, 0, (int)Math.Min(available, (uint)buffer.Length)));
        return Taken.Some;
    }

    /// <summary>Made of all of it, by one reader, so that no letter is cut in two; and not begun, or gone on with, once nobody wants it.</summary>
    private string Text(MemoryStream bytes, Encoding encoding, CancellationToken stop)
    {
        GoOn(stop);
        bytes.Position = 0;
        using var reader = new StreamReader(bytes, encoding);
        var (text, part) = (new StringBuilder(), new char[PipeSize]);
        for (int read; (read = reader.Read(part, 0, part.Length)) > 0; GoOn(stop)) text.Append(part, 0, read);
        return text.ToString();
    }

    /// <summary>Ends all of it and waits until it is gone; false when that took longer than <see cref="MostEnding"/>.</summary>
    public bool End() => ConPtyNative.TerminateJobObject(_job, 1) && SpinWait.SpinUntil(() => Running == 0, MostEnding);

    /// <summary>How many processes there are of it; -1 when Windows does not say.</summary>
    internal int Running => ConPtyNative.QueryInformationJobObject(_job, BasicAccounting, out var counts, (uint)Marshal.SizeOf<ConPtyNative.JobBasicAccountingInformation>(), IntPtr.Zero) ? (int)counts.ActiveProcesses : -1;

    /// <summary>Ends what is left of it, and waits for nothing: what somebody still reads from is closed when that one has ended.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        _ = ConPtyNative.TerminateJobObject(_job, 1);
        Leave();
    }

    private void Leave()
    {
        lock (_gate) if (--_users > 0) return;
        _job.Dispose();
        Output.Dispose();
        Errors.Dispose();
        Program.Dispose();
    }
}
