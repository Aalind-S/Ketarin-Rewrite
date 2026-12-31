using System.IO.Compression;
using System.Runtime.InteropServices;

internal sealed partial class JobVariables
{
    // Keep exact UTF-16 code units, including unpaired surrogates. Independent blocks
    // keep scratch space fixed even when a browser returns a very large page.
    internal sealed class CachedPage
    {
        private const int BlockChars = 32 * 1024;
        private readonly int length;
        private readonly string? original;
        private readonly byte[][]? blocks;
        private readonly WeakReference<string>? live;

        internal CachedPage(string text)
        {
            length = text.Length;
            if (length < BlockChars)
            {
                original = text;
                return;
            }

            var scratch = new byte[BlockChars * sizeof(char)];
            var compressed = new byte[1 + (length - 1) / BlockChars][];
            var remaining = text.AsSpan();
            for (int i = 0; i < compressed.Length; i++)
            {
                var block = remaining[..Math.Min(remaining.Length, BlockChars)];
                var bytes = MemoryMarshal.AsBytes(block);
                if (!BrotliEncoder.TryCompress(bytes, scratch, out var written, quality: 1, window: 16)
                    || (written >= bytes.Length && block.Length == BlockChars))
                {
                    original = text;
                    return;
                }
                compressed[i] = scratch.AsSpan(0, written).ToArray();
                remaining = remaining[block.Length..];
            }
            blocks = compressed;
            live = new WeakReference<string>(text);
        }

        internal long PayloadBytes => blocks?.Sum(block => (long)block.Length) ?? (long)length * sizeof(char);

        internal string Read()
        {
            // Whole-page extractions may still own the string. Share it while it is alive.
            if (original is not null) return original;
            if (live!.TryGetTarget(out var text)) return text;
            text = Decode();
            live.SetTarget(text);
            return text;
        }

        internal string Decode() => original ?? string.Create(length, blocks!, static (remaining, data) =>
        {
            foreach (var block in data)
            {
                var chars = remaining[..Math.Min(remaining.Length, BlockChars)];
                var bytes = MemoryMarshal.AsBytes(chars);
                if (!BrotliDecoder.TryDecompress(block, bytes, out var written) || written != bytes.Length)
                    throw new InvalidDataException("Invalid in-memory page cache block.");
                remaining = remaining[chars.Length..];
            }
        });
    }
}
