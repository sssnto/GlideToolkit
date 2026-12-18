using System.Buffers.Binary;
using Jellyfin.Plugin.GlideToolkit.Core;

static class VideoMatrixChecks
{
    internal static void Run(byte[] original, Action<bool,string> check)
    {
        VideoMatrix.Patch Inspect(byte[] bytes, int turns = 1) => VideoMatrix.Inspect(new MemoryStream(bytes, false), turns);
        void Reject(byte[] bytes, string code, string name, string? detail = null)
        {
            try { Inspect(bytes); throw new Exception(name); }
            catch (RotationException e) { check(e.Code == code && (detail is null || e.FailureCode == detail), name); }
        }

        var standard = Inspect(original);
        var offset = checked((int)standard.Offset);
        var missing = original.ToArray();
        Array.Clear(missing, offset + 36, 8);
        foreach (var turns in new[] { 0, 1, 2, 3 })
        {
            var patch = Inspect(missing, turns);
            check(patch.Offset == offset && patch.Replacement.SequenceEqual(Inspect(original, turns).Replacement),
                "avc_missing_display_size_matches_standard_" + turns);
        }
        var padded = missing.Concat(new byte[4]).ToArray();
        var before = padded.ToArray();
        var rotation = Inspect(padded);
        using (var stream = new MemoryStream(padded)) VideoMatrix.Apply(stream, rotation);
        check(padded.AsSpan(offset, 36).SequenceEqual(standard.Replacement) &&
              padded.AsSpan(0, offset).SequenceEqual(before.AsSpan(0, offset)) &&
              padded.AsSpan(offset + 36).SequenceEqual(before.AsSpan(offset + 36)), "matrix_only_edit_with_eof_padding");

        var conflict = missing.ToArray();
        BinaryPrimitives.WriteUInt32BigEndian(conflict.AsSpan(offset + 36), 11u << 16);
        Reject(conflict, "unsupported_matrix", "matrix_conflicting_width");
        var invalid = missing.ToArray();
        Array.Clear(invalid, offset, 36);
        Reject(invalid, "unsupported_matrix", "matrix_missing_size_does_not_override_invalid_transform");
        var count = missing.ToArray();
        var stsd = count.AsSpan().IndexOf("stsd"u8);
        if (stsd < 0) throw new Exception("fixture_missing_stsd");
        BinaryPrimitives.WriteUInt32BigEndian(count.AsSpan(stsd + 8), 2);
        Reject(count, "unsupported_matrix", "matrix_ambiguous_sample_description");
        var unknown = missing.ToArray();
        "unkn"u8.CopyTo(unknown.AsSpan(stsd + 16));
        Reject(unknown, "unsupported_matrix", "matrix_unsupported_sample_description");
        // The authored fixture has ordinary 32-bit box lengths. Insert a tail at
        // the end of one container and account for it in each enclosing length.
        var parents = new List<int>();
        foreach (var level in new[] { "moov", "trak", "mdia" })
        {
            var start = original.AsSpan().IndexOf(System.Text.Encoding.ASCII.GetBytes(level)) - 4;
            parents.Add(start);
            var end = start + BinaryPrimitives.ReadInt32BigEndian(original.AsSpan(start));
            byte[] WithTail(byte[] tail)
            {
                byte[] result = [.. original.AsSpan(0, end), .. tail, .. original.AsSpan(end)];
                foreach (var index in parents)
                    BinaryPrimitives.WriteInt32BigEndian(result.AsSpan(index), BinaryPrimitives.ReadInt32BigEndian(original.AsSpan(index)) + tail.Length);
                return result;
            }
            foreach (var paddingLength in new[] { 1, 4, 7 })
            {
                var candidate = WithTail(new byte[paddingLength]);
                var expected = candidate.ToArray();
                standard.Replacement.CopyTo(expected, offset);
                using var stream = new MemoryStream(candidate);
                VideoMatrix.Apply(stream, VideoMatrix.Inspect(stream, 1));
                check(candidate.SequenceEqual(expected), $"matrix_only_{level}_padding_{paddingLength}");
            }
            Reject(WithTail([0, 1, 0, 0]), "invalid_container", $"matrix_nonzero_{level}", level + ".tail");
            Reject(WithTail([0, 0, 0, 9, 102, 114, 101, 101]), "invalid_container", $"matrix_overrun_{level}", level + ".bounds");
        }
        // A short file trailer is opaque. The same bytes inside moov/trak/mdia
        // are still rejected above. Include the previous root.tail reproducer.
        for (var n = 1; n <= 7; n++)
        {
            byte[] trailer = n == 4 ? [0, 0, 1, 0] : Enumerable.Repeat((byte)0xfe, n).ToArray();
            byte[] candidate = [.. original, .. trailer];
            var expected = candidate.ToArray();
            standard.Replacement.CopyTo(expected, offset);
            using var stream = new MemoryStream(candidate);
            var patch = VideoMatrix.Inspect(stream, 1);
            VideoMatrix.Apply(stream, patch);
            check(patch.FileSize == candidate.Length && candidate.SequenceEqual(expected) &&
                VideoMatrix.Inspect(stream, 0).Original.SequenceEqual(standard.Replacement), $"matrix_opaque_file_tail_{n}");
        }
        var mdat = original.AsSpan().IndexOf("mdat"u8) - 4;
        var movieOnly = original[..mdat];
        Reject([.. movieOnly, 1], "invalid_container", "matrix_tail_without_media", "root.tail");
        Reject([.. movieOnly, 0, 0, 0, 8, .. "mdat"u8, 1], "invalid_container", "matrix_tail_empty_media", "root.tail");
        Reject([.. original.AsSpan(mdat), 1], "invalid_container", "matrix_tail_without_movie", "root.tail");
        Reject([.. original, 0, 0, 0, 8, .. "moof"u8, 1], "invalid_container", "matrix_unfinished_fragment_tail", "root.tail");
        Reject([.. original, 0, 0, 0, 9, .. "free"u8], "invalid_container", "matrix_eight_bytes_are_a_header", "root.bounds");
        Reject([.. original, 0, 0, 0, 1, .. "free"u8, 1], "invalid_container", "matrix_truncated_extended_header", "root.extended");
        Reject([.. original, .. original, 1], "invalid_container", "matrix_duplicate_movie_with_tail", "root.duplicate_moov");
        Reject(original[..^1], "invalid_container", "matrix_truncated_box_is_not_padding", "root.bounds");
        Reject([0, 0, 0, 8, 102, 114, 101, 101], "invalid_container", "matrix_no_movie_box", "root.no_moov");
        Reject([.. original, .. original], "invalid_container", "matrix_duplicate_movie_box", "root.duplicate_moov");
        var badVersion = original.ToArray();
        badVersion[offset - 40] = 2;
        Reject(badVersion, "invalid_container", "matrix_track_version", "tkhd.version");
    }
}
