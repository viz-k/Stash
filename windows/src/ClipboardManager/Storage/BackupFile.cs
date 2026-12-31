using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using ClipboardManager.Core;
using ClipboardManager.Platform;

namespace ClipboardManager.Storage;

// Stash v1 has no archive paths or compression. Each record contains four
// length-prefixed payloads in fixed order. The last 32 bytes cover the entire file.
internal sealed record Manifest(string Format,int Version,string[] Collections,long Count);
internal sealed record ClipHeader(long Created,string Source,bool Pinned,int[] Groups);
internal sealed record ImportResult(long Added,long Matched,long Expired,long Filtered);

internal static class BackupFile
{
    const int MetadataLimit=16*1024*1024;
    static readonly UnicodeEncoding TextEncoding=new(false,false,true);

    static byte[] Checksum(FileStream file,long length,CancellationToken cancel)
    {
        file.Position=0;
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer=new byte[128*1024];
        while(length>0)
        {
            cancel.ThrowIfCancellationRequested();
            int n=(int)Math.Min(length,buffer.Length);
            file.ReadExactly(buffer,0,n);
            hash.AppendData(buffer,0,n);
            length-=n;
        }
        return hash.GetHashAndReset();
    }

    internal static void Write(string path,Action<BinaryWriter> export,CancellationToken cancel)
    {
        path=Path.GetFullPath(path);
        if(!Path.GetExtension(path).Equals(".stash",StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException();
        cancel.ThrowIfCancellationRequested();
        string stage=Path.Combine(Path.GetDirectoryName(path)!,"Stash-"+Guid.NewGuid().ToString("N")+".part");
        var output=new FileStream(stage,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None);
        try
        {
            using(output)
            {
                using(var writer=new BinaryWriter(output,Encoding.UTF8,true)) export(writer);
                output.Write(Checksum(output,output.Length,cancel));
                output.Flush(true);
            }
            cancel.ThrowIfCancellationRequested();
            File.Move(stage,path,true);
        }
        finally { if(File.Exists(stage)) File.Delete(stage); }
    }

    internal static void Verify(FileStream file,CancellationToken cancel)
    {
        if(file.Length<36) throw new InvalidDataException();
        byte[] actual=Checksum(file,file.Length-32,cancel);
        Span<byte> expected=stackalloc byte[32];
        file.ReadExactly(expected);
        if(!expected.SequenceEqual(actual)) throw new InvalidDataException();
        file.Position=0;
    }

    static void Block(BinaryWriter writer,byte[]? data,int limit)
    {
        if(data?.Length>limit) throw new InvalidDataException();
        writer.Write(data?.Length ?? 0);
        if(data!=null) writer.Write(data);
    }

    static byte[]? Block(BinaryReader reader,int limit)
    {
        int size=reader.ReadInt32();
        if(size<0 || size>limit || size>reader.BaseStream.Length-32-reader.BaseStream.Position)
            throw new InvalidDataException();
        if(size==0) return null;
        var data=new byte[size];
        reader.BaseStream.ReadExactly(data);
        return data;
    }

    internal static void Metadata<T>(BinaryWriter writer,T value) =>
        Block(writer,JsonSerializer.SerializeToUtf8Bytes(value),MetadataLimit);
    internal static T Metadata<T>(BinaryReader reader) where T:class =>
        JsonSerializer.Deserialize<T>(Block(reader,MetadataLimit) ?? throw new InvalidDataException())
            ?? throw new InvalidDataException();

    internal static void WriteContent(BinaryWriter writer,Content item)
    {
        Block(writer,TextEncoding.GetBytes(item.Text),2*Policy.MaxChars);
        Block(writer,item.Html,10_000_000);
        Block(writer,item.Rtf,10_000_000);
        Block(writer,item.Png,Pictures.MaxBytes);
    }

    internal static Content ReadContent(BinaryReader reader)
    {
        var text=TextEncoding.GetString(Block(reader,2*Policy.MaxChars) ?? []);
        var html=Block(reader,10_000_000);
        var rtf=Block(reader,10_000_000);
        var png=Block(reader,Pictures.MaxBytes);
        if(png==null ? text.Length==0 : text.Length!=0 || html!=null || rtf!=null)
            throw new InvalidDataException();
        return new Content(text,html,rtf,png);
    }
}
