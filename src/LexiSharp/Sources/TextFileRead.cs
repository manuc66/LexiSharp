using System.Text;

namespace LexiSharp.Sources;

/// <summary>
/// Guards text ingestion against oversized or binary inputs: a file that is too large or looks like
/// binary data is skipped instead of being decoded and indexed as garbage.
/// </summary>
internal static class TextFileRead
{
    internal const long DefaultMaxInputBytes = 64L * 1024 * 1024;
    private const int ProbeBytes = 8192;

    /// <summary>
    /// Reads <paramref name="path"/> as UTF-8 text when it is within <paramref name="maxInputBytes"/>
    /// and does not look binary; otherwise returns <see langword="null"/>.
    /// </summary>
    internal static string? TryReadText(string path, long maxInputBytes)
    {
        var info = new FileInfo(path);

        if (!info.Exists || info.Length > maxInputBytes)
            return null;

        if (info.Length == 0)
            return string.Empty;

        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            int probeLength = (int)Math.Min(info.Length, ProbeBytes);
            byte[] probe = new byte[probeLength];
            int read = stream.Read(probe, 0, probeLength);

            if (LooksBinary(probe.AsSpan(0, read)))
                return null;
        }

        // Decode as UTF-8 (replacement fallback), same as File.ReadAllText. Binary/oversized inputs
        // were filtered above; the size cap bounds the memory cost of any remaining garbage.
        return File.ReadAllText(path);
    }

    /// <summary>
    /// Heuristic: a NUL byte is a strong binary signal (virtually absent from source/text files),
    /// and a high share of C0 control bytes also indicates non-text content.
    /// </summary>
    internal static bool LooksBinary(ReadOnlySpan<byte> sample)
    {
        if (sample.IsEmpty)
            return false;

        int control = 0;

        for (int i = 0; i < sample.Length; i++)
        {
            byte b = sample[i];

            if (b == 0)
                return true;

            // Allow common text control chars: tab, LF, CR, FF, ESC is rare but keep conservative.
            if (b < 0x20 && b != (byte)'\t' && b != (byte)'\n' && b != (byte)'\r' && b != (byte)'\f')
                control++;
        }

        // More than 10% suspicious control bytes in the probe => treat as binary.
        return control * 10 > sample.Length;
    }
}
