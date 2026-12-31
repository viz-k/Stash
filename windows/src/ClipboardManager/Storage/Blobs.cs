using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;

namespace ClipboardManager.Storage;

internal sealed class Blobs(string root)
{
    internal static string Hash(byte[]? data) => data==null ? "" : Convert.ToHexString(SHA256.HashData(data));

    public string Save(byte[]? data)
    {
        if (data == null) return "";
        Directory.CreateDirectory(root);
        var id=Hash(data);
        var path=Path.Combine(root,id+".blob");
        if (File.Exists(path)) { Read(id); return id; }
        var stage=Path.Combine(root,Guid.NewGuid().ToString("N")+".part");
        try
        {
            using(var file = new FileStream(stage,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {
                file.Write(data);
                file.Flush(true);
            }
            File.Move(stage,path);
        }
        finally { if(File.Exists(stage)) File.Delete(stage); }
        return id;
    }

    public byte[]? Read(string id)
    {
        if (id.Length==0) return null;
        if (id.Length!=64 || !Array.TrueForAll(id.ToCharArray(),Uri.IsHexDigit)) throw new InvalidDataException();
        var path=Path.Combine(root,id+".blob");
        if (new FileInfo(path).Length>Platform.Pictures.MaxBytes) throw new InvalidDataException();
        var value=File.ReadAllBytes(path);
        return Hash(value)==id ? value : throw new InvalidDataException("Media checksum mismatch");
    }

    public void Collect(Database db)
    {
        if (!Directory.Exists(root)) return;
        var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var row in db.Query("SELECT html,rtf,png,thumb FROM formats",r =>
            new[]{r.Text(0),r.Text(1),r.Text(2),r.Text(3)})) keep.UnionWith(row);
        foreach (var file in Directory.EnumerateFiles(root))
        {
            var key=Path.GetFileNameWithoutExtension(file);
            if (file.EndsWith(".part",StringComparison.Ordinal) && Guid.TryParseExact(key,"N",out _) ||
                file.EndsWith(".blob",StringComparison.Ordinal) && key.Length==64 &&
                Array.TrueForAll(key.ToCharArray(),Uri.IsHexDigit) && !keep.Contains(key)) File.Delete(file);
        }
    }
}
