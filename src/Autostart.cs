using Microsoft.Win32;

namespace LiquidDock;

/// <summary>Starting the dock when the user signs in. For this user only; no admin rights needed.</summary>
internal static class Autostart
{
    private const string Name = "LiquidDock";
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";

    public static bool On
    {
        get
        {
            using var run = Registry.CurrentUser.OpenSubKey(RunKey);
            if (run?.GetValue(Name) is not string command || !command.Contains(Environment.ProcessPath!, StringComparison.OrdinalIgnoreCase)) return false;
            // Task Manager can switch a start-up program off without removing it.
            using var approved = Registry.CurrentUser.OpenSubKey(ApprovedKey);
            return approved?.GetValue(Name) is not byte[] { Length: > 0 } state || (state[0] & 1) == 0;
        }
        set
        {
            using var run = Registry.CurrentUser.CreateSubKey(RunKey);
            if (value) run.SetValue(Name, $"\"{Environment.ProcessPath}\" --startup");
            else run.DeleteValue(Name, false);
            using var approved = Registry.CurrentUser.OpenSubKey(ApprovedKey, true);
            approved?.DeleteValue(Name, false);
        }
    }
}
