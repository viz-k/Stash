using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using ClipboardManager.Core;
using ClipboardManager.Platform;
using ClipboardManager.Storage;
using Forms = System.Windows.Forms;

namespace ClipboardManager.UI;

internal partial class Popup : Window, IDisposable
{
    readonly History store;
    readonly Desktop desktop = new();
    readonly Forms.NotifyIcon tray = new() { Icon = System.Drawing.SystemIcons.Application };
    readonly Forms.ToolStripMenuItem pauseItem = new();
    readonly ObservableCollection<Entry> entries = [];
    readonly DispatcherTimer cleanup = new(), debounce = new(), undoTimer = new();
    long lastRemoved;
    long queuedBytes;
    int revision, pending, scheduleVersion;
    bool exiting, pasting, more, fetching;
    nint destination;
    Filter filter;
    string message = "";

    public Popup(History store)
    {
        this.store = store;
        InitializeComponent();
        PlainDefault.IsChecked = store.Setting("plain").GetAwaiter().GetResult()=="1";
        Rows.ItemsSource = entries;
        EnableCommands();
        if (SystemParameters.HighContrast)
        {
            Resources["Surface"] = Resources["CanvasBrush"] = SystemColors.WindowBrush;
            Resources["Ink"] = Resources["Muted"] = Resources["Accent"] = SystemColors.WindowTextBrush;
            Resources["Selection"] = Resources["Hover"] = SystemColors.WindowBrush;
            Resources["Line"] = SystemColors.WindowTextBrush;
        }
        desktop.Pause(store.Setting("paused").GetAwaiter().GetResult() == "1");
        desktop.Open += Open;
        desktop.Notice += Notify;
        desktop.Captured += Capture;
        var shortcut = store.Setting("shortcut").GetAwaiter().GetResult() ?? "Ctrl+Shift+V";
        Shortcut.Text = shortcut;
        if (!desktop.Bind(shortcut))
        {
            message = "Shortcut unavailable. Choose another in Settings.";
            Preferences.Visibility = Visibility.Visible;
        }
        tray.ContextMenuStrip = new Forms.ContextMenuStrip();
        tray.ContextMenuStrip.Items.Add("Open history",null,(_,_) => Open(0));
        pauseItem.Click += (_,_) => ChangePause();
        tray.ContextMenuStrip.Items.Add(pauseItem);
        tray.ContextMenuStrip.Items.Add("Settings",null,(_,_) => { Open(0); Preferences.Visibility = Visibility.Visible; });
        tray.ContextMenuStrip.Items.Add("Exit",null,(_,_) => Quit());
        tray.DoubleClick += (_,_) => Open(0);
        cleanup.Tick += (_,_) => { cleanup.Stop(); Schedule(); if (IsVisible) Refresh(); };
        debounce.Interval = TimeSpan.FromMilliseconds(140);
        debounce.Tick += (_,_) => { debounce.Stop(); Refresh(); };
        undoTimer.Interval = TimeSpan.FromSeconds(5);
        undoTimer.Tick += (_,_) => EndUndo();
        UpdateStatus();
    }

    public void Start()
    {
        tray.Visible = true;
        Schedule();
        Open(0);
    }

    internal void Open(nint target)
    {
        if (exiting) return;
        if (target != new WindowInteropHelper(this).Handle) destination = target;
        if (!IsVisible)
        {
            Search.Clear();
            Show();
            var screen = Forms.Screen.FromPoint(Forms.Cursor.Position).WorkingArea;
            var dpi = VisualTreeHelper.GetDpi(this);
            Width = Math.Min(820,screen.Width/dpi.DpiScaleX);
            Height = Math.Min(600,screen.Height/dpi.DpiScaleY);
            Left = (screen.Left + screen.Width/2.0)/dpi.DpiScaleX - Width/2;
            Top = (screen.Top + screen.Height/2.0)/dpi.DpiScaleY - Height/2;
        }
        Activate();
        Search.Focus();
        Search.SelectAll();
        debounce.Stop();
        Refresh();
    }

    internal void Dismiss()
    {
        Hide();
        destination = 0;
        revision++;
        debounce.Stop();
        entries.Clear();
        Preferences.Visibility = Visibility.Collapsed;
    }

