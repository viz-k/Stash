using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;

namespace ClipboardManager.UI;

internal partial class Popup
{
    static readonly string[] brushNames=["CanvasBrush","Surface","Ink","Muted","Line","Accent","Selection","Hover"];
    static readonly Brush[] darkBrushes=new string[]{"#F0191D26","#222834","#F0F3FA","#BCC6D8","#414C60","#93B6FF","#263F67","#303947"}
        .Select(value=>(Brush)new SolidColorBrush((Color)ColorConverter.ConvertFromString(value))).ToArray();
    Brush[] lightBrushes=[];
    bool themeReady;
    ResourceDictionary? nativeDark;

    void InitializeTheme()
    {
        lightBrushes=brushNames.Select(key=>(Brush)Resources[key]).ToArray();
        Appearance.SelectedIndex=store.Setting("theme").GetAwaiter().GetResult() switch
        {
            "dark"=>1, "system"=>2, _=>0
        };
        themeReady=true;
        ApplyTheme();
        SystemEvents.UserPreferenceChanged+=SystemThemeChanged;
    }

    void SystemThemeChanged(object sender,UserPreferenceChangedEventArgs e)
    {
        if(!Dispatcher.HasShutdownStarted)
            Dispatcher.InvokeAsync(()=>{ if(!exiting) ApplyTheme(); });
    }

    static bool SystemDark()
    {
        try
        {
            return Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                "AppsUseLightTheme",1) is 0;
        }
        catch(Exception ex) when(ex is UnauthorizedAccessException or System.Security.SecurityException or System.IO.IOException)
        {
            return false;
        }
    }

    void ApplyTheme()
    {
        ApplyPalette(SystemParameters.HighContrast,Appearance.SelectedIndex==2 && SystemDark());
    }

    internal void ApplyPalette(bool high,bool systemDark)
    {
        bool dark=!high && (Appearance.SelectedIndex==1 || Appearance.SelectedIndex==2 && systemDark);
        Resources["MatchBackground"]=high ? SystemColors.HighlightBrush : Brushes.LemonChiffon;
        Resources["MatchForeground"]=high ? SystemColors.HighlightTextBrush : Brushes.Black;
        var palette=dark ? darkBrushes : lightBrushes;
        for(int i=0;i<brushNames.Length;i++)
            Resources[brushNames[i]]=high ? i is 0 or 1 or 6 or 7 ? SystemColors.WindowBrush : SystemColors.WindowTextBrush : palette[i];
        var themes=Application.Current.Resources.MergedDictionaries;
        if(dark)
        {
            nativeDark??=new ResourceDictionary {Source=new Uri("pack://application:,,,/PresentationFramework.Fluent;component/Themes/Fluent.Dark.xaml")};
            if(!themes.Contains(nativeDark)) themes.Add(nativeDark);
        }
        else if(nativeDark!=null) themes.Remove(nativeDark);
    }

    async void ThemeChanged(object sender,SelectionChangedEventArgs e)
    {
        if(!themeReady) return;
        ApplyTheme();
        try { await store.Save("theme",Appearance.SelectedIndex switch {1=>"dark",2=>"system",_=>"light"}); }
        catch { Notify("Theme changed for this session only."); }
    }
}
