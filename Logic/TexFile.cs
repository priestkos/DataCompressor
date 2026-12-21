namespace DataCompressor.Logic;

/// <summary>The FFXIV .tex container: an 80-byte header, then every mip level back to back. Layout taken from two
/// independent sources that agree: Lumina's <c>TexFile.TexHeader</c> (dev distrib, explicit field offsets) and
/// Penumbra 1.7.2.1's <c>TexFileParser</c> (decompiled; it reads and writes the same fields):
/// <code>
///  0  uint32    attribute (0x00800000 = plain 2D texture)
///  4  uint32    format
///  8  uint16    width       10 uint16 height      12 uint16 depth
/// 14  byte      mip count in the low 7 bits; bit 7 is a flag Penumbra keeps but does not explain
/// 15  byte      array size (0 for a plain 2D texture; some tools write 1)
/// 16  uint32[3] LoD mip indices (0,1,2 or 0,0,0 in practice)
/// 28  uint32[13] byte offset of each mip level from the start of the file (0 = no such level)
/// </code></summary>
internal static class TexFile
{
    public const int HeaderSize = 80;
    public const int MaxMips = 13;
    public const uint Texture2D = 0x0080_0000;
    private const uint TextureTypeMask = 0x0040_0000 | 0x0080_0000 | 0x0100_0000 | 0x1000_0000 | 0x0200_0000;

    // Format codes from Lumina's TexFile.TextureFormat (and Penumbra's ToDXGI table).
    public const uint L8 = 0x1130, A8 = 0x1131, B4G4R4A4 = 0x1440, B5G5R5A1 = 0x1441, B8G8R8A8 = 0x1450, B8G8R8X8 = 0x1451;
    public const uint R32F = 0x2150, R16G16F = 0x2250, R32G32F = 0x2260, R16G16B16A16F = 0x2460, R32G32B32A32F = 0x2470;
    public const uint Bc1 = 0x3420, Bc2 = 0x3430, Bc3 = 0x3431, Bc4 = 0x6120, Bc5 = 0x6230, Bc6H = 0x6330, Bc7 = 0x6432;

    /// <summary>Bytes per 4x4 block, or 0 for a format that is not block-compressed.</summary>
    public static int BlockBytes(uint format) => format switch
    {
        Bc1 or Bc4 => 8,
        Bc2 or Bc3 or Bc5 or Bc6H or Bc7 => 16,
        _ => 0,
    };

    /// <summary>Bits per pixel of an uncompressed format, or 0.</summary>
    public static int BitsPerPixel(uint format) => format switch
    {
        L8 or A8 => 8,
        B4G4R4A4 or B5G5R5A1 => 16,
        B8G8R8A8 or B8G8R8X8 or R32F or R16G16F => 32,
        R32G32F or R16G16B16A16F => 64,
        R32G32B32A32F => 128,
        _ => 0,
    };

    public static bool IsBlockCompressed(uint format) => BlockBytes(format) > 0;

    public static bool IsKnown(uint format) => BlockBytes(format) > 0 || BitsPerPixel(format) > 0;

    /// <summary>Plain 8-bit BGRA (4 bytes a pixel): the only formats DataCompressor converts.</summary>
    public static bool IsBgra8(uint format) => format is B8G8R8A8 or B8G8R8X8;

    public static string FormatName(uint format) => format switch
    {
        L8 => "L8", A8 => "A8", B4G4R4A4 => "BGRA4", B5G5R5A1 => "BGR5A1", B8G8R8A8 => "BGRA8", B8G8R8X8 => "BGRX8",
        R32F => "R32F", R16G16F => "RG16F", R32G32F => "RG32F", R16G16B16A16F => "RGBA16F", R32G32B32A32F => "RGBA32F",
        Bc1 => "BC1", Bc2 => "BC2", Bc3 => "BC3", Bc4 => "BC4", Bc5 => "BC5", Bc6H => "BC6H", Bc7 => "BC7",
        _ => $"0x{format:X4}",
    };

