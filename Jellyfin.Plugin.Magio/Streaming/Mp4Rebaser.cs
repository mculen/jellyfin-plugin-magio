using System.Buffers.Binary;

namespace Jellyfin.Plugin.Magio.Streaming;

/// <summary>
/// Shifts the timestamps inside fragmented MP4. Magio counts time from 1970, which overflows FFmpeg's
/// arithmetic when seeking and wraps MPEG-TS clocks in the middle of a programme.
/// </summary>
internal static class Mp4Rebaser
{
    private const int MaxHeaderBox = 4 * 1024 * 1024;

    /// <summary>Copies a media segment, subtracting <paramref name="origin"/> seconds from its timestamps. Its size stays the same.</summary>
    public static async Task CopyAsync(Stream source, Stream target, decimal origin, long timescale, CancellationToken cancellationToken)
    {
        var header = new byte[16];
        while (true)
        {
            var read = await source.ReadAtLeastAsync(header.AsMemory(0, 8), 8, false, cancellationToken).ConfigureAwait(false);
            if (read < 8)
            {
                await target.WriteAsync(header.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                return;
            }

            long size = BinaryPrimitives.ReadUInt32BigEndian(header);
            var headerSize = 8;
            if (size == 1)
            {
                await source.ReadExactlyAsync(header.AsMemory(8, 8), cancellationToken).ConfigureAwait(false);
                size = BinaryPrimitives.ReadInt64BigEndian(header.AsSpan(8));
                headerSize = 16;
            }

            var isHeaderBox = Is(header.AsSpan(4), "moof"u8) || Is(header.AsSpan(4), "sidx"u8);
            if (isHeaderBox && headerSize == 8 && size is >= 8 and <= MaxHeaderBox)
            {
                var box = new byte[size];
                header.AsSpan(0, 8).CopyTo(box);
                await source.ReadExactlyAsync(box.AsMemory(8), cancellationToken).ConfigureAwait(false);
                Shift(box, origin, timescale);
                await target.WriteAsync(box, cancellationToken).ConfigureAwait(false);
                continue;
            }

            await target.WriteAsync(header.AsMemory(0, headerSize), cancellationToken).ConfigureAwait(false);
            if (size < headerSize)
            {
                // Size 0 means "up to the end"; anything else here is not MP4 and is passed on untouched.
                await source.CopyToAsync(target, cancellationToken).ConfigureAwait(false);
                return;
            }

            await CopyBytesAsync(source, target, size - headerSize, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Reads the media timescale from an initialization segment, or returns 0.</summary>
    public static long ReadTimescale(ReadOnlySpan<byte> box)
    {
        while (TryReadBox(box, out var type, out var body, out var rest))
        {
            if (Is(type, "moov"u8) || Is(type, "trak"u8) || Is(type, "mdia"u8))
            {
                if (ReadTimescale(body) is > 0 and var nested)
                {
                    return nested;
                }
            }
            else if (Is(type, "mdhd"u8))
            {
                // Version and flags, then two dates of 4 or 8 bytes each.
                var at = body.Length > 0 && body[0] == 1 ? 20 : 12;
                return body.Length >= at + 4 ? BinaryPrimitives.ReadUInt32BigEndian(body[at..]) : 0;
            }

            box = rest;
        }

        return 0;
    }

    private static void Shift(Span<byte> boxes, decimal origin, long timescale)
    {
        while (TryReadBox(boxes, out var type, out _, out var rest))
        {
            var body = boxes[8..^rest.Length];
            if (Is(type, "moof"u8) || Is(type, "traf"u8))
            {
                Shift(body, origin, timescale);
            }
            else if (Is(type, "tfdt"u8))
            {
                Subtract(body, 4, DashManifest.ToTicks(origin, timescale));
            }
            else if (Is(type, "sidx"u8) && body.Length >= 12)
            {
                // The reference id comes first, then the box's own timescale.
                Subtract(body, 12, DashManifest.ToTicks(origin, BinaryPrimitives.ReadUInt32BigEndian(body[8..])));
            }

            boxes = boxes[^rest.Length..];
        }
    }

    /// <summary>Lowers a time field that is 8 bytes wide in version 1 of a box and 4 bytes in version 0.</summary>
    private static void Subtract(Span<byte> body, int at, long ticks)
    {
        if (body[0] == 1 && body.Length >= at + 8)
        {
            var value = BinaryPrimitives.ReadInt64BigEndian(body[at..]);
            BinaryPrimitives.WriteInt64BigEndian(body[at..], Math.Max(0, value - ticks));
        }
        else if (body[0] == 0 && body.Length >= at + 4)
        {
            long value = BinaryPrimitives.ReadUInt32BigEndian(body[at..]);
            BinaryPrimitives.WriteUInt32BigEndian(body[at..], (uint)Math.Max(0, value - ticks));
        }
    }

    private static bool TryReadBox(ReadOnlySpan<byte> data, out ReadOnlySpan<byte> type, out ReadOnlySpan<byte> body, out ReadOnlySpan<byte> rest)
    {
        type = body = rest = default;
        if (data.Length < 8)
        {
            return false;
        }

        var size = BinaryPrimitives.ReadUInt32BigEndian(data);
        if (size < 8 || size > data.Length)
        {
            return false;
        }

        type = data.Slice(4, 4);
        body = data[8..(int)size];
        rest = data[(int)size..];
        return true;
    }

    private static bool Is(ReadOnlySpan<byte> type, ReadOnlySpan<byte> name) => type[..4].SequenceEqual(name);

    private static async Task CopyBytesAsync(Stream source, Stream target, long count, CancellationToken cancellationToken)
    {
        var buffer = new byte[64 * 1024];
        while (count > 0)
        {
            var read = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, count)), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                throw new EndOfStreamException("The segment ended early.");
            }

            await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            count -= read;
        }
    }
}
