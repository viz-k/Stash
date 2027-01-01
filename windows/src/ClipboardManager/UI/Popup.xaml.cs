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
    readonly Desktop desktop;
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

    readonly StartupRegistration? startup;
    readonly TrayRecents recentMenu;

    public Popup(History store,StartupRegistration? startup=null)
    {
        this.store = store;
        desktop=new Desktop(()=>store.Exclusions);
        this.startup=startup;
        InitializeComponent();
        SizeChanged+=FitPanels;
        Footer.SizeChanged+=FitPanels;
        Feedback.SizeChanged+=FitPanels;
        Feedback.IsVisibleChanged+=(_,_)=>FitPanels();
        PlainDefault.IsChecked = store.Setting("plain").GetAwaiter().GetResult()=="1";
        Rows.ItemsSource = entries;
        Rows.CommandBindings.Add(new CommandBinding(ApplicationCommands.Undo,
            (sender,args)=>{ args.Handled=true; Undo(sender,args); },
            (_,args)=>{ args.CanExecute=lastRemoved!=0; args.Handled=true; }));
        EnableCommands();
        InitializeTheme();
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
        recentMenu=new TrayRecents(store,CopyRecent);
        tray.ContextMenuStrip.Items.Add(recentMenu);
        TrayPreviews.IsChecked=store.Setting("trayRecents").GetAwaiter().GetResult()=="1";
        recentMenu.ShowPreviews(TrayPreviews.IsChecked==true);
        tray.ContextMenuStrip.Items.Add("Settings",null,(_,_) => { Open(0); FiltersPanel.Visibility=Visibility.Collapsed; Preferences.Visibility = Visibility.Visible; });
        tray.ContextMenuStrip.Items.Add("Exit",null,(_,_) => Quit());
        tray.DoubleClick += (_,_) => Open(0);
        cleanup.Tick += (_,_) => { cleanup.Stop(); Schedule(); if (IsVisible) Refresh(); };
        debounce.Interval = TimeSpan.FromMilliseconds(140);
        debounce.Tick += (_,_) => { debounce.Stop(); Refresh(); };
        undoTimer.Interval = TimeSpan.FromSeconds(5);
        undoTimer.Tick += (_,_) => EndUndo();
        UpdateStatus();
    }

    void FitPanels(object? sender=null,SizeChangedEventArgs? args=null)
    {
        // Reserve the search bar, tabs, window border and one full history row.
        double notice=Feedback.IsVisible ? Feedback.ActualHeight+8 : 0;
        PanelViewport.MaxHeight=Math.Max(44,ActualHeight-58-41-2-60-Footer.ActualHeight-notice);
    }

    public void Start(bool background=false)
    {
        tray.Visible = true;
        Schedule();
        if(!background) Open(0);
        else if(message.Length!=0) Notify(message);
    }

    internal void Reveal()
    {
        if(exiting) return;
        var dialog=OwnedWindows.OfType<Window>().LastOrDefault(w=>w.IsVisible);
        if(dialog!=null)
        {
            if(dialog.WindowState==WindowState.Minimized) dialog.WindowState=WindowState.Normal;
            dialog.Activate();
            return;
        }
        destination=0;
        if(IsVisible) CenterPopup();
        Open(0);
    }

    void CenterPopup()
    {
        if(WindowState!=WindowState.Normal) WindowState=WindowState.Normal;
        if(PopupPlacement.Center(new WindowInteropHelper(this).Handle)) return;
        var screen=Forms.Screen.FromPoint(Forms.Cursor.Position).WorkingArea;
        var dpi=VisualTreeHelper.GetDpi(this);
        Width=Math.Min(820,screen.Width/dpi.DpiScaleX);
        Height=Math.Min(600,screen.Height/dpi.DpiScaleY);
        Left=(screen.Left+screen.Width/2.0)/dpi.DpiScaleX-Width/2;
        Top=(screen.Top+screen.Height/2.0)/dpi.DpiScaleY-Height/2;
    }

    internal void Open(nint target)
    {
        if (exiting || OwnedWindows.OfType<Window>().Any(w=>w.IsVisible)) return;
        if (target != new WindowInteropHelper(this).Handle) destination = target;
        if (!IsVisible)
        {
            Search.Clear();
            Show();
            CenterPopup();
        }
        else if(WindowState==WindowState.Minimized) CenterPopup();
        Activate();
        Search.Focus();
        Search.SelectAll();
        debounce.Stop();
        Refresh();
    }

    internal void Dismiss()
    {
        var target=IsActive ? destination : 0;
        HidePopup();
        Desktop.RestoreFocus(target);
    }

    void HidePopup()
    {
        Hide();
        destination = 0;
        revision++;
        debounce.Stop();
        entries.Clear();
        Preferences.Visibility = Visibility.Collapsed;
        FiltersPanel.Visibility = Visibility.Collapsed;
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

    string selectedSource="";
    bool populating;
    long collectionId;
    bool HasCriteria => collectionId!=0 || PinnedOnly.IsChecked==true || selectedSource.Length!=0 || DayBox.SelectedDate.HasValue;

    void ClearSearch(object sender,RoutedEventArgs e) { Search.Clear(); Search.Focus(); }

    async void ToggleFilters(object sender,RoutedEventArgs e)
    {
        Preferences.Visibility=Visibility.Collapsed;
        if(FiltersPanel.IsVisible)
        {
            FiltersPanel.Visibility=Visibility.Collapsed;
            Search.Focus();
            return;
        }
        FiltersPanel.Visibility=Visibility.Visible;
        try
        {
            var sources=await store.Sources();
            await LoadCollections();
            if(!FiltersPanel.IsVisible || exiting) return;
            populating=true;
            SourceBox.Items.Clear();
            SourceBox.Items.Add(new ComboBoxItem { Content="All apps",Tag="" });
            int index=0;
            foreach(var source in sources)
            {
                var row=new ComboBoxItem { Content=Entry.DisplayName(source),Tag=source };
                SourceBox.Items.Add(row);
                if(source.Equals(selectedSource,StringComparison.OrdinalIgnoreCase)) index=SourceBox.Items.Count-1;
            }
            if(index==0 && selectedSource.Length!=0)
                index=SourceBox.Items.Add(new ComboBoxItem {Content=Entry.DisplayName(selectedSource),Tag=selectedSource});
            SourceBox.SelectedIndex=index;
            SourceBox.Focus();
        }
        catch { Notify("Unable to load filters."); }
        finally { populating=false; }
    }

    async Task LoadCollections()
    {
        var groups=await store.Collections();
        populating=true;
        try
        {
            CollectionBox.Items.Clear();
            CollectionBox.Items.Add(new ComboBoxItem {Content="All collections",Tag=0L});
            CollectionBox.SelectedIndex=0;
            foreach(var group in groups)
            {
                var index=CollectionBox.Items.Add(new ComboBoxItem {Content=group.Name,Tag=group.Id});
                if(group.Id==collectionId) CollectionBox.SelectedIndex=index;
            }
            collectionId=(long)((ComboBoxItem)CollectionBox.SelectedItem).Tag;
            FiltersButton.Content=HasCriteria ? "Filters •" : "Filters";
        }
        finally { populating=false; }
    }

    void CriteriaChanged(object sender,RoutedEventArgs e)
    {
        if(populating || !IsInitialized) return;
        collectionId=(CollectionBox.SelectedItem as ComboBoxItem)?.Tag as long? ?? 0;
        selectedSource=(SourceBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
        FiltersButton.Content=HasCriteria ? "Filters •" : "Filters";
        debounce.Stop();
        entries.Clear();
        Refresh();
    }

    void ClearFilters(object sender,RoutedEventArgs e)
    {
        populating=true;
        SourceBox.SelectedIndex=SourceBox.Items.Count>0 ? 0 : -1;
        DayBox.SelectedDate=null;
        CollectionBox.SelectedIndex=CollectionBox.Items.Count>0 ? 0 : -1;
        collectionId=0;
        PinnedOnly.IsChecked=false;
        selectedSource="";
        FiltersButton.Content="Filters";
        populating=false;
        if(AllTab.IsChecked!=true) AllTab.IsChecked=true;
        else Refresh();
        Search.Focus();
    }

    void FilterChanged(object sender,RoutedEventArgs e)
    {
        if (!IsInitialized) return;
        filter = sender == ImagesTab ? Filter.Images : sender == LinksTab ? Filter.Links : sender == TextTab ? Filter.Text : Filter.All;
        entries.Clear();
        Refresh();
    }

    void Refresh(long? select=null) => Load(false,select);
    async void Load(bool append,long? select=null)
    {
        if (exiting || !IsVisible || (append && (fetching || !more || entries.Count == 0))) return;
        int version = ++revision;
        fetching = true;
        try
        {
            var page = await store.Page(Search.Text,append ? entries[^1].Id : long.MaxValue,filter,selectedSource,DayBox.SelectedDate,PinnedOnly.IsChecked==true,collectionId);
            if (version != revision || exiting || !IsVisible) return;
            more = page.Count == History.PageSize;
            bool restoreList=Rows.IsKeyboardFocusWithin;
            long? selected = select ?? (Rows.SelectedItem as Entry)?.Id;
            if (!append) entries.Clear();
            foreach (var entry in page) entries.Add(entry);
            if (!append && entries.Count > 0)
            {
                Rows.SelectedItem = entries.FirstOrDefault(e=>e.Id == selected) ?? entries[0];
                Rows.ScrollIntoView(Rows.SelectedItem);
            }
            if (!append && restoreList) FocusSelection();
            Empty.Text = entries.Count > 0 ? "" : Search.Text.Length > 0 || filter != Filter.All || HasCriteria ? "No matching items." : "Copy something to start your history.";
            EnableCommands();
        }
        catch { Notify("Unable to load history."); }
        finally { if (version == revision) fetching = false; }
    }

    void SearchChanged(object sender,TextChangedEventArgs e)
    {
        if (!IsInitialized) return;
        Placeholder.Visibility = Search.Text.Length == 0 ? Visibility.Visible : Visibility.Hidden;
        ClearQuery.Visibility=Search.Text.Length==0 ? Visibility.Collapsed : Visibility.Visible;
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
        PinButton.Content=entry?.Pinned==true ? "Unpin" : "Pin";
        PinButton.IsEnabled = PasteButton.IsEnabled = DeleteButton.IsEnabled = entry!=null;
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

    void FocusSelection()
    {
        if(Rows.SelectedItem==null) { Rows.Focus(); return; }
        Rows.ScrollIntoView(Rows.SelectedItem);
        Rows.UpdateLayout();
        if(Rows.ItemContainerGenerator.ContainerFromItem(Rows.SelectedItem) is ListBoxItem row) row.Focus();
        else Rows.Focus();
    }

    bool previewing;
    async void PreviewSelected(object sender,RoutedEventArgs e)
    {
        if (previewing || Rows.SelectedItem is not Entry entry) return;
        previewing=true;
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
            // An import refresh can replace the row object without changing its immutable content.
            if (exiting || !IsVisible || !IsActive || Rows.SelectedItem is not Entry current || current.Id!=entry.Id) return;
            var dialog=new Window { Title=entry.AppName+"   ·   "+(entry.IsImage ? entry.Dimensions : "Text preview"),
                Width=Width*0.9, Height=Height*0.9, Owner=this, WindowStartupLocation=WindowStartupLocation.CenterOwner,
                ShowInTaskbar=false, Content=view };
            dialog.Loaded+=(_,_)=>view.Focus();
            dialog.PreviewKeyDown+=(_,key)=>{ if(key.Key==Key.Escape) { key.Handled=true; dialog.Close(); } };
            dialog.ShowDialog();
            if(!exiting && IsVisible && IsActive) FocusSelection();
        }
        catch { Notify("Preview unavailable. The original may be missing or damaged."); }
        finally { previewing=false; }
    }
    void Selection(object sender, SelectionChangedEventArgs e) => EnableCommands();
    void Keys(object sender,KeyEventArgs e)
    {
        // Keep native editing in search, including Space, Delete and Ctrl+Z.
        if(e.IsRepeat && (e.Key==Key.Escape || e.Key==Key.Enter ||
            (Rows.IsKeyboardFocusWithin && e.Key is Key.Delete or Key.Space) ||
            (Keyboard.Modifiers==ModifierKeys.Control && e.Key is Key.P or Key.F)))
        {
            e.Handled=true;
            return;
        }
        if (e.Key==Key.F && Keyboard.Modifiers==ModifierKeys.Control) ToggleFilters(sender,e);
        else if (e.Key == Key.Escape)
        {
            if(CollectionBox.IsDropDownOpen || SourceBox.IsDropDownOpen || DayBox.IsDropDownOpen) return;
            if (FiltersPanel.IsVisible) { FiltersPanel.Visibility=Visibility.Collapsed; Search.Focus(); }
            else if (Preferences.IsVisible) { Preferences.Visibility = Visibility.Collapsed; Search.Focus(); }
            else if (Search.Text.Length != 0) ClearSearch(sender,e);
            else Dismiss();
        }
        else if (Shortcut.IsKeyboardFocused && e.Key == Key.Enter) SaveShortcut(sender,e);
        else if (e.Key==Key.P && Keyboard.Modifiers==ModifierKeys.Control && !Shortcut.IsKeyboardFocused) PinSelected(sender,e);
        else if (!(Rows.IsKeyboardFocusWithin || Search.IsKeyboardFocused)) return;
        else if (e.Key is Key.Up or Key.Down && entries.Count > 0)
        {
            Rows.SelectedIndex = Math.Clamp(Rows.SelectedIndex + (e.Key == Key.Down ? 1 : -1),0,entries.Count-1);
            FocusSelection();
            if (Rows.SelectedIndex >= entries.Count-4) Load(true);
        }
        else if (e.Key == Key.Enter && Keyboard.Modifiers is ModifierKeys.None or ModifierKeys.Shift)
            PasteSelected(Keyboard.Modifiers==ModifierKeys.Shift ? Alternate : PasteButton,e);
        else if (e.Key == Key.Space && Rows.IsKeyboardFocusWithin) PreviewSelected(sender,e);
        else if (e.Key == Key.Delete && Keyboard.Modifiers==ModifierKeys.None && Rows.IsKeyboardFocusWithin) DeleteSelected(sender,e);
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
            await desktop.Paste(value,target,HidePopup,CanWrite);
        }
        catch { Notify("Paste could not finish. Check the clipboard and try again."); }
        finally { pasting = false; }
    }

    async void PinSelected(object sender,RoutedEventArgs e)
    {
        if (Rows.SelectedItem is not Entry entry) return;
        if(entry.Pinned && !entry.Collected && !ConfirmExpiry(this,entry)) return;
        try
        {
            if(!await store.SetPinned(entry.Id,!entry.Pinned)) Notify("Entry no longer available.");
            Schedule();
            Refresh();
        }
        catch { Notify("Could not change the pin."); }
    }

    internal static bool ConfirmExpiry(Window owner,Entry entry) =>
        entry.Created>DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()-Policy.Week ||
        MessageBox.Show(owner,"This item is at least seven days old. Removing its last protection will permanently delete it. Continue?",
            "Remove protection",MessageBoxButton.YesNo,MessageBoxImage.Warning,MessageBoxResult.No)==MessageBoxResult.Yes;

    async void ManageCollections(object sender,RoutedEventArgs e)
    {
        try
        {
            new CollectionEditor(store,Rows.SelectedItem as Entry) {Owner=this}.ShowDialog();
            await LoadCollections();
        }
        catch { Notify("Could not load collections."); }
        if(!exiting) { Schedule(); Refresh(); Search.Focus(); }
    }

    async void DeleteSelected(object sender,RoutedEventArgs e)
    {
        if (Rows.SelectedItem is not Entry entry) return;
        try
        {
            await store.Delete(entry.Id);
            if (exiting) return;
            lastRemoved = entry.Id;
            CommandManager.InvalidateRequerySuggested();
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
        CommandManager.InvalidateRequerySuggested();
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
            Schedule();
            Refresh(id);
        }
        catch { Notify("Could not undo deletion."); }
    }

    void OpenData(object sender,RoutedEventArgs e)
    {
        var dialog=new DataWindow(this,store);
        tray.ContextMenuStrip!.Enabled=false;
        try { dialog.ShowDialog(); }
        finally { tray.ContextMenuStrip!.Enabled=true; }
        if(dialog.ResetCompleted) { Quit(); return; }
        if(exiting) return;
        if(dialog.Cleared) EndUndo();
        if(dialog.Changed) { Schedule(); Refresh(); }
        DataButton.Focus();
    }

    internal async Task<bool> ResetLocalData()
    {
        bool paused=desktop.Paused;
        desktop.Pause(true);
        try
        {
            bool cleaned=await store.DeleteAll();
            if(startup!=null)
            {
                var state=startup.State();
                if(state==StartupState.Unavailable || state==StartupState.Registered && !startup.Set(false))
                    cleaned=false;
            }
            return cleaned;
        }
        catch { desktop.Pause(paused); throw; }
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

    void OpenPrivacy(object sender,RoutedEventArgs e)
    {
        var dialog=new PrivacyWindow(store,this);
        dialog.ShowDialog();
        if(!exiting && IsVisible) ((Button)sender).Focus();
    }

    void ToggleOptions(object sender,RoutedEventArgs e)
    {
        FiltersPanel.Visibility=Visibility.Collapsed;
        Preferences.Visibility = Preferences.IsVisible ? Visibility.Collapsed : Visibility.Visible;
    }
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
        Microsoft.Win32.SystemEvents.UserPreferenceChanged-=SystemThemeChanged;
        cleanup.Stop(); debounce.Stop(); undoTimer.Stop();
        desktop.Dispose();
        tray.ContextMenuStrip?.Dispose();
        tray.Dispose();
    }
}
