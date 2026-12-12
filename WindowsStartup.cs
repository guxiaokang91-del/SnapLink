using Microsoft.Win32;
using System.Security;

namespace SnapLink;

internal static class WindowsStartup
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "SnapLink";

    internal static bool? IsEnabled()
    {
        try { return !string.IsNullOrWhiteSpace(ReadCommand()); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException)
        { return null; }
    }

    internal static string? ReadCommand()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(ValueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
    }

    internal static string CurrentCommand()
    {
        string executable = Environment.ProcessPath ?? throw new IOException("Cannot determine the executable path.");
        string command = $"\"{executable}\"";
        if (string.Equals(Path.GetFileName(executable), "dotnet.exe", StringComparison.OrdinalIgnoreCase))
            command += $" \"{Path.GetFullPath(Environment.GetCommandLineArgs()[0])}\"";

        if (command.Length > 260) throw new PathTooLongException();
        return command;
    }

    internal static void WriteCommand(string? command)
    {
        if (command is null)
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            key?.DeleteValue(ValueName, throwOnMissingValue: false);
            return;
        }

        using var writable = Registry.CurrentUser.CreateSubKey(RunKey, writable: true)
            ?? throw new IOException("Cannot open the user startup key.");
        writable.SetValue(ValueName, command, RegistryValueKind.String);
    }
}
