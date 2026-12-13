// ============================================================================
//  SolidPackReader.cs
// ============================================================================
//  Reader for accessing files from a SolidPack archive.
//
//  Copyright (c) 2025 Void Engine
//  Licensed under the MIT License.
// ============================================================================

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

using Void.Packer.Utils;

namespace Void.Packer;

/// <summary>
/// Reader for accessing files from a SolidPack archive.
/// </summary>
public sealed class SolidPackReader : IDisposable
{
    private static readonly UTF8Encoding PathEncoding = new(false, true);
    private readonly byte[] _packData;
    private readonly string _packPath;
    private readonly ReaderWriterLockSlim _lifetime = new();
    private readonly Lock _handleLock = new();
    private readonly Lock _chunkLock = new();
    private readonly Lock _solidLock = new();
    private readonly byte[] _key;
    private readonly byte[] _nonce;
    private readonly byte[] _dataBinding;
    private readonly ushort _version;
    private readonly byte _flags;
    private readonly int _dataLength;
    private readonly long _dataOffset;
    private readonly int _chunkSize;
    private readonly Dictionary<string, FileEntry> _files;
    private readonly ChunkEntry[] _chunks;
    private readonly CompressionAlgorithm _compression;
    private readonly int _compressionLevel;
    private SafeFileHandle _packHandle;
    private long _lastAccessTicks;
    private volatile bool _disposed;
    private byte[] _solidData;
    private byte[] _cachedChunk;
    private int _cachedIndex = -1;

    /// <summary>
    /// Initializes a new instance of the <see cref="SolidPackReader"/> class from a file path.
    /// The file is opened lazily on first read and closed after inactivity.
    /// </summary>
    /// <param name="packPath">The path to the pack file.</param>
    /// <param name="key">The optional encryption key. If null, the key is auto-detected from a .key file next to the pack.</param>
    /// <param name="caseSensitive">Whether virtual paths should be case-sensitive. Default is false.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="packPath"/> is null or empty.</exception>
    /// <exception cref="FileNotFoundException">Thrown when the pack file does not exist.</exception>
    /// <exception cref="PackException">Thrown with a specific <see cref="PackError"/> code when the pack cannot be loaded.</exception>
    public SolidPackReader(string packPath, byte[] key = null, bool caseSensitive = false)
        : this(null, Path.GetFullPath(packPath), key, caseSensitive) { }

    /// <summary>
    /// Initializes a new instance of the <see cref="SolidPackReader"/> class from memory.
    /// </summary>
    /// <param name="packData">The raw pack data.</param>
    /// <param name="key">The optional encryption key.</param>
    /// <param name="caseSensitive">Whether virtual paths should be case-sensitive. Default is false.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="packData"/> is null.</exception>
    /// <exception cref="PackException">Thrown with a specific <see cref="PackError"/> code when the pack cannot be loaded.</exception>
    public SolidPackReader(byte[] packData, byte[] key = null, bool caseSensitive = false)
        : this(packData ?? throw new ArgumentNullException(nameof(packData)), null, key, caseSensitive) { }

