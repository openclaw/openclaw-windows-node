// Entry point for the experimental OpenClaw Windows AI helper: an owned child process that a
// Gateway-side provider drives over JSONL on stdin/stdout (see README.md for the protocol).
//
// Usage:
//   OpenClaw.WindowsAi.Helper.exe                                          # status only; generation disabled
//   OpenClaw.WindowsAi.Helper.exe --allow-execution-provider-acquisition   # operator permits first-load EP acquisition
//
// Exit codes: 0 after stdin closes, 2 when stdout closed first, 64 for invalid arguments,
// 71 when protocol stdio isolation failed (before any hello is written).
using System.ComponentModel;
using OpenClaw.WindowsAi.Helper;
using OpenClaw.WindowsAi.Helper.Aion;
using OpenClaw.WindowsAi.Helper.Protocol;

const string AllowExecutionProviderAcquisition = "--allow-execution-provider-acquisition";
const int ExitUsage = 64;
const int ExitStdioIsolationFailed = 71;

var generationEnabled = false;
foreach (var argument in args)
{
    if (argument == AllowExecutionProviderAcquisition)
    {
        generationEnabled = true;
        continue;
    }

    Console.Error.WriteLine($"usage: OpenClaw.WindowsAi.Helper [{AllowExecutionProviderAcquisition}]");
    return ExitUsage;
}

var limits = HelperLimits.FromEnvironment(Environment.GetEnvironmentVariable);
StdioChannel stdioChannel;
try
{
    stdioChannel = StdioChannel.Open();
}
catch (Exception ex) when (ex is Win32Exception or IOException)
{
    var code = ex is Win32Exception win32 ? $" (win32 error {win32.NativeErrorCode})" : string.Empty;
    Console.Error.WriteLine($"stdio isolation failed: {ex.Message}{code}");
    return ExitStdioIsolationFailed;
}

using var stdio = stdioChannel;
using var engine = new AionEngine();
var host = new HelperHost(engine, stdio.Input, stdio.Output, new HelperOptions(generationEnabled, limits), TimeProvider.System);
return await host.RunAsync();
