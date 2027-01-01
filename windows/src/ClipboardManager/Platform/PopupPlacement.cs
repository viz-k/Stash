using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace ClipboardManager.Platform;

internal static class PopupPlacement
{
    internal static Rectangle Bounds(Rectangle area,uint dpi)
    {
        int Pixels(int dips)=>(int)Math.Round(dips*(dpi==0 ? 96 : dpi)/96d);
        int width=Math.Min(Pixels(820),area.Width);
        int height=Math.Min(Pixels(600),area.Height);
        return new Rectangle(area.Left+(area.Width-width)/2,area.Top+(area.Height-height)/2,width,height);
    }

    internal static bool Center(nint window)
    {
        var cursor=Cursor.Position;
        var area=Screen.FromPoint(cursor).WorkingArea;
        var monitor=MonitorFromPoint(cursor,2); // nearest monitor
        if(GetDpiForMonitor(monitor,0,out uint dpi,out _)!=0) return false;
        var rect=Bounds(area,dpi);
        const uint keepZOrderAndFocus=0x0004 | 0x0010;
        bool Place()=>SetWindowPos(window,0,rect.X,rect.Y,rect.Width,rect.Height,keepZOrderAndFocus);
        // WPF may resize in response to WM_DPICHANGED during the first move.
        bool changing=MonitorFromWindow(window,2)!=monitor;
        return Place() && (!changing || Place());
    }

    [DllImport("user32.dll")] static extern nint MonitorFromPoint(Point point,uint flags);
    [DllImport("user32.dll")] static extern nint MonitorFromWindow(nint hwnd,uint flags);
    [DllImport("shcore.dll")] static extern int GetDpiForMonitor(nint monitor,int type,out uint x,out uint y);
    [DllImport("user32.dll")] static extern bool SetWindowPos(nint hwnd,nint after,int x,int y,int width,int height,uint flags);
}
