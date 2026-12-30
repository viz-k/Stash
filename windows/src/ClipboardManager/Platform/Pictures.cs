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

    static void CheckPng(byte[] bytes)
    {
        if (bytes.Length is < 45 or > MaxBytes ||
            !bytes.AsSpan(0,8).SequenceEqual(new byte[]{137,80,78,71,13,10,26,10}) ||
            !bytes.AsSpan(12,4).SequenceEqual("IHDR"u8)) throw new InvalidDataException();
        Validate(BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(16)),
                 BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(20)));
        int offset = 8;
        while (offset <= bytes.Length-12)
        {
            int length = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(offset));
            if (length < 0 || length > bytes.Length-offset-12) throw new InvalidDataException();
            var type = bytes.AsSpan(offset+4,4);
            if (type.SequenceEqual("acTL"u8)) throw new InvalidDataException("Animated PNG");
            if (type.SequenceEqual("IEND"u8)) return;
            offset += 12 + length;
        }
        throw new InvalidDataException();
    }

    public static BitmapSource Decode(byte[] png,int maxSide=0)
    {
        CheckPng(png);
        using var input = new MemoryStream(png,false);
        var image = new BitmapImage();
        image.BeginInit();
        image.StreamSource=input;
        image.CacheOption=BitmapCacheOption.OnLoad;
        var w=BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16));
        var h=BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20));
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

    public static byte[] FromDib(byte[] data)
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
        var pixels=new byte[(int)(stride*h)];
        for(int y=0;y<h;y++)
            Buffer.BlockCopy(data,offset+(signedHeight>0?h-y-1:y)*(int)stride,pixels,y*(int)stride,(int)stride);
        var format=bits==24 ? PixelFormats.Bgr24 : alpha ? PixelFormats.Bgra32 : PixelFormats.Bgr32;
        return Encode(BitmapSource.Create(w,h,96,96,format,null,pixels,(int)stride));
    }
}
