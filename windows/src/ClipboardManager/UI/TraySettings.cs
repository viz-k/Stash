using System.Reflection;
using System.Windows;
using ClipboardManager.Platform;

namespace ClipboardManager.UI;

internal partial class Popup
{
    void SettingsVisibility(object sender,DependencyPropertyChangedEventArgs e)
    {
        if(Preferences.IsVisible) RefreshStartup();
        else AboutText.Visibility=Visibility.Collapsed;
    }

    void ToggleAbout(object sender,RoutedEventArgs e)
    {
        var assembly=typeof(Popup).Assembly;
        var version=assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
            ?? assembly.GetName().Version?.ToString();
        AboutText.Text=$"Stash {version} · Windows x64 · Local updates only\n"+
            "Exit from the tray, back up the full data folder in %LOCALAPPDATA%\\ClipboardManager, "+
            "then extract all four files from a trusted release ZIP together and run ClipboardManager.exe.";
        AboutText.Visibility=AboutText.IsVisible ? Visibility.Collapsed : Visibility.Visible;
    }

    void RefreshStartup()
    {
        var state=startup?.State() ?? StartupState.Unavailable;
        LaunchAtLogin.IsChecked=state==StartupState.Registered;
        LaunchAtLogin.IsEnabled=state is StartupState.Registered or StartupState.Off;
        StartupStatus.Text=state switch
        {
            StartupState.Registered=>"Registered · opens in tray",
            StartupState.Off=>"Off",
            StartupState.Conflict=>"Another startup command uses this name.",
            _=>startup==null ? "Requires the normal app" : "Unavailable"
        };
    }

    void ToggleStartup(object sender,RoutedEventArgs e)
    {
        if(startup?.Set(LaunchAtLogin.IsChecked==true)!=true)
            Notify("Could not change Windows startup. Check the app location and permissions.");
        RefreshStartup();
    }

    async void ToggleRecents(object sender,RoutedEventArgs e)
    {
        bool enable=TrayPreviews.IsChecked==true;
        TrayPreviews.IsEnabled=false;
        if(!enable) recentMenu.ShowPreviews(false);
        try
        {
            await store.Save("trayRecents",enable ? "1" : "0");
            if(!exiting && enable) recentMenu.ShowPreviews(true);
        }
        catch
        {
            TrayPreviews.IsChecked=false;
            Notify("Tray previews are off for this session. Unable to save the preference.");
        }
        finally { TrayPreviews.IsEnabled=true; }
    }

    async void CopyRecent(long id)
    {
        if(pasting || exiting || !recentMenu.Available) return;
        pasting=true;
        var sequence=Desktop.ClipboardSequence;
        bool CanCopy()
        {
            if(exiting || !recentMenu.Available) return false;
            if(Desktop.ClipboardSequence==sequence) return true;
            Notify("Clipboard changed. Copy cancelled.");
            return false;
        }
        try
        {
            var item=await store.Fetch(id);
            if(item==null) { Notify("Entry no longer available."); return; }
            await desktop.Paste(item,0,()=>{},CanCopy);
        }
        catch { Notify("Could not copy this recent item."); }
        finally { pasting=false; }
    }
}
