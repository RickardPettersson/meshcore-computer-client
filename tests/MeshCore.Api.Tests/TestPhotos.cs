using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using MeshCore.Host.Images;
using SkiaSharp;

namespace MeshCore.Host.Tests;

/// <summary>Test photos: a red left half and a blue right half, optionally with an EXIF block (orientation + a secret).</summary>
internal static class TestPhotos
{
    public const string Secret = "SECRET-CAMERA GPS 59.3293N";

    public static byte[] Jpeg(int width = 400, int height = 200, ushort? orientation = null)
    {
        using var surface = SKSurface.Create(new SKImageInfo(width, height));
        surface.Canvas.Clear(SKColors.Blue);
        using (var red = new SKPaint { Color = SKColors.Red })
        {
            surface.Canvas.DrawRect(0, 0, width / 2f, height, red);
        }
        using var image = surface.Snapshot();
        using var data = image.Encode(SKEncodedImageFormat.Jpeg, 90);
        var jpeg = data.ToArray();
        return orientation is { } o ? WithExif(jpeg, o) : jpeg;
    }

    public static byte[] Png(int width, int height)
    {
        using var surface = SKSurface.Create(new SKImageInfo(width, height));
        surface.Canvas.Clear(SKColors.Transparent);
        using var image = surface.Snapshot();
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    /// <summary>Inserts an APP1 EXIF segment (TIFF little-endian: Make = <see cref="Secret"/>, Orientation) after SOI.</summary>
    private static byte[] WithExif(byte[] jpeg, ushort orientation)
    {
        var make = Encoding.ASCII.GetBytes(Secret + "\0");
        using var tiff = new MemoryStream();
        using (var w = new BinaryWriter(tiff, Encoding.ASCII, leaveOpen: true))
        {
            w.Write("II"u8); w.Write((ushort)42); w.Write(8u);           // header, IFD0 at 8
            w.Write((ushort)2);                                         // 2 entries
            w.Write((ushort)0x010F); w.Write((ushort)2); w.Write((uint)make.Length); w.Write(8u + 2 + 12 * 2 + 4); // Make → data
            w.Write((ushort)0x0112); w.Write((ushort)3); w.Write(1u); w.Write(orientation); w.Write((ushort)0);    // Orientation
            w.Write(0u);                                                // no next IFD
            w.Write(make);
        }
        var payload = "Exif\0\0"u8.ToArray().Concat(tiff.ToArray()).ToArray();
        var length = payload.Length + 2;
        byte[] app1 = [0xFF, 0xE1, (byte)(length >> 8), (byte)length, .. payload];
        return [.. jpeg[..2], .. app1, .. jpeg[2..]];
    }
}