    private SolidPackReader(byte[] packData, string packPath, byte[] key, bool caseSensitive)
    {
        _packData = packData;
        _packPath = packPath;
        try
        {
            long length = _packData?.LongLength ?? RandomAccess.GetLength(GetHandle());
            if (length < PackConstants.BootstrapHeaderSize)
                throw new PackException(PackError.PackTooSmall, "The archive header is truncated.");

            Span<byte> bootstrap = stackalloc byte[PackConstants.BootstrapHeaderSize];
            ReadArchive(0, bootstrap);
            if (!bootstrap[..PackConstants.MagicSize].SequenceEqual(PackConstants.MagicBytes))
                throw new PackException(PackError.InvalidMagicBytes, "Invalid pack magic bytes.");

            _version = BinaryPrimitives.ReadUInt16LittleEndian(bootstrap[PackConstants.VersionOffset..]);
            if (_version is not (PackConstants.LegacyVersion or PackConstants.CurrentVersion))
                throw new PackException(PackError.UnsupportedVersion, $"Pack version {_version} is unsupported.");

            _flags = bootstrap[PackConstants.FlagOffset];
            byte allowedFlags = PackConstants.FlagHeaderEncrypted | PackConstants.FlagHeaderCompressed |
                                PackConstants.FlagChunked;
            if (_version == PackConstants.CurrentVersion)
                allowedFlags |= PackConstants.FlagCaseSensitive | PackConstants.FlagNonAdaptive;
            if ((_flags & ~allowedFlags) != 0)
                throw new PackException(PackError.HeaderCorrupted, "Invalid archive flags.");

            uint headerLength = BinaryPrimitives.ReadUInt32LittleEndian(bootstrap[PackConstants.HeaderEncryptedSizeOffset..]);
            uint dataLength = BinaryPrimitives.ReadUInt32LittleEndian(bootstrap[PackConstants.DataEncryptedSizeOffset..]);
            FileCount = BinaryPrimitives.ReadUInt16LittleEndian(bootstrap[PackConstants.FileCountOffset..]);
            _nonce = bootstrap.Slice(PackConstants.NonceOffset, PackConstants.NonceSize).ToArray();
            _compression = (CompressionAlgorithm)bootstrap[PackConstants.AlgorithmOffset];
            _chunkSize = BinaryPrimitives.ReadUInt16LittleEndian(bootstrap[PackConstants.ChunkSizeOffset..]) * 1024;
            _dataOffset = PackConstants.BootstrapHeaderSize + (long)headerLength;

            if (FileCount == 0 || headerLength == 0 || headerLength > PackConstants.MaxHeaderSize + AesGcmEncryptor.TagSize)
                throw new PackException(PackError.HeaderCorrupted, "Invalid archive index size or file count.");
            if ((_dataOffset + dataLength != length) || dataLength > int.MaxValue)
                throw new PackException(PackError.DataTruncated, "Archive size does not match its header.");
            if (!Enum.IsDefined(_compression) || (HeaderCompressed && _compression == CompressionAlgorithm.None))
                throw new PackException(PackError.CompressionNotSupported, "Invalid archive compression.");
            if (Chunked && (!Encrypted || _chunkSize == 0))
                throw new PackException(PackError.InvalidChunkSize, "Invalid archive chunk size.");

            _dataLength = (int)dataLength;
            if (Encrypted)
            {
                if (key == null && _packPath != null)
                {
                    string keyPath = Path.ChangeExtension(_packPath, ".key");
                    if (File.Exists(keyPath))
                    {
                        using var keyStream = File.OpenRead(keyPath);
                        if (keyStream.Length != AesGcmEncryptor.KeySize)
                            throw new PackException(PackError.InvalidKey, "The key must contain 32 bytes.");
                        _key = new byte[AesGcmEncryptor.KeySize];
                        keyStream.ReadExactly(_key);
                    }
                }
                else
                {
                    _key = key?.ToArray();
                }

                if (_key == null)
                    throw new PackException(PackError.MissingKey, "The pack is encrypted and requires a key.");
                if (_key.Length != AesGcmEncryptor.KeySize)
                    throw new PackException(PackError.InvalidKey, "The key must contain 32 bytes.");
            }

            byte[] storedHeader = new byte[(int)headerLength];
            ReadArchive(PackConstants.BootstrapHeaderSize, storedHeader);
            byte[] header = storedHeader;
            if (Encrypted)
            {
                Span<byte> legacyAad = stackalloc byte[8];
                PackConstants.MagicBytes.CopyTo(legacyAad);
                BinaryPrimitives.WriteUInt16LittleEndian(legacyAad[4..], _version);
                BinaryPrimitives.WriteUInt16LittleEndian(legacyAad[6..], FileCount);
                try
                {
                    header = AesGcmEncryptor.Decrypt(storedHeader, _key, _nonce,
                        _version == PackConstants.LegacyVersion ? legacyAad : bootstrap);
                }
                catch (CryptographicException)
                {
                    throw new PackException(PackError.InvalidKey, "Invalid key or corrupted header.");
                }
                _dataBinding = PackAuthentication.GetDataBinding(storedHeader, _version);
            }

            if (HeaderCompressed)
                header = DecompressHeader(header);
            (_files, _chunks, _compressionLevel) = ParseHeader(header, caseSensitive || HasFlag(PackConstants.FlagCaseSensitive));
        }
        catch
        {
            _packHandle?.Dispose();
            if (_key != null)
                CryptographicOperations.ZeroMemory(_key);
            throw;
        }
    }

