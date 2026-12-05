// Isolates the JSONL protocol streams from anything else in the process that writes to stdout.
//
// Usage:
//   using var stdio = StdioChannel.Open();
//   var host = new HelperHost(engine, stdio.Input, stdio.Output, options, TimeProvider.System);
//
// The original stdin/stdout handles are duplicated for exclusive protocol use. Afterwards the
// process STD_OUTPUT_HANDLE and Console.Out are pointed at stderr, so managed Console writes and
// native code that calls GetStdHandle cannot corrupt the protocol. The Aion sample notes that
// native initialization can replace standard handles; the duplicates are unaffected by that.
// Residual risk: a C runtime that already bound file descriptor 1 keeps the original pipe.
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace OpenClaw.WindowsAi.Helper;

internal sealed partial class StdioChannel : IDisposable
{
    private const int StdInputHandle = -10;
    private const int StdOutputHandle = -11;
    private const int StdErrorHandle = -12;
    private const uint DuplicateSameAccess = 0x2;
    private static readonly IntPtr InvalidHandle = new(-1);

    private StdioChannel(TextReader input, TextWriter output, TextWriter diagnostics)
    {
        Input = input;
        Output = output;
        Diagnostics = diagnostics;
    }

    public TextReader Input { get; }

    public TextWriter Output { get; }

    public TextWriter Diagnostics { get; }

    public static StdioChannel Open()
    {
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        var stdin = Duplicate(StdInputHandle);
        var stdout = Duplicate(StdOutputHandle);
        try
        {
            RedirectNativeStdoutToStderr();
        }
        catch
        {
            stdin.Dispose();
            stdout.Dispose();
            throw;
        }

        var input = new StreamReader(new FileStream(stdin, FileAccess.Read, 1), utf8, detectEncodingFromByteOrderMarks: false);
        var output = new StreamWriter(new FileStream(stdout, FileAccess.Write, 1), utf8) { NewLine = "\n", AutoFlush = false };
        var diagnostics = new StreamWriter(Console.OpenStandardError(), utf8) { AutoFlush = true };
        Console.SetOut(diagnostics);
        Console.SetError(diagnostics);
        return new StdioChannel(input, output, diagnostics);
    }

    // Protocol isolation is required: without it native stdout writes would corrupt the protocol
    // pipe, so a missing stderr or failed SetStdHandle fails startup with the original Win32 error.
    private static void RedirectNativeStdoutToStderr()
    {
        var stderr = GetStdHandle(StdErrorHandle);
        if (stderr == IntPtr.Zero)
            throw new Win32Exception(0, "No standard error handle is available to isolate native stdout.");
        if (stderr == InvalidHandle)
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "GetStdHandle(STD_ERROR_HANDLE) failed.");
        if (!SetStdHandle(StdOutputHandle, stderr))
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "SetStdHandle(STD_OUTPUT_HANDLE) failed.");
    }

    public void Dispose()
    {
        Input.Dispose();
        try
        {
            Output.Dispose();
        }
        catch (IOException)
        {
            // The owner already closed stdout.
        }
    }

    private static SafeFileHandle Duplicate(int standardHandle)
    {
        var source = GetStdHandle(standardHandle);
        if (source == IntPtr.Zero || source == InvalidHandle)
            throw new IOException($"Standard handle {standardHandle} is unavailable.");
        var process = GetCurrentProcess();
        if (!DuplicateHandle(process, source, process, out var duplicate, 0, false, DuplicateSameAccess))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        return new SafeFileHandle(duplicate, ownsHandle: true);
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial IntPtr GetStdHandle(int standardHandle);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetStdHandle(int standardHandle, IntPtr handle);

    [LibraryImport("kernel32.dll")]
    private static partial IntPtr GetCurrentProcess();

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DuplicateHandle(
        IntPtr sourceProcess,
        IntPtr sourceHandle,
        IntPtr targetProcess,
        out IntPtr targetHandle,
        uint desiredAccess,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandle,
        uint options);
}
