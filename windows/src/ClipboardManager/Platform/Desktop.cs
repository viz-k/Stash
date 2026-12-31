using System;
using System.ComponentModel;
using System.IO;
using System.Windows.Media.Imaging;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using ClipboardManager.Core;
using Forms = System.Windows.Forms;

namespace ClipboardManager.Platform;

internal sealed class Desktop : IDisposable
{
    const string User = "user32.dll", Marker = "ClipboardManager.LocalWrite.1";
    readonly HwndSource window = new(new HwndSourceParameters("ClipboardManager.Listener")
        { WindowStyle = 0, Width = 0, Height = 0 });
    readonly uint self = RegisterClipboardFormatW(Marker);
    readonly uint excluded = RegisterClipboardFormatW("ExcludeClipboardContentFromMonitorProcessing");
    readonly uint history = RegisterClipboardFormatW("CanIncludeInClipboardHistory");
    readonly uint cloud = RegisterClipboardFormatW("CanUploadToCloudClipboard");
    readonly uint html = RegisterClipboardFormatW("HTML Format");
    readonly uint rtf = RegisterClipboardFormatW("Rich Text Format");
    readonly uint png = RegisterClipboardFormatW("PNG");
    int hotkey, generation;
    uint latest, own;
    bool stopped;
    public bool Paused { get; private set; }
    public string Shortcut { get; private set; } = "";
    public event Action<Content,string,long>? Captured;
    public event Action<nint>? Open;
    public event Action<string>? Notice;
    internal event Action<string>? CaptureStatus;

    readonly Func<AppExclusions> currentExclusions;
    public Desktop(Func<AppExclusions>? exclusions=null)
    {
        currentExclusions=exclusions ?? (()=>AppExclusions.Defaults);
        window.AddHook(Message);
        if (self == 0 || excluded == 0 || history == 0 || cloud == 0 || !AddClipboardFormatListener(window.Handle))
            throw new Win32Exception();
    }

    public void Pause(bool value) { generation++; Paused = value; }

    public bool Bind(string gesture)
    {
        if (gesture == Shortcut) return hotkey != 0;
        if (!TryParse(gesture,out var mods,out var key)) return false;
        int next = hotkey == 1 ? 2 : 1;
        if (!RegisterHotKey(window.Handle,next,mods | 0x4000,key)) return false;
        if (hotkey != 0) UnregisterHotKey(window.Handle,hotkey);
        hotkey = next;
        Shortcut = gesture;
        return true;
    }

    internal static bool TryParse(string gesture,out uint mods,out uint key)
    {
        mods = 0; key = 0;
        var parts = gesture.ToUpperInvariant().Split('+',StringSplitOptions.TrimEntries);
        foreach (string part in parts[..^1])
        {
            uint flag = part switch { "CTRL"=>2u, "SHIFT"=>4u, "ALT"=>1u, _=>0u };
            if (flag == 0 || (mods & flag) != 0) return false;
            mods |= flag;
        }
        if ((mods & 3) == 0 || parts[^1].Length != 1 || !char.IsAsciiLetterOrDigit(parts[^1][0])) return false;
        key = parts[^1][0];
        return true;
    }