    /// <summary>
    /// Gets the number of files in the pack.
    /// </summary>
    /// <value>The number of files stored in the pack archive.</value>
    public ushort FileCount { get; }

    private bool Encrypted => HasFlag(PackConstants.FlagHeaderEncrypted);
    private bool HeaderCompressed => HasFlag(PackConstants.FlagHeaderCompressed);
    private bool Chunked => HasFlag(PackConstants.FlagChunked);
    private bool HasFlag(byte flag) => (_flags & flag) != 0;

    /// <summary>
    /// Determines whether a file exists at the specified virtual path.
    /// </summary>
    /// <param name="virtualPath">The virtual path to check.</param>
    /// <returns><see langword="true"/> if the file exists in the pack; otherwise, <see langword="false"/>.</returns>
    /// <exception cref="PackException">Thrown with <see cref="PackError.PackIsDisposed"/> when the reader has been disposed.</exception>
    public bool FileExists(string virtualPath)
    {
        ThrowIfDisposed();
        return _files.ContainsKey(PathNormalizer.Normalize(virtualPath));
    }

    /// <summary>
    /// Reads a file from the pack and returns its contents as a byte array.
    /// </summary>
    /// <param name="virtualPath">The virtual path of the file.</param>
    /// <returns>The file contents as a byte array.</returns>
    /// <exception cref="PackException">Thrown with <see cref="PackError.PackIsDisposed"/> when the reader has been disposed.</exception>
    /// <exception cref="PackException">Thrown with <see cref="PackError.FileNotFound"/> when the file does not exist.</exception>
    public byte[] ReadFile(string virtualPath)
    {
        FileEntry entry = GetEntry(virtualPath);
        if (entry.UncompressedSize > Array.MaxLength)
            throw new PackException(PackError.FileReadFailed, "The file is too large to return as an array.");

        using var stream = OpenEntry(entry);
        byte[] data = new byte[(int)entry.UncompressedSize];
        ReadEntryExactly(stream, data);
        ValidateEntry(stream, entry, Crc32.Compute(data));
        return data;
    }

    /// <summary>
    /// Gets information about a file in the pack.
    /// </summary>
    /// <param name="virtualPath">The virtual path of the file.</param>
    /// <returns>A <see cref="FileInfo"/> containing file metadata, or null if the file does not exist.</returns>
    /// <exception cref="PackException">Thrown with <see cref="PackError.PackIsDisposed"/> when the reader has been disposed.</exception>
    public FileInfo GetFileInfo(string virtualPath)
    {
        FileEntry entry = GetEntry(virtualPath);
        return new FileInfo
        {
            VirtualPath = entry.VirtualPath,
            UncompressedSize = entry.UncompressedSize,
            StoredSize = entry.StoredSize,
            IsCompressed = entry.IsCompressed,
            CRC32 = entry.CRC32
        };
    }

    /// <summary>
    /// Lists all virtual paths in the pack.
    /// </summary>
    /// <returns>An enumerable of virtual paths contained in the pack.</returns>
    /// <exception cref="PackException">Thrown with <see cref="PackError.PackIsDisposed"/> when the reader has been disposed.</exception>
    public IEnumerable<string> ListFiles()
    {
        ThrowIfDisposed();
        return _files.Values.Select(entry => entry.VirtualPath);
    }

    /// <summary>
    /// Verifies the integrity of all files in the pack using CRC32 checksums.
    /// </summary>
    /// <returns><see langword="true"/> if all files are valid; otherwise, <see langword="false"/>.</returns>
    /// <exception cref="PackException">Thrown with <see cref="PackError.PackIsDisposed"/> when the reader has been disposed.</exception>
    public bool VerifyIntegrity()
    {
        ThrowIfDisposed();
        try
        {
            VerifyFiles(null, default);
            return true;
        }
        catch (Exception ex) when (ex is PackException or IOException or InvalidDataException)
        {
            return false;
        }
    }

