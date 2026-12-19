using System.Buffers.Binary;
using ImageMagick;

namespace OmniDownloader.WinUI.Helpers;

// Magick's APNG delegate needs an external video executable and loses per-frame
// timing. Repackage compressed frame data as PNGs without re-encoding pixels.
internal static class AnimatedPng
{
    static uint U32(ReadOnlySpan<byte> span) => BinaryPrimitives.ReadUInt32BigEndian(span);
    static void Chunk(Stream stream, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> word = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(word, (uint)data.Length);
        stream.Write(word); stream.Write(type); stream.Write(data);
        uint crc = uint.MaxValue;
        foreach (var value in type) crc = Update(crc, value);
        foreach (var value in data) crc = Update(crc, value);
        BinaryPrimitives.WriteUInt32BigEndian(word, ~crc);
        stream.Write(word);
    }

    static uint Update(uint crc, byte value)
    {
        crc ^= value;
        for (int i = 0; i < 8; i++) crc = (crc >> 1) ^ ((crc & 1) == 0 ? 0 : 0xedb88320u);
        return crc;
    }

    internal static void Read(byte[] bytes, MagickImageCollection frames, CancellationToken ct)
    {
        var width = U32(bytes.AsSpan(16));
        var height = U32(bytes.AsSpan(20));
        using var shared = new MemoryStream();
        using var png = new MemoryStream();
        byte[]? control = null;
        for (int i = 8; i <= bytes.Length - 12;)
        {
            ct.ThrowIfCancellationRequested();
            var length = checked((int)U32(bytes.AsSpan(i)));
            var type = bytes.AsSpan(i + 4, 4);
            var data = bytes.AsSpan(i + 8, length);
            i = checked(i + length + 12);
            if (type.SequenceEqual("fcTL"u8) || type.SequenceEqual("IEND"u8))
            {
                if (control != null)
                {
                    Chunk(png, "IEND"u8, []);
                    var frame = new MagickImage(png.ToArray(), MagickFormat.Png);
                    frames.Add(frame);
                    frame.Page = new MagickGeometry(checked((int)U32(control.AsSpan(12))),
                        checked((int)U32(control.AsSpan(16))), width, height);
                    frame.AnimationTicksPerSecond = 1000;
                    var denominator = BinaryPrimitives.ReadUInt16BigEndian(control.AsSpan(22));
                    frame.AnimationDelay = (uint)Math.Round(1000.0 * BinaryPrimitives.ReadUInt16BigEndian(control.AsSpan(20)) /
                        (denominator == 0 ? 100 : denominator));
                    frame.GifDisposeMethod = control[24] switch
                    {
                        1 => GifDisposeMethod.Background,
                        2 => GifDisposeMethod.Previous,
                        _ => GifDisposeMethod.None
                    };
                    frame.Compose = control[25] == 0 ? CompositeOperator.Src : CompositeOperator.Over;
                }
                if (type.SequenceEqual("IEND"u8)) break;
                if (length != 26 || (ulong)U32(data[4..]) + U32(data[12..]) > width ||
                    (ulong)U32(data[8..]) + U32(data[16..]) > height) throw new InvalidDataException();
                control = data.ToArray();
                png.SetLength(0);
                png.Write(bytes, 0, 8);
                var header = bytes.AsSpan(16, 13).ToArray();
                data.Slice(4, 8).CopyTo(header);
                Chunk(png, "IHDR"u8, header);
                shared.Position = 0; shared.CopyTo(png);
            }
            else if (control != null && type.SequenceEqual("fdAT"u8)) Chunk(png, "IDAT"u8, data[4..]);
            else if (control != null && type.SequenceEqual("IDAT"u8)) Chunk(png, type, data);
            else if (type.SequenceEqual("PLTE"u8) || type.SequenceEqual("tRNS"u8) ||
                     type.SequenceEqual("iCCP"u8) || type.SequenceEqual("gAMA"u8)) Chunk(shared, type, data);
        }
        if (frames.Count == 0) throw new InvalidDataException();
    }
}
