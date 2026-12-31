using System;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using ClipboardManager.Core;
using ClipboardManager.Storage;

namespace ClipboardManager.UI;

internal partial class PrivacyWindow : Window
{
    readonly History store;

    internal PrivacyWindow(History store,Popup owner)
    {
        this.store=store;
        InitializeComponent();
        Owner=owner;
        Resources.MergedDictionaries.Add(owner.Resources);
        Apps.ItemsSource=store.Exclusions.Names.ToArray();
        Status.Text="Changes save immediately.";
        Loaded+=(_,_)=>ProcessName.Focus();
    }

    void Selected(object sender,RoutedEventArgs e) => RemoveApp.IsEnabled=Apps.SelectedItem!=null;

    void NameKey(object sender,KeyEventArgs e)
    {
        if(e.Key!=Key.Enter) return;
        e.Handled=true;
        if(!e.IsRepeat && AddApp.IsEnabled) Edit(AddApp,e);
    }

    async void Edit(object sender,RoutedEventArgs e)
    {
        var current=store.Exclusions;
        AppExclusions updated;
        if(sender==AddApp)
        {
            string? name=AppExclusions.Normalize(ProcessName.Text);
            if(name==null) { Status.Text="Enter a process name without a path or wildcards."; return; }
            if(current.Blocks(name)) { Status.Text="This app is already excluded."; return; }
            updated=current.Add(name);
        }
        else if(sender==Defaults) updated=current.IncludeDefaults();
        else if(Apps.SelectedItem is string app)
        {
            if(AppExclusions.Defaults.Blocks(app) &&
                MessageBox.Show(this,"Allow future copies from this password manager? Sensitive checks can miss passwords.",
                    "Remove default exclusion",MessageBoxButton.YesNo,MessageBoxImage.Warning,MessageBoxResult.No)!=MessageBoxResult.Yes)
                return;
            updated=current.Remove(app);
        }
        else return;

        AddApp.IsEnabled=RemoveApp.IsEnabled=Defaults.IsEnabled=ProcessName.IsEnabled=Apps.IsEnabled=false;
        try
        {
            await store.SetExclusions(updated);
            Apps.ItemsSource=updated.Names.ToArray();
            if(sender==AddApp) ProcessName.Clear();
            Status.Text="Saved. Changes apply to new copies.";
        }
        catch { Status.Text="Could not save changes. Previous exclusions still apply."; }
        finally
        {
            AddApp.IsEnabled=Defaults.IsEnabled=ProcessName.IsEnabled=Apps.IsEnabled=true;
            RemoveApp.IsEnabled=Apps.SelectedItem!=null;
            if(IsVisible) ProcessName.Focus();
        }
    }

    static string Size(long bytes) => bytes switch
    {
        <1024=>$"{bytes:N0} B",
        <1048576=>$"{bytes/1024d:N1} KiB",
        <1073741824=>$"{bytes/1048576d:N1} MiB",
        _=>$"{bytes/1073741824d:N2} GiB"
    };

    async void RefreshUsage(object sender,RoutedEventArgs e)
    {
        Refresh.IsEnabled=false;
        UsageText.Text="Measuring…";
        try
        {
            var usage=await store.Usage();
            UsageText.Text=$"{usage.Entries:N0} items · {usage.Protected:N0} protected · {Size(usage.DatabaseBytes+usage.MediaBytes)} total\n"+
                $"Database {Size(usage.DatabaseBytes)} · Media {Size(usage.MediaBytes)}";
        }
        catch { UsageText.Text="Storage details unavailable. Try refreshing."; }
        finally { Refresh.IsEnabled=true; }
    }
}
