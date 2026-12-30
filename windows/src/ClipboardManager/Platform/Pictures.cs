using System;
using System.Buffers.Binary;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ClipboardManager.Platform;

internal static class Pictures
{
    internal const int MaxBytes = 128 * 1024 * 1024;
    internal static void Validate(int width,int height)
    {
        if (width <= 0 || height <= 0 || (long)width * height > 100_000_000)
            throw new InvalidDataException("Invalid dimensions");
    }

    static (int Width,int Height) CheckPng(byte[] bytes)
    {
        if (bytes.Length is < 45 or > MaxBytes ||
            !bytes.AsSpan(0,8).SequenceEqual(new byte[]{137,80,78,71,13,10,26,10}) ||
            !bytes.AsSpan(12,4).SequenceEqual("IHDR"u8)) throw new InvalidDataException();
        int width=BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(16));
        int height=BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(20));
        Validate(width,height);
        int offset = 8;
        while (offset <= bytes.Length-12)
        {
            int length = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(offset));
            if (length < 0 || length > bytes.Length-offset-12) throw new InvalidDataException();
            var type = bytes.AsSpan(offset+4,4);
            if (type.SequenceEqual("acTL"u8)) throw new InvalidDataException("Animated PNG");
            if (type.SequenceEqual("IEND"u8)) return (width,height);
            offset += 12 + length;
        }
        throw new InvalidDataException();
    }

    public static BitmapSource Decode(byte[] png,int maxSide=0) => Decode(png,maxSide,out _);

    public static BitmapSource Decode(byte[] png,int maxSide,out (int Width,int Height) original)
    {
        original=CheckPng(png);
        using var input = new MemoryStream(png,false);
        var image = new BitmapImage();
        image.BeginInit();
        image.StreamSource=input;
        image.CacheOption=BitmapCacheOption.OnLoad;
        var (w,h)=original;
        if (maxSide > 0 && Math.Max(w,h)>maxSide)
        {
            if (w>=h) image.DecodePixelWidth=maxSide;
            else image.DecodePixelHeight=maxSide;
        }
        image.EndInit();
        image.Freeze();
        return image;
    }

    public static byte[] Encode(BitmapSource image)
    {
        Validate(image.PixelWidth,image.PixelHeight);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var output = new MemoryStream();
        encoder.Save(output);
        if (output.Length>MaxBytes) throw new InvalidDataException();
        return output.ToArray();
    }

    static (int Width,int Height,int Offset,int Stride,bool BottomUp,PixelFormat Format) Layout(byte[] data)
    {
        if (data.Length is < 40 or > MaxBytes) throw new InvalidDataException();
        int header=BitConverter.ToInt32(data,0), w=BitConverter.ToInt32(data,4),
            signedHeight=BitConverter.ToInt32(data,8), compression=BitConverter.ToInt32(data,16);
        int bits=BitConverter.ToUInt16(data,14);
        if (header is not (40 or 108 or 124) || header>data.Length ||
            signedHeight==int.MinValue || BitConverter.ToUInt16(data,12)!=1 ||
            bits is not (24 or 32) || compression is not (0 or 3) ||
            BitConverter.ToUInt32(data,32)!=0) throw new InvalidDataException();
        int h=Math.Abs(signedHeight);
        Validate(w,h);
        long stride=((long)w*bits+31)/32*4;
        int offset=header;
        bool alpha=false;
        if (compression==3)
        {
            if (bits!=32 || data.Length<52 || BitConverter.ToUInt32(data,40)!=0xff0000 ||
                BitConverter.ToUInt32(data,44)!=0xff00 || BitConverter.ToUInt32(data,48)!=0xff)
                throw new InvalidDataException();
            if (header==40) offset+=12;
            alpha=header>=108 && BitConverter.ToUInt32(data,52)==0xff000000;
        }
        if (stride*h>data.Length-offset) throw new InvalidDataException();
        var format=bits==24 ? PixelFormats.Bgr24 : alpha ? PixelFormats.Bgra32 : PixelFormats.Bgr32;
        return (w,h,offset,(int)stride,signedHeight>0,format);
    }

    internal static byte[]? ReadDib(Func<uint,byte[]?> read)
    {
        // Windows may synthesize a legacy CF_DIB without the CF_DIBV5 alpha mask.
        try
        {
            var v5=read(17);
            if (v5!=null)
            {
                Layout(v5);
                return v5;
            }
        }
        catch (InvalidDataException)
        {
            return read(8) ?? throw new InvalidDataException("Unsupported clipboard bitmap");
        }
        return read(8);
    }

    public static byte[] FromDib(byte[] data)
    {
        var (w,h,offset,stride,bottomUp,format)=Layout(data);
        var pixels=new byte[stride*h];
        for(int y=0;y<h;y++)
            Buffer.BlockCopy(data,offset+(bottomUp?h-y-1:y)*stride,pixels,y*stride,stride);
        return Encode(BitmapSource.Create(w,h,96,96,format,null,pixels,stride));
    }
}
