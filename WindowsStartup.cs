using Microsoft.Win32;
using System.Security;

namespace SimpleVideoSnipper;

internal static class WindowsStartup
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    private static string Command
    {
        get
        {
            var exe = Environment.ProcessPath ?? Application.ExecutablePath;
            return Path.GetFileName(exe).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase)
                ? $"\"{exe}\" \"{typeof(Program).Assembly.Location}\" --tray"
                : $"\"{exe}\" --tray";
        }
    }

    // Read the Windows registration itself so a removed entry isn't silently restored.
    public static bool? IsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return string.Equals(key?.GetValue(Program.Profile) as string, Command, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            return null;
        }
    }

    public static void Change(bool enabled, Action saveSettings)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        var previous = key.GetValue(Program.Profile, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        var previousKind = previous is null ? RegistryValueKind.String : key.GetValueKind(Program.Profile);
        if (enabled)
            key.SetValue(Program.Profile, Command, RegistryValueKind.String);
        else
            key.DeleteValue(Program.Profile, throwOnMissingValue: false);

        try
        {
            saveSettings();
        }
        catch
        {
            if (previous is null)
                key.DeleteValue(Program.Profile, throwOnMissingValue: false);
            else
                key.SetValue(Program.Profile, previous, previousKind);
            throw;
        }
    }
}
