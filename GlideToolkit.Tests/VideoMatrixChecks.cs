using System.Buffers.Binary;
using Jellyfin.Plugin.GlideToolkit.Core;

static class VideoMatrixChecks
{
    internal static void Run(byte[] original, Action<bool,string> check)
    {
        VideoMatrix.Patch Inspect(byte[] bytes, int turns = 1) => VideoMatrix.Inspect(new MemoryStream(bytes, false), turns);
        void Reject(byte[] bytes, string code, string name)
        {
            try { Inspect(bytes); throw new Exception(name); }
            catch (RotationException e) { check(e.Code == code, name); }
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
        Reject([.. original, 0, 0, 1, 0], "invalid_container", "matrix_nonzero_tail_is_not_padding");
        Reject(original[..^1], "invalid_container", "matrix_truncated_box_is_not_padding");
    }
}