    /// <summary>Size of one mip level. Block formats round each side up to whole 4x4 blocks (at least one block),
    /// the rule DirectXTex and the texture skill's verified reader use.</summary>
    public static long MipBytes(uint format, int width, int height)
    {
        width = Math.Max(1, width);
        height = Math.Max(1, height);
        var block = BlockBytes(format);
        if (block > 0)
            return (long)Math.Max(1, (width + 3) / 4) * Math.Max(1, (height + 3) / 4) * block;
        return (long)width * height * BitsPerPixel(format) / 8;
    }

    /// <summary>Bytes of mip levels <paramref name="first"/> .. <paramref name="first"/>+<paramref name="count"/>-1 of a
    /// texture whose level 0 is <paramref name="width"/> x <paramref name="height"/>.</summary>
    public static long ChainBytes(uint format, int width, int height, int first, int count)
    {
        long total = 0;
        for (var i = first; i < first + count; i++)
            total += MipBytes(format, Math.Max(1, width >> i), Math.Max(1, height >> i));
        return total;
    }

    /// <summary>The number of levels Penumbra generates when asked for mip maps: down to 1x1, capped at 13
    /// (Penumbra 1.7.2.1 TextureManager.AddMipMaps: Math.Min(13, 1 + Log2(max(w, h)))).</summary>
    public static int FullChainLevels(int width, int height) =>
        Math.Min(MaxMips, 1 + (int)Math.Floor(Math.Log2(Math.Max(1, Math.Max(width, height)))));

    /// <summary>Reads the header. Never throws for bad data: returns null with the reason.</summary>
    public static TexInfo? Parse(ReadOnlySpan<byte> header, long fileLength, out string? error)
    {
        error = null;
        if (header.Length < HeaderSize || fileLength < HeaderSize)
        {
            error = "file is shorter than a .tex header";
            return null;
        }

        var attribute = U32(header, 0);
        var format = U32(header, 4);
        int width = U16(header, 8), height = U16(header, 10), depth = U16(header, 12);
        var mipByte = header[14];
        var mips = mipByte & 0x7F;
        var lods = new uint[3];
        for (var i = 0; i < 3; i++)
            lods[i] = U32(header, 16 + 4 * i);
        var offsets = new uint[MaxMips];
        for (var i = 0; i < MaxMips; i++)
            offsets[i] = U32(header, 28 + 4 * i);

        if ((attribute & TextureTypeMask) != Texture2D)
        {
            error = "not a plain 2D texture (cube, 3D or array)";
            return null;
        }

        if (width < 1 || height < 1 || depth > 1)
        {
            error = $"bad size {width}x{height}x{depth}";
            return null;
        }

        if (mips is < 1 or > MaxMips)
        {
            error = $"bad mip count {mips}";
            return null;
        }

        if (!IsKnown(format))
        {
            error = $"unknown format 0x{format:X4}";
            return null;
        }

        // Levels actually present: the offset must be where the previous level ends and the level must fit in the
        // file. Penumbra's CountMipLevels stops at the same first mismatch.
        var usable = 0;
        long cursor = HeaderSize;
        for (var i = 0; i < mips; i++)
        {
            var size = MipBytes(format, Math.Max(1, width >> i), Math.Max(1, height >> i));
            if (offsets[i] != cursor || cursor + size > fileLength)
                break;
            cursor += size;
            usable++;
        }

        return new TexInfo(attribute, format, width, height, mips, (mipByte & 0x80) != 0, header[15], lods, offsets, fileLength,
                           usable, cursor);
    }

