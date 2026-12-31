using System;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Windows.Forms;
using ClipboardManager.Core;
using ClipboardManager.Storage;

namespace ClipboardManager.UI;

internal sealed class TrayRecents : ToolStripMenuItem
{
    internal const int Limit=5;
    readonly History store;
    readonly ToolStripMenuItem[] slots;
    int generation;

    internal TrayRecents(History store,Action<long> copy) : base("Copy recent item")
    {
        this.store=store;
        slots=Enumerable.Range(0,Limit).Select(_=>
        {
            var item=new ToolStripMenuItem();
            item.Click+=(_,_)=>{ if(item.Tag is long id && Available) copy(id); };
            DropDownItems.Add(item);
            return item;
        }).ToArray();
        DropDownOpening+=Load;
        var dispatcher=System.Windows.Threading.Dispatcher.CurrentDispatcher;
        DropDownClosed+=(_,_)=>
        {
            // WinForms closes the menu before delivering the selected item's Click.
            int closing=++generation;
            dispatcher.InvokeAsync(()=>{ if(!IsDisposed && generation==closing) Reset(); });
        };
        Reset();
        Available=false;
    }

    internal void ShowPreviews(bool enabled)
    {
        if(!enabled)
        {
            HideDropDown();
            Reset();
        }
        Available=enabled;
    }

    internal static string Label(Entry entry)
    {
        if(entry.IsImage) return $"Image · {entry.Dimensions}";
        var value=new StringBuilder();
        foreach(var rune in entry.Text.EnumerateRunes())
        {
            if(value.Length>=48) { value.Append('…'); break; }
            if(Rune.IsControl(rune) || Rune.IsWhiteSpace(rune))
            {
                if(value.Length>0 && value[^1]!=' ') value.Append(' ');
            }
            else if(Rune.GetUnicodeCategory(rune)!=UnicodeCategory.Format) value.Append(rune);
        }
        return value.Length==0 ? "Text" : value.Replace("&","&&").ToString();
    }

    void Reset()
    {
        generation++;
        foreach(var item in slots)
        {
            item.Text="";
            item.Tag=null;
            item.Enabled=false;
            item.Available=false;
        }
        slots[0].Text="Loading…";
        slots[0].Available=true;
    }

    async void Load(object? sender,EventArgs e)
    {
        if(!Available) return;
        Reset();
        int request=generation;
        try
        {
            var entries=await store.Page("",limit:Limit);
            if(IsDisposed || !Available || generation!=request) return;
            if(entries.Count==0) slots[0].Text="No recent items";
            for(int i=0;i<entries.Count;i++)
            {
                var item=slots[i];
                item.Text=Label(entries[i]);
                item.Tag=entries[i].Id;
                item.Enabled=item.Available=true;
            }
        }
        catch
        {
            if(!IsDisposed && generation==request) slots[0].Text="Unable to load history";
        }
    }
}
