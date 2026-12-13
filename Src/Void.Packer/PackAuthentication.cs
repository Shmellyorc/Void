using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Void.Packer;

internal static class PackAuthentication
{
    internal static void WriteNonce(ReadOnlySpan<byte> baseNonce, uint recordNumber, Span<byte> destination)
    {
        baseNonce.CopyTo(destination);
        uint suffix = BinaryPrimitives.ReadUInt32LittleEndian(baseNonce[8..]);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[8..], suffix ^ recordNumber);
    }

    internal static byte[] GetDataBinding(ReadOnlySpan<byte> storedHeader, ushort version)
    {
        if (version != PackConstants.LegacyVersion)
            return SHA256.HashData(storedHeader);

        byte[] binding = new byte[sizeof(uint)];
        BinaryPrimitives.WriteUInt32LittleEndian(binding, Crc32.Compute(storedHeader));
        return binding;
    }

    internal static void WriteChunkData(ReadOnlySpan<byte> binding, int chunkIndex, Span<byte> destination)
    {
        binding.CopyTo(destination);
        BinaryPrimitives.WriteInt32LittleEndian(destination[binding.Length..], chunkIndex);
    }
}
