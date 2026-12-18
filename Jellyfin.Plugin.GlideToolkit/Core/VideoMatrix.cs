using System.Buffers.Binary;

namespace Jellyfin.Plugin.GlideToolkit.Core;

/// Bounded ISO BMFF matrix edit. Only 36 bytes change.
public static class VideoMatrix
{
    public sealed record Patch(long FileSize, long Offset, byte[] Original, byte[] Replacement);
    private sealed record Box(string Type, long Payload, long End);
    // Only report parser stages from the code below. Never include raw box types or media paths.
    private static RotationException Invalid(string reason) => new("invalid_container", reason);
    public static Patch Inspect(Stream file, int turns)
    {
        if (turns is < 0 or > 3) throw new RotationException("invalid_angle");
        var movies = Boxes(file, 0, file.Length, "root").Where(b => b.Type == "moov").ToArray();
        if (movies.Length != 1) throw Invalid(movies.Length == 0 ? "root.no_moov" : "root.duplicate_moov");
        var children = Boxes(file, movies[0].Payload, movies[0].End, "moov");
        if (children.Any(b => b.Type == "cmov")) throw new RotationException("unsupported_format");
        var videoHeaders = new List<(Box Header, Box Media)>();
        foreach (var track in children.Where(b => b.Type == "trak"))
        {
            var parts = Boxes(file, track.Payload, track.End, "trak");
            var media = parts.Where(b => b.Type == "mdia").ToArray();
            if (media.Length != 1) throw Invalid("trak.mdia");
            var handlers = Boxes(file, media[0].Payload, media[0].End, "mdia").Where(b => b.Type == "hdlr").ToArray();
            if (handlers.Length != 1 || handlers[0].End - handlers[0].Payload < 12) throw Invalid("mdia.hdlr");
            if (System.Text.Encoding.ASCII.GetString(Read(file, handlers[0].Payload + 8, 4)) != "vide") continue;
            var headers = parts.Where(b => b.Type == "tkhd").ToArray();
            if (headers.Length != 1) throw Invalid("trak.tkhd");
            videoHeaders.Add((headers[0], media[0]));
        }
        if (videoHeaders.Count == 0) throw Invalid("moov.no_video");
        if (videoHeaders.Count > 1) throw new RotationException("multiple_video_tracks");
        var (header, videoMedia) = videoHeaders[0];
        if (header.End == header.Payload) throw Invalid("tkhd.short");
        var version = Read(file, header.Payload, 1)[0];
        if (version > 1) throw Invalid("tkhd.version");
        var prefix = version == 1 ? 52 : 40;
        if (header.End - header.Payload < prefix + 44) throw Invalid("tkhd.short");
        var offset = header.Payload + prefix;
        var data = Read(file, offset, 44);
        var matrix = Enumerable.Range(0, 9).Select(i => (long)BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(i * 4, 4))).ToArray();
        var w = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(36, 4));
        var h = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(40, 4));
        if (matrix[2] != 0 || matrix[5] != 0 || matrix[8] != 1 << 30) throw new RotationException("unsupported_matrix");
        if (w == 0 || h == 0)
        {
            var size = AvcDimensions(file, videoMedia);
            if ((w != 0 && w != size.Width) || (h != 0 && h != size.Height)) throw new RotationException("unsupported_matrix");
            (w, h) = size;
        }
        long a = matrix[0], b = matrix[1], c = matrix[3], d = matrix[4], tx = matrix[6], ty = matrix[7];
        if (new[] { a, b, c, d }.Any(v => Math.Abs(v) > 8 * 65536) || a * d - b * c == 0) throw new RotationException("unsupported_matrix");
        for (var i = 0; i < turns; i++) (a, b, c, d, tx, ty) = (-b, a, -d, c, -ty, tx);
        var corners = new (long X, long Y)[] { (0, 0), (w, 0), (0, h), (w, h) };
        tx -= corners.Min(p => (a * p.X + c * p.Y) / 65536 + tx);
        ty -= corners.Min(p => (b * p.X + d * p.Y) / 65536 + ty);
        var values = new[] { a, b, 0, c, d, 0, tx, ty, 1L << 30 };
        if (values.Any(v => v < int.MinValue || v > int.MaxValue)) throw new RotationException("unsupported_matrix");
        var output = new byte[36];
        for (var i = 0; i < 9; i++) BinaryPrimitives.WriteInt32BigEndian(output.AsSpan(i * 4, 4), (int)values[i]);
        return new(file.Length, offset, data[..36], output);
    }
    public static void Apply(Stream file, Patch patch)
    {
        if (file.Length != patch.FileSize || !Read(file, patch.Offset, 36).SequenceEqual(patch.Original)) throw new RotationException("file_changed");
        file.Position = patch.Offset; file.Write(patch.Replacement); file.Flush();
    }
    // Some AVC files leave the tkhd display size unset. Only use a single,
    // unambiguous visual sample entry on the same video track. Its dimensions
    // are used for translation only, never written back into the sample table.
    private static (uint Width, uint Height) AvcDimensions(Stream file, Box media)
    {
        var parent = media;
        foreach (var type in new[] { "minf", "stbl", "stsd" })
        {
            var matches = Boxes(file, parent.Payload, parent.End, parent.Type).Where(b => b.Type == type).ToArray();
            if (matches.Length != 1) throw new RotationException("unsupported_matrix");
            parent = matches[0];
        }
        if (parent.End - parent.Payload < 8 || BinaryPrimitives.ReadUInt64BigEndian(Read(file, parent.Payload, 8)) != 1)
            throw new RotationException("unsupported_matrix"); // version/flags 0, entry count 1
        var entries = Boxes(file, parent.Payload + 8, parent.End, "stsd");
        if (entries.Count != 1 || entries[0].Type is not ("avc1" or "avc3") || entries[0].End - entries[0].Payload < 78)
            throw new RotationException("unsupported_matrix");
        var entry = entries[0];
        var extensions = Boxes(file, entry.Payload + 78, entry.End, "avc");
        if (extensions.Count(b => b.Type == "avcC") != 1 || extensions.Any(b => b.Type == "clap"))
            throw new RotationException("unsupported_matrix");
        foreach (var aspect in extensions.Where(b => b.Type == "pasp"))
        {
            if (aspect.End - aspect.Payload != 8) throw new RotationException("unsupported_matrix");
            var spacing = Read(file, aspect.Payload, 8);
            var horizontal = BinaryPrimitives.ReadUInt32BigEndian(spacing);
            if (horizontal == 0 || horizontal != BinaryPrimitives.ReadUInt32BigEndian(spacing.AsSpan(4)))
                throw new RotationException("unsupported_matrix");
        }
        var size = Read(file, entry.Payload + 24, 4);
        var width = BinaryPrimitives.ReadUInt16BigEndian(size);
        var height = BinaryPrimitives.ReadUInt16BigEndian(size.AsSpan(2));
        if (width == 0 || height == 0) throw new RotationException("unsupported_matrix");
        return ((uint)width << 16, (uint)height << 16);
    }

    private static bool CanPreserveTrailer(List<Box> roots)
    {
        // A trailing fragment header without its media must not qualify on the
        // strength of an earlier mdat. Inspect still validates moov and its tracks.
        var lastMedia = roots.FindLast(b => b.Type is "moof" or "mdat");
        return lastMedia is { Type: "mdat" } && lastMedia.End > lastMedia.Payload
            && roots.Any(b => b.Type == "moov");
    }

    private static List<Box> Boxes(Stream file, long from, long end, string scope)
    {
        var result = new List<Box>(); var offset = from;
        while (offset < end)
        {
            if (end - offset < 8)
            {
                // Fewer than eight bytes cannot form a box header. Preserve an
                // opaque trailer only at EOF. Nested padding must still be zero.
                var tail = Read(file, offset, (int)(end - offset));
                if (result.Count > 0 && tail.All(b => b == 0)) break;
                if (scope == "root" && CanPreserveTrailer(result)) break;
                throw Invalid(scope + ".tail");
            }
            if (result.Count >= 100000) throw Invalid(scope + ".limit");
            var bytes = Read(file, offset, 8);
            long size = BinaryPrimitives.ReadUInt32BigEndian(bytes); long header = 8;
            if (size == 1)
            {
                if (end - offset < 16) throw Invalid(scope + ".extended");
                var large = BinaryPrimitives.ReadUInt64BigEndian(Read(file, offset + 8, 8));
                if (large > long.MaxValue) throw Invalid(scope + ".size");
                size = (long)large; header = 16;
            }
            else if (size == 0) size = end - offset;
            if (size < header) throw Invalid(scope + ".size");
            if (size > end - offset) throw Invalid(scope + ".bounds");
            result.Add(new(System.Text.Encoding.ASCII.GetString(bytes, 4, 4), offset + header, offset + size)); offset += size;
        }
        return result;
    }
    private static byte[] Read(Stream file, long offset, int count)
    {
        file.Position = offset; var bytes = new byte[count];
        try { file.ReadExactly(bytes); } catch (EndOfStreamException) { throw Invalid("io.short_read"); }
        return bytes;
    }
}
