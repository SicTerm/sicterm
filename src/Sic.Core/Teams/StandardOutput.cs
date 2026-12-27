using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Sic.Core.Teams;

/// <summary>
/// This process's standard output for <c>sic mcp</c>, whose answers count as given once they are written (<see cref="WaitReceipt"/>): writing to a client that is
/// gone fails. .NET's console streams, <see cref="Console.Out"/> and <see cref="Console.OpenStandardOutput()"/> alike, take a broken pipe for success, on Windows and on Linux.
/// </summary>
public static class StandardOutput
{
    private const int Output = -11;

    /// <summary>A writer of UTF-8 with no byte-order mark, which holds what it is given until it is flushed.</summary>
    /// <exception cref="IOException">There is no standard output. .NET's own would take every word for written then too.</exception>
    public static TextWriter Open()
    {
        if (!OperatingSystem.IsWindows()) return Over(new FileStream(new SafeFileHandle(1, ownsHandle: false), FileAccess.Write, bufferSize: 0));
        return Over(GetStdHandle(Output));
    }

    [SupportedOSPlatform("windows")]
    internal static TextWriter Over(nint handle) => handle is 0 or -1 ? throw new IOException("There is no standard output to write to.") : Over(new SafeFileHandle(handle, ownsHandle: false));

    [SupportedOSPlatform("windows")]
    internal static TextWriter Over(SafeFileHandle handle) => Over(new WindowsOutput(handle));

    private static StreamWriter Over(Stream stream) => new(stream, new UTF8Encoding(false));

    /// <summary>Writes to a handle as it is, and fails whenever Windows does.</summary>
    [SupportedOSPlatform("windows")]
    private sealed class WindowsOutput(SafeFileHandle handle) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override unsafe void Write(ReadOnlySpan<byte> buffer)
        {
            while (buffer.Length > 0)
            {
                int written;
                fixed (byte* bytes = buffer)
                    if (!WriteFile(handle, bytes, buffer.Length, out written, 0))
                    {
                        var error = Marshal.GetLastPInvokeError();
                        throw new IOException(new Win32Exception(error).Message, unchecked((int)0x80070000) | error);
                    }
                if (written <= 0) throw new IOException("Nothing could be written to standard output.");
                buffer = buffer[written..];
            }
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)] private static extern nint GetStdHandle(int which);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern unsafe bool WriteFile(SafeFileHandle file, byte* buffer, int count, out int written, nint overlapped);
}
