using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Auralis.DeviceSetup;

internal static class NativeErrors
{
    internal static Win32Exception LastWin32(string operation) => Win32(operation, Marshal.GetLastWin32Error());

    internal static Win32Exception Win32(string operation, int code) =>
        new(code, $"{operation} failed. {DescribeCode(unchecked((uint)code))}");

    internal static string DescribeCode(uint code) =>
        $"Windows error {code} (0x{code:X8}): {SystemMessage(code)}";

    internal static string SystemMessage(uint code) =>
        new Win32Exception(unchecked((int)MessageCode(code))).Message.Trim();

    // HRESULT_FROM_SETUPAPI: SetupAPI's application-specific errors must be
    // converted for FormatMessage, while the reported error remains unchanged.
    internal static uint MessageCode(uint code) => (code & 0xE0000000u) == 0xE0000000u
        ? 0x800F0000u | (code & 0xFFFFu)
        : code;

    internal static InvalidOperationException ConfigurationManager(string operation, uint result)
    {
        uint mapped = CM_MapCrToWin32Err(result, uint.MaxValue);
        string detail = mapped == uint.MaxValue
            ? "No equivalent Win32 system error is defined."
            : "Mapped " + DescribeCode(mapped);
        return new InvalidOperationException($"{operation} failed. Configuration Manager result {result} (0x{result:X8}). {detail}");
    }

    internal static string DescribeException(Exception error)
    {
        var messages = new List<string>();
        void Add(Exception current)
        {
            if (!messages.Any(message => message.Contains(current.Message, StringComparison.Ordinal)))
                messages.Add(current.Message);
            if (current is AggregateException aggregate)
                foreach (var inner in aggregate.InnerExceptions) Add(inner);
            else if (current.InnerException is { } inner) Add(inner);
        }
        Add(error);
        return string.Join(Environment.NewLine + "Caused by: ", messages);
    }

    [DllImport("cfgmgr32.dll")]
    private static extern uint CM_MapCrToWin32Err(uint result, uint defaultError);
}