    internal void VerifyFiles(Action<string> verified, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        byte[] buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            foreach (var entry in _files.Values)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    VerifyEntry(entry, buffer);
                }
                catch (PackException ex)
                {
                    throw new PackException(ex.Error, $"'{entry.VirtualPath}': {ex.Message}");
                }
                verified?.Invoke(entry.VirtualPath);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    internal byte[] ReadStoredFile(string virtualPath)
    {
        var entry = GetEntry(virtualPath);
        byte[] data = new byte[(int)entry.StoredSize];
        ReadPayload(entry.OffsetInData, data);
        if (entry.IsCompressed)
        {
            byte[] buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
            try
            {
                using var source = new MemoryStream(data, writable: false);
                using var decoded = AdaptiveCompressor.OpenDecompressor(source, _compression);
                VerifyEntry(decoded, entry, buffer);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
            }
        }
        else if (Crc32.Compute(data) != entry.CRC32)
        {
            throw new PackException(PackError.ChecksumMismatch, $"Checksum mismatch for '{entry.VirtualPath}'.");
        }

        return data;
    }

    private void VerifyEntry(FileEntry entry, Span<byte> buffer)
    {
        using var stream = OpenEntry(entry);
        VerifyEntry(stream, entry, buffer);
    }

    private static void VerifyEntry(Stream stream, FileEntry entry, Span<byte> buffer)
    {
        uint remaining = entry.UncompressedSize;
        uint crc = uint.MaxValue;
        while (remaining > 0)
        {
            Span<byte> bytes = buffer[..(int)Math.Min(remaining, (uint)buffer.Length)];
            ReadEntryExactly(stream, bytes);
            crc = Crc32.Append(crc, bytes);
            remaining -= (uint)bytes.Length;
        }
        ValidateEntry(stream, entry, ~crc);
    }

    /// <summary>
    /// Closes the stream if inactive for the specified timeout.
    /// </summary>
    /// <param name="timeout">The inactivity timeout. When the stream has been idle longer than this, it is closed.</param>
    public void CheckInactive(TimeSpan timeout)
    {
        _lifetime.EnterWriteLock();
        try
        {
            if (!_disposed && DateTime.UtcNow.Ticks - _lastAccessTicks > timeout.Ticks)
                ReleaseBuffers();
        }
        finally
        {
            _lifetime.ExitWriteLock();
        }
    }

    /// <summary>
    /// Disposes the reader and releases all resources including the stream.
    /// </summary>
    public void Dispose()
    {
        _lifetime.EnterWriteLock();
        try
        {
            if (_disposed)
                return;
            _disposed = true;
            ReleaseBuffers();
            if (_key != null)
                CryptographicOperations.ZeroMemory(_key);
        }
        finally
        {
            _lifetime.ExitWriteLock();
        }
    }

    /// <summary>
    /// Attempts to create a pack reader without throwing exceptions.
    /// </summary>
    /// <param name="packPath">The path to the pack file.</param>
    /// <param name="key">The optional encryption key. If null, the key is auto-detected from a .key file next to the pack.</param>
    /// <param name="reader">When this method returns, contains the created reader, or null if creation failed.</param>
    /// <param name="error">When this method returns, contains the specific error code if creation failed, or <see cref="PackError.None"/> on success.</param>
    /// <returns><see langword="true"/> if the reader was created successfully; otherwise, <see langword="false"/>.</returns>
    public static bool TryCreate(string packPath, byte[] key, out SolidPackReader reader, out PackError error)
        => TryCreate(packPath, key, out reader, out error, out _);

#pragma warning disable CS1591
    public static bool TryCreate(string packPath, byte[] key, out SolidPackReader reader, out PackError error,
        out string errorMessage)
#pragma warning restore CS1591
    {
        reader = null;
        error = PackError.None;
        errorMessage = null;
        try
        {
            reader = new SolidPackReader(packPath, key);
            return true;
        }
        catch (PackException ex)
        {
            error = ex.Error;
            errorMessage = ex.Message;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or ArgumentException)
        {
            error = PackError.PackNotFound;
            errorMessage = ex.Message;
        }
        catch (EndOfStreamException ex)
        {
            error = PackError.DataTruncated;
            errorMessage = ex.Message;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            error = PackError.FileReadFailed;
            errorMessage = ex.Message;
        }
        return false;
    }

