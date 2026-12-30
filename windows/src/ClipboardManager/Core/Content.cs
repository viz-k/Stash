using System;
using System.IO;
using System.Text;

namespace ClipboardManager.Core;

internal sealed record Content(string Text, byte[]? Html = null, byte[]? Rtf = null,
    byte[]? Png = null, byte[]? Dib = null)
{
    public bool IsImage => Png != null || Dib != null;
    public long Size => 2L*Text.Length + (Html?.Length ?? 0) + (Rtf?.Length ?? 0)
        + (Png?.Length ?? 0) + (Dib?.Length ?? 0);

    internal bool Safe(string source)
    {
        if (!Policy.Allowed(IsImage && Text.Length == 0 ? "Image" : Text,source)) return false;
        foreach (var bytes in new[]{ Html,Rtf })
        {
            if (bytes == null) continue;
            if (bytes.Length > 10_000_000) throw new InvalidDataException();
            if (!Policy.Allowed(Encoding.UTF8.GetString(bytes).TrimEnd('\0'),source,true)) return false;
        }
        return true;
    }
}