    void UpdateStatus()
    {
        PauseButton.Content = pauseItem.Text = desktop.Paused ? "Resume capture" : "Pause capture";
        tray.Text = desktop.Paused ? "Clipboard · Paused" : "Clipboard · Listening";
        Options.ToolTip = $"Settings · {desktop.Shortcut}";
        Feedback.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        Status.Text = message;
    }

    void Notify(string text)
    {
        if (exiting) return;
        message = text;
        UpdateStatus();
        if (!IsVisible) tray.ShowBalloonTip(3000,"Clipboard",text,Forms.ToolTipIcon.Info);
    }

    async void Capture(Core.Content text,string source,long created)
    {
        if (pending >= 8 || queuedBytes+text.Size > 160L*1024*1024) { Notify("Capture busy. Copy again to retry."); return; }
        pending++;
        queuedBytes += text.Size;
        try
        {
            if (await store.Capture(text,source,created) && !exiting)
            {
                Schedule();
                if (IsVisible) Refresh();
            }
        }
        catch (Exception ex) when (ex is System.IO.InvalidDataException or NotSupportedException or FormatException)
        { Notify("Unsupported or damaged format. Static images must be at most 100 MP and 128 MiB."); }
        catch { Notify("Could not save this copy. Check available disk space."); }
        finally { pending--; queuedBytes -= text.Size; }
    }