    nint Message(nint hwnd,int msg,nint w,nint l,ref bool handled)
    {
        if (msg == 0x312 && w == hotkey && hotkey != 0) Open?.Invoke(GetForegroundWindow());
        if (msg == 0x31D && !Paused && !stopped)
        {
            var sequence = GetClipboardSequenceNumber();
            if (sequence == 0 || sequence == latest || sequence == own) return 0;
            latest = sequence;
            CaptureStatus?.Invoke("update received");
            _ = Snapshot(sequence,GetClipboardOwner(),generation,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        }
        return 0;
    }

    internal static bool CurrentUpdate(uint requested,uint newest,uint current,uint selfWrite,
        nint initialOwner,nint currentOwner) =>
        requested==newest && current!=0 && current!=selfWrite &&
        (current==requested || (initialOwner!=0 && initialOwner==currentOwner));

    async Task Snapshot(uint sequence,nint initialOwner,int epoch,long created)
    {
        // OLE can notify listeners between SetClipboard and FlushClipboard.
        // Give the owner a chance to finish publishing before opening the clipboard.
        foreach (int wait in new[] { 15,35,80,150 })
        {
            await Task.Delay(wait);
            if (stopped || Paused || generation != epoch || sequence != latest) return;
            if (!OpenClipboard(window.Handle)) continue;
            Content? content = null;
            string? source = null;
            try
            {
                // Another reader may have triggered delayed rendering during the wait.
                // Reconcile only under the lock, before checking privacy on current data.
                var owner=GetClipboardOwner();
                var current=GetClipboardSequenceNumber();
                if (!CurrentUpdate(sequence,latest,current,own,initialOwner,owner))
                { CaptureStatus?.Invoke("superseded update"); return; }
                if (current!=sequence) CaptureStatus?.Invoke("sequence advanced under same owner");
                var reason=BlockedByMarker();
                if (reason!=null) { CaptureStatus?.Invoke(reason); return; }
                GetWindowThreadProcessId(owner,out uint pid);
                if (pid == 0 || pid == Environment.ProcessId)
                { CaptureStatus?.Invoke("unknown or local owner"); return; }
                using var process = Process.GetProcessById((int)pid);
                source = process.ProcessName;
                if(currentExclusions().Blocks(source))
                { CaptureStatus?.Invoke("excluded application"); return; }
                if (IsClipboardFormatAvailable(13))
                {
                    var text=ReadText();
                    if (text.Length>0) content=new Content(text,ReadBytes(html,10_000_000,true),ReadBytes(rtf,10_000_000,true));
                }
                if (content==null)
                {
                    if (IsClipboardFormatAvailable(png))
                        content=new Content("",Png:ReadBytes(png,Pictures.MaxBytes));
                    else if (Pictures.ReadDib(format=>ReadBytes(format,Pictures.MaxBytes)) is { } dib)
                        content=new Content("",Dib:dib);
                }
                // Delayed rendering can advance the sequence while we hold the
                // clipboard open. No other writer can open it until CloseClipboard.
                if (content!=null && GetWindowThreadProcessId(GetClipboardOwner(),out uint finalPid)!=0 &&
                    finalPid==pid && epoch==generation)
                {
                    sequence=GetClipboardSequenceNumber();
                    if (sequence==0 || sequence==own) return;
                    latest=sequence;
                }
                else { CaptureStatus?.Invoke(content==null ? "no supported format" : "owner changed"); return; }
            }
            catch (InvalidDataException)
            {
                Notice?.Invoke("Unsupported or oversized copy. Text limit 10 MB, image input limit 128 MiB.");
                return;
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
            { CaptureStatus?.Invoke("owner unavailable"); return; }
            finally { CloseClipboard(); }
            if (content != null && source != null && !Paused && epoch == generation &&
                sequence == GetClipboardSequenceNumber()) Captured?.Invoke(content,source,created);
            return;
        }
        Notice?.Invoke("Clipboard busy. Copy again to retry.");
    }

    // Decode directly from the locked buffer without a second full-size byte array.
    static string ReadText()
    {
        var handle=GetClipboardData(13);
        var size=GlobalSize(handle);
        if (size is < 2 or > (2*Policy.MaxChars+16)) throw new InvalidDataException();
        var ptr=GlobalLock(handle);
        if (ptr==0) throw new InvalidDataException();
        try
        {
            var raw=Marshal.PtrToStringUni(ptr,(int)size/2)!;
            int end=raw.IndexOf('\0');
            if (end<0 || end>Policy.MaxChars) throw new InvalidDataException();
            return raw[..end];
        }
        finally { GlobalUnlock(handle); }
    }

    static byte[]? ReadBytes(uint format,int limit,bool terminated=false)
    {
        if (format==0 || !IsClipboardFormatAvailable(format)) return null;
        var handle=GetClipboardData(format);
        var size=GlobalSize(handle);
        if (size==0 || size>(nuint)limit) throw new InvalidDataException();
        var ptr=GlobalLock(handle);
        if (ptr==0) throw new InvalidDataException();
        try
        {
            var bytes=new byte[(int)size];
            Marshal.Copy(ptr,bytes,0,bytes.Length);
            if (terminated && Array.IndexOf(bytes,(byte)0) is int end && end>=0)
                Array.Resize(ref bytes,end);
            return bytes.Length==0 ? null : bytes;
        }
        finally { GlobalUnlock(handle); }
    }

    string? BlockedByMarker()
    {
        if (IsClipboardFormatAvailable(excluded)) return "ExcludeClipboardContentFromMonitorProcessing";
        if (IsClipboardFormatAvailable(self)) return "Stash self-write marker";
        return Denial(history,"CanIncludeInClipboardHistory") ?? Denial(cloud,"CanUploadToCloudClipboard");
    }

    static string? Denial(uint format,string name)
    {
        if (!IsClipboardFormatAvailable(format)) return null;
        nint h = GetClipboardData(format);
        if (GlobalSize(h) < 4) return name+" unreadable";
        nint p = GlobalLock(h);
        if (p == 0) return name+" locked";
        try { return Marshal.ReadInt32(p) switch { 1=>null, 0=>name+" denied", _=>name+" invalid" }; }
        finally { GlobalUnlock(h); }
    }

    // Native HTML and RTF clipboard consumers expect a trailing NUL, outside CF_HTML byte offsets.
    static MemoryStream Terminated(byte[] bytes)
    {
        var buffer=new byte[bytes.Length+1];
        bytes.CopyTo(buffer,0);
        return new MemoryStream(buffer,false);
    }

    public static nint Foreground => GetForegroundWindow();
    internal static void RestoreFocus(nint target)
    {
        if (target!=0 && Foreground!=target) SetForegroundWindow(target);
    }

    public static uint ClipboardSequence => GetClipboardSequenceNumber();
    public Task Paste(string text,nint destination,Action hide) => Paste(new Content(text),destination,hide);

    public async Task Paste(Content item,nint destination,Action hide,Func<bool>? canWrite=null)
    {
        var data = new DataObject();
        if (item.Text.Length>0) data.SetText(item.Text);
        if (item.Html!=null) data.SetData(DataFormats.Html,Terminated(item.Html),false);
        if (item.Rtf!=null) data.SetData(DataFormats.Rtf,Terminated(item.Rtf),false);
        if (item.Png!=null)
        {
            var bitmap=await Task.Run(()=>Pictures.Decode(item.Png));
            if (stopped) return;
            data.SetImage(bitmap);
            data.SetData("PNG",new MemoryStream(item.Png),false);
        }
        data.SetData(Marker,new System.IO.MemoryStream(new byte[]{1}));
        // Text can also be stale after an asynchronous database or blob read.
        if (stopped || canWrite?.Invoke()==false) return;
        Clipboard.SetDataObject(data,true);
        own = GetClipboardSequenceNumber();
        uint sequence = own;
        if (sequence == 0 || !IsClipboardFormatAvailable(self) || GetClipboardSequenceNumber() != sequence)
        {
            Notice?.Invoke("Clipboard changed. Paste cancelled.");
            return;
        }
        hide();
        if (destination != 0 && SetForegroundWindow(destination))
        {
            await Task.Delay(80);
            if (stopped) return;
            if (sequence == 0 || GetClipboardSequenceNumber() != sequence)
            { Notice?.Invoke("Clipboard changed. Paste cancelled."); return; }
            if (Keyboard.Modifiers == ModifierKeys.None && Foreground == destination)
            {
                Forms.SendKeys.SendWait("^v");
                return;
            }
        }
        Notice?.Invoke("Copied. Press Ctrl+V in the destination.");
    }

    public void Dispose()
    {
        stopped = true;
        generation++;
        if (hotkey != 0) UnregisterHotKey(window.Handle,hotkey);
        RemoveClipboardFormatListener(window.Handle);
        window.Dispose();
    }

    [DllImport(User)] static extern bool AddClipboardFormatListener(nint h);
    [DllImport(User)] static extern bool RemoveClipboardFormatListener(nint h);
    [DllImport(User)] static extern bool RegisterHotKey(nint h,int id,uint mods,uint key);
    [DllImport(User)] static extern bool UnregisterHotKey(nint h,int id);
    [DllImport(User)] static extern uint GetClipboardSequenceNumber();
    [DllImport(User)] static extern nint GetClipboardOwner();
    [DllImport(User)] static extern uint GetWindowThreadProcessId(nint h,out uint pid);
    [DllImport(User)] static extern bool OpenClipboard(nint h);
    [DllImport(User)] static extern bool CloseClipboard();
    [DllImport(User)] static extern bool IsClipboardFormatAvailable(uint format);
    [DllImport(User)] static extern nint GetClipboardData(uint format);
    [DllImport(User,CharSet=CharSet.Unicode,ExactSpelling=true)] static extern uint RegisterClipboardFormatW(string name);
    [DllImport("kernel32.dll")] static extern nuint GlobalSize(nint h);
    [DllImport("kernel32.dll")] static extern nint GlobalLock(nint h);
    [DllImport("kernel32.dll")] static extern bool GlobalUnlock(nint h);
    [DllImport(User)] static extern nint GetForegroundWindow();
    [DllImport(User)] static extern bool SetForegroundWindow(nint h);
}
