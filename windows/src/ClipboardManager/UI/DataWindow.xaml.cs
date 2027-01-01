using System;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using ClipboardManager.Storage;
using Microsoft.Win32;

namespace ClipboardManager.UI;

internal partial class DataWindow : Window
{
    readonly History store;
    readonly Popup popup;
    CancellationTokenSource? cancellation;
    bool busy;
    internal bool Changed { get; private set; }
    internal bool Cleared { get; private set; }
    internal bool ResetCompleted { get; private set; }

    internal DataWindow(Popup owner,History store)
    {
        this.store=store;
        popup=owner;
        InitializeComponent();
        Owner=owner;
        Resources.MergedDictionaries.Add(owner.Resources);
        PreviewKeyDown+=(_,e)=>
        {
            if(e.Key==System.Windows.Input.Key.Escape) { e.Handled=true; Finish(this,e); }
        };
    }

    void Finish(object sender,RoutedEventArgs e)
    {
        if(!busy) Close();
        else cancellation?.Cancel();
    }

    void OnClosing(object? sender,CancelEventArgs e)
    {
        if(busy) { e.Cancel=true; cancellation?.Cancel(); }
    }

    void SetBusy(bool value)
    {
        busy=value;
        Actions.IsEnabled=!value;
        Activity.Visibility=value ? Visibility.Visible : Visibility.Collapsed;
        Done.Content=value && cancellation!=null ? "Cancel" : "Done";
        Done.IsEnabled=!value || cancellation!=null;
    }

    bool Confirm(string message,string title) =>
        MessageBox.Show(this,message,title,MessageBoxButton.YesNo,MessageBoxImage.Warning,MessageBoxResult.No)==MessageBoxResult.Yes;

    async void Transfer(object sender,RoutedEventArgs e)
    {
        if(busy) return;
        bool export=sender==Export;
        if(!Confirm(export
            ? "Anyone with access to this file can read your clipboard history and media. Save an unencrypted backup?"
            : "Import only your own trusted Stash backup. Matching entries gain its pins and collections. This merge cannot be undone. Continue?",
            export ? "Export backup" : "Merge backup")) return;
        try
        {
            var dialog=BackupPicker(export);
            if(dialog.ShowDialog(this)==true) await RunTransfer(export,dialog.FileName);
        }
        catch { Report.Text="Unable to open this location. Choose a local file."; }
    }

    internal static FileDialog BackupPicker(bool export)
    {
        FileDialog dialog=export ? new SaveFileDialog {FileName=$"Stash-{DateTime.Now:yyyyMMdd-HHmmss}.stash",OverwritePrompt=true}
            : new OpenFileDialog {CheckFileExists=true};
        dialog.Title=export ? "Export Stash backup" : "Import Stash backup";
        dialog.Filter="Stash backup (*.stash)|*.stash";
        dialog.DefaultExt=".stash";
        dialog.AddToRecent=false;
        return dialog;
    }

    internal async Task RunTransfer(bool export,string path)
    {
        using var request=new CancellationTokenSource();
        cancellation=request;
        SetBusy(true);
        try
        {
            if(export)
            {
                Report.Text="Saving backup…";
                var count=await store.Export(path,request.Token);
                Report.Text=$"Exported {count:N0} items. Keep this unencrypted backup private.";
            }
            else
            {
                Report.Text="Checking and merging backup…";
                var progress=new Progress<(long Read,long Total)>(value=>
                {
                    if(cancellation!=request || request.IsCancellationRequested) return;
                    Activity.IsIndeterminate=false;
                    Activity.Value=100d*value.Read/value.Total;
                    Report.Text=$"Merging backup… {value.Read:N0} of {value.Total:N0} checked";
                });
                var result=await store.Import(path,request.Token,progress);
                Changed=true;
                Report.Text=$"{result.Added:N0} added · {result.Matched:N0} matched · {result.Expired:N0} expired · {result.Filtered:N0} filtered";
            }
        }
        catch(OperationCanceledException) { Report.Text="Cancelled. No changes saved."; }
        catch(StorageFullException) { Report.Text="Storage is full. Free space on the history drive and retry the backup."; }
        catch
        {
            Report.Text=export ? "Backup failed. Check free space, permissions and stored media." :
                "Import failed. Check the backup version, integrity, available space and permissions.";
        }
        finally { cancellation=null; SetBusy(false); Activity.IsIndeterminate=true; }
    }

    async void Remove(object sender,RoutedEventArgs e)
    {
        if(busy) return;
        bool reset=sender==Reset;
        if(!Confirm(reset
            ? "Permanently delete all local history, pins, collections, media and settings? Stash will remove its startup registration and exit. Capture will start with default exclusions on next launch. This cannot be undone."
            : "Permanently clear ordinary history? Pins and collections stay. This cannot be undone.",
            reset ? "Delete all local data" : "Clear history")) return;
        SetBusy(true);
        Report.Text="Removing data…";
        try
        {
            if(reset)
            {
                bool cleaned=await popup.ResetLocalData();
                ResetCompleted=true;
                if(!cleaned) MessageBox.Show(this,"History and settings were reset. Some files or the startup registration may remain. Check local storage and Windows startup settings.","Cleanup incomplete");
            }
            else
            {
                await store.Clear();
                Changed=Cleared=true;
                Report.Text="Ordinary history cleared.";
            }
        }
        catch { Report.Text="Cleanup could not finish. Check storage and permissions."; Changed=true; }
        finally { SetBusy(false); }
        if(ResetCompleted) Close();
    }
}