    async void Schedule()
    {
        int version = ++scheduleVersion;
        cleanup.Stop();
        try
        {
            var due = await store.Maintain();
            if (exiting || version != scheduleVersion || due == null) return;
            cleanup.Interval = TimeSpan.FromMilliseconds(Math.Clamp(due.Value-DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),50,Policy.Week));
            cleanup.Start();
        }
        catch { Notify("Cleanup failed. Expired entries remain hidden."); }
    }

    void FilterChanged(object sender,RoutedEventArgs e)
    {
        if (!IsInitialized) return;
        filter = sender == ImagesTab ? Filter.Images : sender == LinksTab ? Filter.Links : sender == TextTab ? Filter.Text : Filter.All;
        entries.Clear();
        Refresh();
    }

    void Refresh() => Load(false);
    async void Load(bool append)
    {
        if (exiting || !IsVisible || (append && (fetching || !more || entries.Count == 0))) return;
        int version = ++revision;
        fetching = true;
        try
        {
            var page = await store.Page(Search.Text,append ? entries[^1].Id : long.MaxValue,filter);
            if (version != revision || exiting || !IsVisible) return;
            more = page.Count == History.PageSize;
            long? selected = (Rows.SelectedItem as Entry)?.Id;
            if (!append) entries.Clear();
            foreach (var entry in page) entries.Add(entry);
            if (!append && entries.Count > 0)
            {
                Rows.SelectedItem = entries.FirstOrDefault(e=>e.Id == selected) ?? entries[0];
                Rows.ScrollIntoView(Rows.SelectedItem);
            }
            Empty.Text = entries.Count > 0 ? "" : Search.Text.Length > 0 || filter != Filter.All ? "No matching items." : "Copy something to start your history.";
            EnableCommands();
        }
        catch { Notify("Unable to load history."); }
        finally { if (version == revision) fetching = false; }
    }

    void SearchChanged(object sender,TextChangedEventArgs e)
    {
        if (!IsInitialized) return;
        Placeholder.Visibility = Search.Text.Length == 0 ? Visibility.Visible : Visibility.Hidden;
        revision++;
        entries.Clear();
        debounce.Stop();
        if (IsVisible) debounce.Start();
    }

    void Scrolled(object sender,ScrollChangedEventArgs e)
    {
        if (e.VerticalChange > 0 && e.VerticalOffset + e.ViewportHeight >= e.ExtentHeight - 5) Load(true);
    }

    void EnableCommands()
    {
        var entry = Rows.SelectedItem as Entry;
        PasteButton.IsEnabled = DeleteButton.IsEnabled = entry!=null;
        Alternate.IsEnabled = entry!=null && !entry.IsImage;
        var plain = PlainDefault.IsChecked==true && entry?.IsImage!=true;
        PrimaryLabel.Text=plain ? "Plain text" : "Paste";
        AltLabel.Text=plain ? "Original" : "Plain text";
    }

    async void SaveMode(object sender,RoutedEventArgs e)
    {
        EnableCommands();
        try { await store.Save("plain", PlainDefault.IsChecked==true ? "1" : "0"); }
        catch { Notify("Paste preference changed for this session only."); }
    }

    void ThumbnailLoaded(object sender,RoutedEventArgs e) => LoadThumbnail((Image)sender);
    void ThumbnailChanged(object sender,DependencyPropertyChangedEventArgs e)
    {
        if (sender is Image { IsLoaded:true } image) LoadThumbnail(image);
    }
    async void LoadThumbnail(Image image)
    {
        image.Source=null;
        if (image.DataContext is not Entry { IsImage:true } entry) return;
        try
        {
            var source=await store.Thumbnail(entry.Thumb);
            if (ReferenceEquals(image.DataContext,entry)) image.Source=source;
        }
        catch { image.ToolTip="Thumbnail unavailable"; }
    }

    async void PreviewSelected(object sender,RoutedEventArgs e)
    {
        if (Rows.SelectedItem is not Entry entry) return;
        try
        {
            var item=await store.Fetch(entry.Id,plain:!entry.IsImage);
            if (item==null) { Refresh(); return; }
            FrameworkElement view;
            if (item.Png!=null)
            {
                var picture=await Task.Run(()=>Pictures.Decode(item.Png));
                view=new ScrollViewer { Content=new Image { Source=picture, Stretch=Stretch.None },
                    HorizontalScrollBarVisibility=ScrollBarVisibility.Auto, VerticalScrollBarVisibility=ScrollBarVisibility.Auto };
            }
            else view=new TextBox { Text=item.Text, IsReadOnly=true, TextWrapping=TextWrapping.Wrap,
                FontSize=16, Padding=new Thickness(16), VerticalScrollBarVisibility=ScrollBarVisibility.Auto };
            if (exiting || !IsVisible || !ReferenceEquals(Rows.SelectedItem,entry)) return;
            var dialog=new Window { Title=entry.AppName+"   ·   "+(entry.IsImage ? entry.Dimensions : "Text preview"),
                Width=Width*0.9, Height=Height*0.9, Owner=this, WindowStartupLocation=WindowStartupLocation.CenterOwner,
                ShowInTaskbar=false, Content=view };
            dialog.PreviewKeyDown+=(_,key)=>{ if(key.Key==Key.Escape) dialog.Close(); };
            dialog.ShowDialog();
        }
        catch { Notify("Preview unavailable. The original may be missing or damaged."); }
    }
    void Selection(object sender, SelectionChangedEventArgs e) => EnableCommands();
    void Keys(object sender,KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (Preferences.IsVisible) Preferences.Visibility = Visibility.Collapsed;
            else if (Search.Text.Length != 0) Search.Clear();
            else Dismiss();
        }
        else if (Shortcut.IsKeyboardFocused && e.Key == Key.Enter) SaveShortcut(sender,e);
        else if (!(Rows.IsKeyboardFocusWithin || Search.IsKeyboardFocused)) return;
        else if (e.Key is Key.Up or Key.Down && entries.Count > 0)
        {
            Rows.SelectedIndex = Math.Clamp(Rows.SelectedIndex + (e.Key == Key.Down ? 1 : -1),0,entries.Count-1);
            Rows.ScrollIntoView(Rows.SelectedItem);
            Rows.Focus();
            if (Rows.SelectedIndex >= entries.Count-4) Load(true);
        }
        else if (e.Key == Key.Enter) PasteSelected(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? Alternate : PasteButton,e);
        else if (e.Key == Key.Space && Rows.IsKeyboardFocusWithin) PreviewSelected(sender,e);
        else if (e.Key == Key.Delete && Rows.IsKeyboardFocusWithin) DeleteSelected(sender,e);
        else return;
        e.Handled = true;
    }

    void RowClicked(object sender,MouseButtonEventArgs e)
    {
        if (sender is ListBoxItem { IsSelected:true, IsMouseOver:true }) PasteSelected(sender,e);
    }

    async void PasteSelected(object sender,RoutedEventArgs e)
    {
        if (Rows.SelectedItem is not Entry entry || pasting) return;
        pasting = true;
        var target = destination;
        var requestedRevision = revision;
        var sequence = Desktop.ClipboardSequence;
        bool CanWrite()
        {
            if (exiting || !IsVisible || !IsActive || revision!=requestedRevision ||
                destination!=target || Rows.SelectedItem is not Entry current || current.Id!=entry.Id)
                return false;
            if (sequence!=0 && Desktop.ClipboardSequence==sequence) return true;
            Notify("Clipboard changed. Paste cancelled.");
            return false;
        }
        try
        {
            if (sender == Alternate && entry.IsImage) { Notify("Images have no plain-text version."); return; }
            bool plain = !entry.IsImage && ((PlainDefault.IsChecked==true) ^ (sender==Alternate));
            var value = await store.Fetch(entry.Id,plain);
            if (!CanWrite()) return;
            if (value == null) { Refresh(); return; }
            await desktop.Paste(value,target,Dismiss,CanWrite);
        }
        catch { Notify("Paste could not finish. Check the clipboard and try again."); }
        finally { pasting = false; }
    }

    async void DeleteSelected(object sender,RoutedEventArgs e)
    {
        if (Rows.SelectedItem is not Entry entry) return;
        try
        {
            await store.Delete(entry.Id);
            if (exiting) return;
            lastRemoved = entry.Id;
            undoTimer.Stop();
            undoTimer.Start();
            UndoButton.Visibility = Visibility.Visible;
            Notify("Entry deleted.");
            Schedule();
            Refresh();
        }
        catch { Notify("Could not delete the entry."); }
    }

    void EndUndo()
    {
        undoTimer.Stop();
        lastRemoved = 0;
        UndoButton.Visibility = Visibility.Collapsed;
        if (message == "Entry deleted.") message = "";
        UpdateStatus();
    }

    async void Undo(object sender,RoutedEventArgs e)
    {
        var id = lastRemoved;
        EndUndo();
        try
        {
            if (!await store.Undo(id)) Notify("Undo period ended.");
            Refresh();
        }
        catch { Notify("Could not undo deletion."); }
    }

    async void ClearHistory(object sender,RoutedEventArgs e)
    {
        if (MessageBox.Show(this,"Permanently delete all clipboard history on this PC, including images and formatted text?","Clear history",
            MessageBoxButton.YesNo,MessageBoxImage.Warning,MessageBoxResult.No) != MessageBoxResult.Yes) return;
        try { await store.Clear(); EndUndo(); Refresh(); }
        catch { Notify("Could not clear history."); }
    }

    void TogglePause(object sender,RoutedEventArgs e) => ChangePause();
    async void ChangePause()
    {
        desktop.Pause(!desktop.Paused);
        message = "";
        UpdateStatus();
        try { await store.Save("paused",desktop.Paused ? "1" : "0"); }
        catch { Notify("Capture changed for this session only."); }
    }

    async void SaveShortcut(object sender,RoutedEventArgs e)
    {
        if (!desktop.Bind(Shortcut.Text.Trim())) { Notify("Use Ctrl or Alt plus a letter or digit. Choose an unused combination."); return; }
        UpdateStatus();
        try { await store.Save("shortcut",desktop.Shortcut); Notify("Shortcut saved."); }
        catch { Notify("Shortcut changed for this session only."); }
    }

    void ToggleOptions(object sender,RoutedEventArgs e) =>
        Preferences.Visibility = Preferences.IsVisible ? Visibility.Collapsed : Visibility.Visible;
    void DragHeader(object sender,MouseButtonEventArgs e)
    {
        if (e.OriginalSource == sender && e.LeftButton == MouseButtonState.Pressed) DragMove();
    }
    void ClosePopup(object sender,RoutedEventArgs e) => Dismiss();
    void ClosingWindow(object? sender,CancelEventArgs e) { if (!exiting) { e.Cancel = true; Dismiss(); } }
    void Exit(object sender,RoutedEventArgs e) => Quit();
    void Quit() { exiting = true; Application.Current.Shutdown(); }

    public void Dispose()
    {
        exiting = true;
        cleanup.Stop(); debounce.Stop(); undoTimer.Stop();
        desktop.Dispose();
        tray.ContextMenuStrip?.Dispose();
        tray.Dispose();
    }
}