    internal PackOptions GetOptions() => new()
    {
        Encrypt = Encrypted,
        Compression = _compression,
        AdaptiveCompression = !HasFlag(PackConstants.FlagNonAdaptive),
        CaseSensitive = _files.Comparer == StringComparer.Ordinal,
        CompressionLevel = _compressionLevel,
        ChunkSizeKB = (ushort)(_chunkSize / 1024)
    };

    private void ThrowIfDisposed()
    {
        if (_disposed)
            throw new PackException(PackError.PackIsDisposed, "Pack reader has been disposed.");
    }

    private FileEntry GetEntry(string path)
    {
        ThrowIfDisposed();
        if (!_files.TryGetValue(PathNormalizer.Normalize(path), out var entry))
            throw new PackException(PackError.FileNotFound, $"File '{path}' was not found in the pack.");
        return entry;
    }

    private SafeFileHandle GetHandle()
    {
        lock (_handleLock)
            return _packHandle ??= File.OpenHandle(_packPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                FileOptions.RandomAccess);
    }

    private void ReadArchive(long offset, Span<byte> destination)
    {
        Interlocked.Exchange(ref _lastAccessTicks, DateTime.UtcNow.Ticks);
        if (_packData != null)
        {
            _packData.AsSpan((int)offset, destination.Length).CopyTo(destination);
            return;
        }

        var handle = GetHandle();
        while (!destination.IsEmpty)
        {
            int read = RandomAccess.Read(handle, destination, offset);
            if (read == 0)
                throw new EndOfStreamException("The archive ended before the requested bytes could be read.");
            offset += read;
            destination = destination[read..];
        }
    }

    private byte[] DecompressHeader(byte[] compressed)
    {
        using var input = new MemoryStream(compressed, writable: false);
        using var decoder = AdaptiveCompressor.OpenDecompressor(input, _compression);
        using var output = new MemoryStream();
        Span<byte> buffer = stackalloc byte[8192];
        try
        {
            int read;
            while ((read = decoder.Read(buffer)) > 0)
            {
                if (output.Length + read > PackConstants.MaxHeaderSize)
                    throw new PackException(PackError.HeaderCorrupted, "Archive index exceeds the supported size.");
                output.Write(buffer[..read]);
            }
        }
        catch (InvalidDataException)
        {
            throw new PackException(PackError.HeaderCorrupted, "Header decompression failed.");
        }
        return output.ToArray();
    }