    /// <summary>Reads the first 80 bytes of a file (shared read: the game or Penumbra may have it open).</summary>
    public static TexInfo? ReadInfo(string path, out string? error)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Span<byte> header = stackalloc byte[HeaderSize];
            var read = stream.ReadAtLeast(header, HeaderSize, throwOnEndOfStream: false);
            return Parse(header[..read], stream.Length, out error);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = ex.Message;
            return null;
        }
    }

    /// <summary>A header with sequential offsets for <paramref name="mips"/> levels.</summary>
    public static byte[] BuildHeader(uint attribute, uint format, int width, int height, int mips, bool mipFlag, byte arraySize,
                                     ReadOnlySpan<uint> lods)
    {
        if (width is < 1 or > ushort.MaxValue || height is < 1 or > ushort.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(width), $"{width}x{height}");
        if (mips is < 1 or > MaxMips)
            throw new ArgumentOutOfRangeException(nameof(mips), mips.ToString());

        var h = new byte[HeaderSize];
        W32(h, 0, attribute);
        W32(h, 4, format);
        W16(h, 8, (ushort)width);
        W16(h, 10, (ushort)height);
        W16(h, 12, 1);
        h[14] = (byte)(mips | (mipFlag ? 0x80 : 0));
        h[15] = arraySize;
        for (var i = 0; i < 3; i++)
            W32(h, 16 + 4 * i, Math.Min(i < lods.Length ? lods[i] : 0u, (uint)(mips - 1)));
        long cursor = HeaderSize;
        for (var i = 0; i < mips; i++)
        {
            W32(h, 28 + 4 * i, (uint)cursor);
            cursor += MipBytes(format, Math.Max(1, width >> i), Math.Max(1, height >> i));
        }

        return h;
    }

    /// <summary>Writes a copy of <paramref name="source"/> without its top <paramref name="drop"/> mip levels: level
    /// <paramref name="drop"/> becomes level 0. The stored pixel data is copied byte for byte, so nothing is decoded or
    /// re-encoded. Needs a regular file (every declared level present and in order) with more than
    /// <paramref name="drop"/> levels.</summary>
    public static void WriteWithoutTopMips(string source, TexInfo info, int drop, Stream destination)
    {
        if (!info.IsRegular)
            throw new InvalidDataException("the mip table is irregular");
        if (drop < 1 || drop >= info.UsableMips)
            throw new ArgumentOutOfRangeException(nameof(drop), $"{drop} of {info.UsableMips} levels");

        var width = Math.Max(1, info.Width >> drop);
        var height = Math.Max(1, info.Height >> drop);
        var mips = info.UsableMips - drop;
        var header = BuildHeader(info.Attribute, info.Format, width, height, mips, info.MipFlag, info.ArraySize, info.LodOffsets);
        var length = ChainBytes(info.Format, width, height, 0, mips);
        if (length != ChainBytes(info.Format, info.Width, info.Height, drop, mips))
            throw new InvalidDataException("level sizes do not line up"); // cannot happen with the shift rule; guard anyway

        destination.Write(header);
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (input.Length != info.FileLength)
            throw new IOException("the file changed while it was read");
        input.Position = info.SurfaceOffsets[drop];
        CopyExactly(input, destination, length);
    }

    private static void CopyExactly(Stream from, Stream to, long count)
    {
        var buffer = new byte[1 << 20];
        while (count > 0)
        {
            var n = from.Read(buffer, 0, (int)Math.Min(buffer.Length, count));
            if (n <= 0)
                throw new EndOfStreamException();
            to.Write(buffer, 0, n);
            count -= n;
        }
    }

    private static uint U32(ReadOnlySpan<byte> b, int at) => (uint)(b[at] | b[at + 1] << 8 | b[at + 2] << 16 | b[at + 3] << 24);

    private static int U16(ReadOnlySpan<byte> b, int at) => b[at] | b[at + 1] << 8;

    private static void W32(byte[] b, int at, uint v)
    {
        b[at] = (byte)v;
        b[at + 1] = (byte)(v >> 8);
        b[at + 2] = (byte)(v >> 16);
        b[at + 3] = (byte)(v >> 24);
    }

    private static void W16(byte[] b, int at, ushort v)
    {
        b[at] = (byte)v;
        b[at + 1] = (byte)(v >> 8);
    }
}

/// <summary>A parsed header. <see cref="UsableMips"/> counts the levels that are really there (in order, inside the
/// file); <see cref="DataEnd"/> is where the last of them ends.</summary>
internal sealed record TexInfo(uint Attribute, uint Format, int Width, int Height, int MipCount, bool MipFlag, byte ArraySize,
                               uint[] LodOffsets, uint[] SurfaceOffsets, long FileLength, int UsableMips, long DataEnd)
{
    /// <summary>Every declared level is present, in order. Irregular files are left alone.</summary>
    public bool IsRegular => UsableMips == MipCount;

    /// <summary>Approximate video memory: the pixel data, which the GPU holds as stored.</summary>
    public long DataBytes => DataEnd - TexFile.HeaderSize;
}
