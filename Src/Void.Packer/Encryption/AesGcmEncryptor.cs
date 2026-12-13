using System.Security.Cryptography;

namespace Void.Packer.Encryption;

internal static class AesGcmEncryptor
{
    internal const int KeySize = 32;
    internal const int TagSize = 16;

    public static byte[] GenerateKey() => RandomNumberGenerator.GetBytes(KeySize);

    public static byte[] GenerateNonce() => RandomNumberGenerator.GetBytes(PackConstants.NonceSize);

    internal static void Encrypt(AesGcm aes, ReadOnlySpan<byte> data, ReadOnlySpan<byte> nonce,
        ReadOnlySpan<byte> associatedData, Span<byte> destination)
    {
        aes.Encrypt(nonce, data, destination[..data.Length], destination[data.Length..], associatedData);
    }

    public static byte[] Decrypt(ReadOnlySpan<byte> encryptedData, ReadOnlySpan<byte> key, ReadOnlySpan<byte> nonce,
        ReadOnlySpan<byte> associatedData)
    {
        if (encryptedData.Length < TagSize)
            throw new CryptographicException("The authentication tag is missing.");

        int length = encryptedData.Length - TagSize;
        byte[] plaintext = new byte[length];
        using var aes = new AesGcm(key, TagSize);
        aes.Decrypt(nonce, encryptedData[..length], encryptedData[length..], plaintext, associatedData);
        return plaintext;
    }
}
