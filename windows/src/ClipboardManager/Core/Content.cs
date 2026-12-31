using System;
using System.IO;
using System.Text;
using System.Globalization;

namespace ClipboardManager.Core;

internal sealed record Content(string Text, byte[]? Html = null, byte[]? Rtf = null,
    byte[]? Png = null, byte[]? Dib = null)
{
    public bool IsImage => Png != null || Dib != null;
    public long Size => 2L*Text.Length + (Html?.Length ?? 0) + (Rtf?.Length ?? 0)
        + (Png?.Length ?? 0) + (Dib?.Length ?? 0);

    internal Content? ForStorage(string source,AppExclusions? apps=null)
    {
        if (!Policy.Allowed(IsImage && Text.Length == 0 ? "Image" : Text,source,apps)) return null;
        Policy.Decision Check(byte[]? bytes)
        {
            if (bytes == null) return Policy.Decision.Allow;
            if (bytes.Length > 10_000_000) throw new InvalidDataException();
            return Policy.Inspect(Encoding.UTF8.GetString(bytes).TrimEnd('\0'),source,true,apps);
        }
        var html=Check(Html);
        var rtf=Check(Rtf);
        if (html==Policy.Decision.Reject || rtf==Policy.Decision.Reject) return null;
        // Office metadata can contain long numeric IDs. Never persist the flagged
        // bytes. Keep only independently screened alternatives and Unicode.
        if (html==Policy.Decision.Allow && rtf==Policy.Decision.Allow) return this;
        byte[]? fallback=null;
        if (html==Policy.Decision.CardPattern && source.Equals("WINWORD",StringComparison.OrdinalIgnoreCase))
        {
            var fragment=WordFragment(Html!);
            if (fragment!=null && Check(fragment)==Policy.Decision.Allow) fallback=fragment;
        }
        return this with { Html=html==Policy.Decision.Allow ? Html : fallback,
                           Rtf=rtf==Policy.Decision.Allow ? Rtf : null };
    }

    // CF_HTML offsets count UTF-8 bytes. Never retain the original header or
    // surrounding Office document when the original fails numeric screening.
    static byte[]? WordFragment(byte[] data)
    {
        var lines=Encoding.ASCII.GetString(data,0,Math.Min(1024,data.Length)).Split('\n');
        int Offset(string field)
        {
            foreach(var line in lines)
            {
                if(line.Contains('<')) break;
                if(line.StartsWith(field,StringComparison.OrdinalIgnoreCase) &&
                    int.TryParse(line.AsSpan(field.Length).Trim(),NumberStyles.None,
                        CultureInfo.InvariantCulture,out int offset)) return offset;
            }
            return -1;
        }
        int start=Offset("StartFragment:"), end=Offset("EndFragment:");
        int body=Offset("StartHTML:"), limit=Offset("EndHTML:");
        if(body<=0 || start<body || end<=start || end>limit || limit>data.Length) return null;
        const string header="Version:1.0\r\nStartHTML:{0:D10}\r\nEndHTML:{1:D10}\r\nStartFragment:{2:D10}\r\nEndFragment:{3:D10}\r\n";
        const string prefix="<html><body><!--StartFragment-->";
        const string suffix="<!--EndFragment--></body></html>";
        int first=string.Format(CultureInfo.InvariantCulture,header,0,0,0,0).Length;
        int from=first+prefix.Length, to=from+(end-start), total=to+suffix.Length;
        if(total>10_000_000) return null;
        var result=new byte[total];
        Encoding.ASCII.GetBytes(string.Format(CultureInfo.InvariantCulture,header,first,total,from,to)+prefix,result);
        data.AsSpan(start,end-start).CopyTo(result.AsSpan(from));
        Encoding.ASCII.GetBytes(suffix,result.AsSpan(to));
        return result;
    }
}
