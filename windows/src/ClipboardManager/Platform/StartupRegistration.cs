using System;
using System.IO;
using Microsoft.Win32;

namespace ClipboardManager.Platform;

internal enum StartupState { Off, Registered, Conflict, Unavailable }

// Only the interactive settings action writes a value. Never replace another command.
internal sealed class StartupRegistration(string executable,Func<object?> read,Action<string?> write)
{
    const string RunKey=@"Software\Microsoft\Windows\CurrentVersion\Run";
    const string Name="Stash.ClipboardManager";
    internal const string Argument="--background";
    readonly string command=$"\"{executable}\" {Argument}";

    internal static StartupRegistration? CurrentUser()
    {
        var path=Environment.ProcessPath;
        if(path==null || !Path.GetFileName(path).Equals("ClipboardManager.exe",StringComparison.OrdinalIgnoreCase))
            return null;
        return new StartupRegistration(path,()=>
        {
            using var key=Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(Name,null,RegistryValueOptions.DoNotExpandEnvironmentNames);
        },value=>
        {
            using var key=Registry.CurrentUser.CreateSubKey(RunKey);
            if(value==null) key.DeleteValue(Name,false);
            else key.SetValue(Name,value,RegistryValueKind.String);
        });
    }

    internal StartupState State()
    {
        if(command.Length>260 || !Path.IsPathFullyQualified(executable) || executable.Contains('"'))
            return StartupState.Unavailable;
        try
        {
            var value=read();
            if(value==null) return StartupState.Off;
            return value is string text && text.Equals(command,StringComparison.OrdinalIgnoreCase)
                ? StartupState.Registered : StartupState.Conflict;
        }
        catch(Exception e) when(AccessError(e)) { return StartupState.Unavailable; }
    }

    internal bool Set(bool enabled)
    {
        var before=State();
        if(before is StartupState.Conflict or StartupState.Unavailable) return false;
        var desired=enabled ? StartupState.Registered : StartupState.Off;
        if(before==desired) return true;
        try { write(enabled ? command : null); }
        catch(Exception e) when(AccessError(e)) { return false; }
        return State()==desired;
    }

    static bool AccessError(Exception e) => e is UnauthorizedAccessException or IOException or System.Security.SecurityException;
}
