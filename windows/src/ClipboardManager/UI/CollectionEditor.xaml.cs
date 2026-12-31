using System.Collections.Generic;
using System.Linq;
using System.Windows;
using ClipboardManager.Core;
using ClipboardManager.Storage;

namespace ClipboardManager.UI;

internal partial class CollectionEditor : Window
{
    readonly History store;
    readonly Entry? entry;
    List<CollectionInfo> groups=[];
    bool busy;

    internal CollectionEditor(History store,Entry? entry)
    {
        this.store=store;
        this.entry=entry;
        InitializeComponent();
    }

    void OnLoad(object sender,RoutedEventArgs e) => Change(this,e);

    void Selected(object sender,RoutedEventArgs e)
    {
        var group=Groups.SelectedItem as CollectionInfo;
        TitleBox.Text=group?.Name ?? "";
        TitleBox.SelectAll();
        Toggle.Content=group?.Contains==true ? "Remove item" : "Add item";
        Toggle.IsEnabled=entry!=null && group!=null;
        Rename.IsEnabled=group!=null;
        Remove.IsEnabled=group?.Count==0;
    }

    async void Change(object sender,RoutedEventArgs e)
    {
        if(busy) return;
        busy=true;
        Groups.IsEnabled=TitleBox.IsEnabled=false;
        var group=Groups.SelectedItem as CollectionInfo;
        var name=TitleBox.Text.Trim();
        try
        {
            if(sender==Toggle && entry!=null && group!=null)
            {
                if(group.Contains && !entry.Pinned && groups.Count(g=>g.Contains)==1 && !Popup.ConfirmExpiry(this,entry)) return;
                if(!await store.SetMembership(entry.Id,group.Id,!group.Contains) || !await store.IsAvailable(entry.Id))
                {
                    if(IsVisible) Close();
                    return;
                }
            }
            else if(sender==Create || sender==Rename)
            {
                if(!await store.SaveCollection(name,sender==Create ? 0 : group!.Id))
                {
                    Hint.Text="Enter a unique name of 1–64 characters.";
                    return;
                }
            }
            else if(sender==Remove && group!=null)
            {
                if(!await store.DeleteEmpty(group.Id)) { Hint.Text="Only empty collections can be deleted."; return; }
            }

            groups=await store.Collections(entry?.Id ?? 0);
            Groups.ItemsSource=groups;
            Groups.SelectedItem=groups.FirstOrDefault(g=>sender==Create ? g.Name==name : g.Id==group?.Id) ?? groups.FirstOrDefault();
            Selected(this,e);
            Hint.Text=entry==null ? "Select a history item to add it to a collection." :
                "A check marks collections containing this item. Changes save immediately.";

        }
        catch { Hint.Text="Could not update collections. Reopen to check your changes."; }
        finally
        {
            busy=false;
            Groups.IsEnabled=TitleBox.IsEnabled=true;
            if(sender==this) TitleBox.Focus();
        }
    }
}