    private (Dictionary<string, FileEntry> Files, ChunkEntry[] Chunks, int CompressionLevel)
        ParseHeader(byte[] header, bool caseSensitive)
    {
        using var stream = new MemoryStream(header, writable: false);
        using var reader = new BinaryReader(stream, PathEncoding);
        if (header.Length < PackConstants.HeaderBlockFixedSize ||
            reader.ReadUInt16() != _version ||
            reader.ReadUInt32() != PackConstants.HeaderBlockFixedSize ||
            reader.ReadUInt16() != FileCount ||
            reader.ReadByte() != (byte)_compression)
            throw new PackException(PackError.HeaderCorrupted, "Archive index does not match its header.");

        int level = reader.ReadByte();
        if (_version == PackConstants.LegacyVersion)
            level = 6;
        else if (level is < 1 or > 9)
            throw new PackException(PackError.HeaderCorrupted, "Invalid archive compression level.");
        stream.Position = PackConstants.HeaderBlockFixedSize;

        var files = new Dictionary<string, FileEntry>(FileCount,
            caseSensitive ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
        long payloadLength = 0;
        for (int i = 0; i < FileCount; i++)
        {
            if (stream.Length - stream.Position < PackConstants.FileEntryFixedSize)
                throw new PackException(PackError.FileTableCorrupted, "File table is truncated.");

            int pathLength = reader.ReadUInt16();
            uint offset = reader.ReadUInt32();
            uint size = reader.ReadUInt32();
            uint storedSize = reader.ReadUInt32();
            byte flags = reader.ReadByte();
            uint checksum = reader.ReadUInt32();
            bool compressed = (flags & PackConstants.FlagFileCompressed) != 0;

            if (pathLength == 0 || pathLength > stream.Length - stream.Position || offset != payloadLength ||
                (flags & ~PackConstants.FlagFileCompressed) != 0 ||
                (compressed ? _compression == CompressionAlgorithm.None || storedSize == 0 : size != storedSize))
                throw new PackException(PackError.FileTableCorrupted, "File table contains an invalid entry.");

            string path;
            try
            {
                path = PathEncoding.GetString(reader.ReadBytes(pathLength));
            }
            catch (DecoderFallbackException)
            {
                throw new PackException(PackError.FileTableCorrupted, "File path is not valid UTF-8.");
            }
            string lookup = PathNormalizer.Normalize(path);
            if (string.IsNullOrEmpty(lookup))
                throw new PackException(PackError.EmptyVirtualPath, "Virtual path cannot be empty.");

            var entry = new FileEntry
            {
                VirtualPath = path,
                OffsetInData = offset,
                UncompressedSize = size,
                StoredSize = storedSize,
                IsCompressed = compressed,
                CRC32 = checksum
            };
            if (!files.TryAdd(lookup, entry))
                throw new PackException(PackError.DuplicatePath, $"Duplicate file path: {path}");

            payloadLength += storedSize;
            if (payloadLength > _dataLength)
                throw new PackException(PackError.DataTruncated, "File data extends beyond the archive.");
        }

        var chunks = ReadChunkTable(reader, payloadLength);
        if (stream.Position != stream.Length)
            throw new PackException(PackError.HeaderCorrupted, "Unexpected data after the archive index.");

        return (files, chunks, level);
    }

    private ChunkEntry[] ReadChunkTable(BinaryReader reader, long payloadLength)
    {
        if (!Chunked)
        {
            int tagSize = Encrypted && (_version != PackConstants.LegacyVersion || payloadLength > 0)
                ? AesGcmEncryptor.TagSize
                : 0;
            if (payloadLength + tagSize != _dataLength)
                throw new PackException(PackError.DataTruncated, "Stored data length does not match the file table.");
            return [];
        }

        var stream = reader.BaseStream;
        int count = payloadLength == 0 ? 0 : (int)((payloadLength - 1) / _chunkSize + 1);
        if (stream.Length - stream.Position < sizeof(uint) || reader.ReadUInt32() != count ||
            stream.Length - stream.Position < (long)count * PackConstants.ChunkEntryFixedSize)
            throw new PackException(PackError.ChunkTableCorrupted, "Invalid archive chunk count.");

        var chunks = new ChunkEntry[count];
        long expectedOffset = 0;
        for (int i = 0; i < count; i++)
        {
            uint offset = reader.ReadUInt32();
            uint size = reader.ReadUInt32();
            long expectedSize = Math.Min(_chunkSize, payloadLength - (long)i * _chunkSize) + AesGcmEncryptor.TagSize;
            if (offset != expectedOffset || size != expectedSize)
                throw new PackException(PackError.ChunkTableCorrupted, "Archive chunk layout is invalid.");
            chunks[i] = new ChunkEntry { Offset = offset, Size = size };
            expectedOffset += size;
        }

        if (expectedOffset != _dataLength)
            throw new PackException(PackError.DataTruncated, "Stored data length does not match the chunk table.");

        return chunks;
    }

    private Stream OpenEntry(FileEntry entry)
    {
        if (Encrypted && !Chunked && entry.StoredSize == 0)
            ReadPayload(entry.OffsetInData, Span<byte>.Empty);

        Stream data = new EntryStream(this, entry.OffsetInData, entry.StoredSize);
        return entry.IsCompressed ? AdaptiveCompressor.OpenDecompressor(data, _compression) : data;
    }

    private static void ReadEntryExactly(Stream stream, Span<byte> destination)
    {
        try
        {
            stream.ReadExactly(destination);
        }
        catch (InvalidDataException)
        {
            throw new PackException(PackError.DecompressionFailed, "File decompression failed.");
        }
        catch (EndOfStreamException)
        {
            throw new PackException(PackError.DataTruncated, "File ended before its declared size.");
        }
    }

    private static void ValidateEntry(Stream stream, FileEntry entry, uint checksum)
    {
        int extra;
        try
        {
            extra = stream.ReadByte();
        }
        catch (InvalidDataException)
        {
            throw new PackException(PackError.DecompressionFailed, "File decompression failed.");
        }
        if (extra != -1)
            throw new PackException(PackError.DecompressionFailed, "File exceeded its declared size.");
        if (checksum != entry.CRC32)
            throw new PackException(PackError.ChecksumMismatch, $"Checksum mismatch for '{entry.VirtualPath}'.");
    }

    private void ReadPayload(long offset, Span<byte> destination)
    {
        _lifetime.EnterReadLock();
        try
        {
            ThrowIfDisposed();
            Interlocked.Exchange(ref _lastAccessTicks, DateTime.UtcNow.Ticks);
            if (Chunked)
            {
                while (!destination.IsEmpty)
                {
                    int index = (int)(offset / _chunkSize);
                    int start = (int)(offset % _chunkSize);
                    int length = ReadChunk(index, start, destination);
                    destination = destination[length..];
                    offset += length;
                }
            }
            else if (Encrypted)
            {
                byte[] solidData;
                lock (_solidLock)
                    solidData = _solidData ??= DecryptSolidData();
                solidData.AsSpan((int)offset, destination.Length).CopyTo(destination);
            }
            else
            {
                ReadArchive(_dataOffset + offset, destination);
            }
        }
        finally
        {
            _lifetime.ExitReadLock();
        }
    }

    private int ReadChunk(int index, int start, Span<byte> destination)
    {
        lock (_chunkLock)
        {
            if (_cachedIndex == index)
                return CopyChunk(_cachedChunk, start, destination);
        }

        byte[] plaintext = DecryptChunk(index);
        lock (_chunkLock)
        {
            if (_cachedChunk != null)
                CryptographicOperations.ZeroMemory(_cachedChunk);
            _cachedChunk = plaintext;
            _cachedIndex = index;
            return CopyChunk(plaintext, start, destination);
        }
    }

    private static int CopyChunk(byte[] chunk, int start, Span<byte> destination)
    {
        int length = Math.Min(destination.Length, chunk.Length - start);
        chunk.AsSpan(start, length).CopyTo(destination);
        return length;
    }

    private byte[] DecryptChunk(int index)
    {
        var chunk = _chunks[index];
        byte[] ciphertext = new byte[(int)chunk.Size];
        ReadArchive(_dataOffset + chunk.Offset, ciphertext);
        Span<byte> nonce = stackalloc byte[PackConstants.NonceSize];
        uint recordNumber = _version == PackConstants.LegacyVersion ? (uint)index : (uint)index + 1;
        PackAuthentication.WriteNonce(_nonce, recordNumber, nonce);
        Span<byte> associatedData = stackalloc byte[_dataBinding.Length + sizeof(int)];
        PackAuthentication.WriteChunkData(_dataBinding, index, associatedData);
        try
        {
            return AesGcmEncryptor.Decrypt(ciphertext, _key, nonce, associatedData);
        }
        catch (CryptographicException)
        {
            throw new PackException(PackError.ChunkCorrupted, $"Chunk {index} failed authentication.");
        }
    }

    private byte[] DecryptSolidData()
    {
        if (_version == PackConstants.LegacyVersion && _dataLength == 0)
            return [];

        byte[] ciphertext = new byte[_dataLength];
        ReadArchive(_dataOffset, ciphertext);
        Span<byte> nonce = stackalloc byte[PackConstants.NonceSize];
        if (_version == PackConstants.LegacyVersion)
        {
            _nonce.CopyTo(nonce);
            nonce[^1] ^= 1;
        }
        else
        {
            PackAuthentication.WriteNonce(_nonce, 1, nonce);
        }

        try
        {
            return AesGcmEncryptor.Decrypt(ciphertext, _key, nonce, _dataBinding);
        }
        catch (CryptographicException)
        {
            throw new PackException(PackError.InvalidKey, "The archive data failed authentication.");
        }
    }

    private void ReleaseBuffers()
    {
        _packHandle?.Dispose();
        _packHandle = null;
        if (_solidData != null)
            CryptographicOperations.ZeroMemory(_solidData);
        _solidData = null;
        if (_cachedChunk != null)
            CryptographicOperations.ZeroMemory(_cachedChunk);
        _cachedChunk = null;
        _cachedIndex = -1;
    }

    private sealed class EntryStream(SolidPackReader reader, long start, long length) : Stream
    {
        private long _position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            int count = (int)Math.Min(buffer.Length, length - _position);
            if (count == 0)
                return 0;
            reader.ReadPayload(start + _position, buffer[..count]);
            _position += count;
            return count;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
