// ============================================================================
//  AdaptiveCompressor.cs
// ============================================================================
//  Provides adaptive compression and decompression for data streams using
//  Deflate or Brotli algorithms. Automatically skips compression for small
//  data or when compression would not reduce size.
//
//  Copyright (c) 2025 Void Engine
//  Licensed under the MIT License.
// ============================================================================

namespace Void.Packer.Encryption;

/// <summary>
/// Specifies the compression algorithm to use for packing.
/// </summary>
public enum CompressionAlgorithm : byte
{
    /// <summary>No compression - data is stored as-is.</summary>
    None,

    /// <summary>Deflate compression (zlib compatible).</summary>
    Deflate,

    /// <summary>Brotli compression (higher compression ratio than Deflate).</summary>
    Brotli
}

internal static class AdaptiveCompressor
{
    public static (byte[] Data, bool Compressed) Compress(byte[] data, CompressionAlgorithm algorithm, int level = 6)
    {
        if (data.Length == 0)
            return (Array.Empty<byte>(), false);

        if (data.Length < 128)
            return (data, false);

        byte[] compressed = CompressInternal(data, algorithm, level);

        if (compressed.Length < data.Length)
            return (compressed, true);

        return (data, false);
    }

    private static byte[] CompressInternal(ReadOnlySpan<byte> data, CompressionAlgorithm algorithm, int level)
    {
        var compressionLevel = level switch
        {
            1 => CompressionLevel.Fastest,
            2 => CompressionLevel.Fastest,
            3 => CompressionLevel.Fastest,
            <= 5 => CompressionLevel.Optimal,
            9 => CompressionLevel.SmallestSize,
            _ => CompressionLevel.Optimal
        };

        if (algorithm == CompressionAlgorithm.Deflate)
        {
            using var outputStream = new MemoryStream();
            using (var deflateStream = new DeflateStream(outputStream, compressionLevel))
            {
                deflateStream.Write(data);
            }
            return outputStream.ToArray();
        }
        else if (algorithm == CompressionAlgorithm.Brotli)
        {
            using var outputStream = new MemoryStream();
            using (var brotliStream = new BrotliStream(outputStream, compressionLevel))
            {
                brotliStream.Write(data);
            }
            return outputStream.ToArray();
        }

        throw new NotSupportedException($"Compression algorithm {algorithm} not supported.");
    }

    internal static Stream OpenDecompressor(Stream input, CompressionAlgorithm algorithm)
        => algorithm switch
        {
            CompressionAlgorithm.Deflate => new DeflateStream(input, CompressionMode.Decompress),
            CompressionAlgorithm.Brotli => new BrotliStream(input, CompressionMode.Decompress),
            _ => throw new NotSupportedException($"Compression algorithm {algorithm} not supported.")
        };
}
