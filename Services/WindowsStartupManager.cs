using Microsoft.Win32;
using System.Reflection;
using System.IO;

namespace NMUVpn.Services;

public sealed class WindowsStartupManager
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "NMUVpn";

    public bool IsEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath);
        return key?.GetValue(ValueName) is string;
    }

    public void SetEnabled(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath, true)
            ?? throw new InvalidOperationException("The Windows startup registry key could not be opened.");

        if (!enabled)
        {
            key.DeleteValue(ValueName, false);
            return;
        }

        var processPath = Environment.ProcessPath
            ?? throw new InvalidOperationException("The application executable path could not be determined.");
        var processName = Path.GetFileNameWithoutExtension(processPath);
        var command = string.Equals(processName, "dotnet", StringComparison.OrdinalIgnoreCase)
            ? $"\"{processPath}\" \"{Assembly.GetEntryAssembly()?.Location}\" --startup"
            : $"\"{processPath}\" --startup";

        key.SetValue(ValueName, command, RegistryValueKind.String);
    }
}
