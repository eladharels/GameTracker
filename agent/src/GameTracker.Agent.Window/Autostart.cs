using System;
using Microsoft.Win32;

namespace GameTracker.Agent.Window;

internal interface IAutostart
{
    bool IsEnabled { get; }
    void Set(bool enabled);
}

/// <summary>"Start with Windows": the current user's Run key, which needs no administrator
/// rights and starts the agent in the tray (--minimized) at sign-in.</summary>
internal sealed class RunKeyAutostart : IAutostart
{
    private const string Key = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Name = "GameTracker Agent";
    private readonly string _command;

    public RunKeyAutostart(string exe, string? dataDir)
    {
        // Quoted: the path usually contains spaces, and an unquoted Run entry is the classic
        // way a planted C:\Program.exe gets started instead.
        _command = $"\"{exe}\" --minimized" + (dataDir is null ? "" : $" --data-dir \"{dataDir}\"");
    }

    public bool IsEnabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(Key);
            return string.Equals(key?.GetValue(Name) as string, _command, StringComparison.OrdinalIgnoreCase);
        }
    }

    public void Set(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(Key, writable: true);
        if (enabled) key.SetValue(Name, _command, RegistryValueKind.String);
        else key.DeleteValue(Name, throwOnMissingValue: false);
    }
}

/// <summary>For the self-test: never touches the registry.</summary>
internal sealed class NoAutostart : IAutostart
{
    public bool IsEnabled { get; private set; }
    public void Set(bool enabled) => IsEnabled = enabled;
}
