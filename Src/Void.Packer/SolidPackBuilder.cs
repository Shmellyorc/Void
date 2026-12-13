// ============================================================================
//  SolidPackBuilder.cs
// ============================================================================
//  Builder for creating SolidPack archives with configurable compression
//  and encryption.
//
//  Copyright (c) 2025 Void Engine
//  Licensed under the MIT License.
// ============================================================================

using System.Buffers;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;

namespace Void.Packer;

/// <summary>
/// Represents a file entry in the SolidPack archive.
/// </summary>
public class FileEntry
{
    /// <summary>
    /// Gets or sets the virtual path of the file.
    /// </summary>
    public string VirtualPath { get; set; }

    /// <summary>
    /// Gets or sets the offset of the file data in the data block.
    /// </summary>
    public uint OffsetInData { get; set; }

    /// <summary>
    /// Gets or sets the uncompressed size of the file in bytes.
    /// </summary>
    public uint UncompressedSize { get; set; }

    /// <summary>
    /// Gets or sets the stored (compressed) size of the file in bytes.
    /// </summary>
    public uint StoredSize { get; set; }

    /// <summary>
    /// Gets or sets whether the file is compressed.
    /// </summary>
    public bool IsCompressed { get; set; }

    /// <summary>
    /// Gets or sets the CRC32 checksum of the file.
    /// </summary>
    public uint CRC32 { get; set; }
}

/// <summary>
/// Builder for creating SolidPack archives with configurable compression and encryption.
/// </summary>
/// <remarks>
/// <para>
/// The <see cref="SolidPackBuilder"/> class provides a fluent API for building
/// SolidPack archives. It handles file processing, compression, encryption,
/// and header generation.
/// </para>
/// <para>
/// <b>Features:</b>
/// <list type="bullet">
///   <item><description>Add files individually or in batches</description></item>
///   <item><description>Automatic compression with adaptive detection</description></item>
///   <item><description>AES-GCM encryption with separate header and data nonces</description></item>
///   <item><description>CRC32 integrity checking for each file</description></item>
///   <item><description>Path normalization and duplicate detection</description></item>
/// </list>
/// </para>
/// <para>
/// <b>Usage Example:</b>
/// <code>
/// // Create a builder with options
/// var builder = new SolidPackBuilder(new PackOptions
/// {
///     Compression = CompressionAlgorithm.Deflate,
///     Encrypt = true,
///     CompressionLevel = 6
/// });
/// 
/// // Add files
/// builder.AddFile(new PackFile
/// {
///     VirtualPath = "textures/player.png",
///     Data = File.ReadAllBytes("player.png")
/// });
/// 
/// // Build the pack
/// var container = builder.Build();
/// 
/// // Write to disk
/// File.WriteAllBytes("assets.pack", container.Data);
/// </code>
/// </para>
/// <para>
/// <b>Thread Safety:</b>
/// This class is not thread-safe.
/// </para>
/// </remarks>
public sealed class SolidPackBuilder
{
    private readonly PackOptions _options;
    private const long BuildBufferBudget = 64 * 1024 * 1024;
    private readonly List<FileSource> _files = [];
    private readonly HashSet<string> _paths;

    /// <summary>
    /// Initializes a new instance of the <see cref="SolidPackBuilder"/> class.
    /// </summary>
    /// <param name="options">The packing options. If null, default options are used.</param>
    public SolidPackBuilder(PackOptions options = null)
    {
        options ??= new PackOptions();
        if (options.MaxFilesPerPack == 0)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxFilesPerPack must be positive.");
        if (options.CompressionLevel is < 1 or > 9)
            throw new ArgumentOutOfRangeException(nameof(options), "CompressionLevel must be between 1 and 9.");
        if (!Enum.IsDefined(options.Compression))
            throw new PackException(PackError.CompressionNotSupported, "Unknown compression algorithm.");

        _options = new PackOptions
        {
            MaxFilesPerPack = options.MaxFilesPerPack,
            Encrypt = options.Encrypt,
            Compression = options.Compression,
            AdaptiveCompression = options.AdaptiveCompression,
            CaseSensitive = options.CaseSensitive,
            CompressionLevel = options.CompressionLevel,
            ChunkSizeKB = options.ChunkSizeKB
        };
        _paths = new HashSet<string>(_options.CaseSensitive ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Adds a single file to the pack.
    /// </summary>
    /// <param name="file">The file to add.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="file"/> is null.</exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="file"/> has an empty virtual path.</exception>
    /// <exception cref="InvalidOperationException">Thrown when a file with the same virtual path already exists.</exception>
    public void AddFile(PackFile file)
    {
        if (file?.Data == null)
            throw new PackException(PackError.FileReadFailed, "File and data are required.");

        byte[] data = file.Data;
        AddSource(file.VirtualPath, data.Length, () => Prepare(data));
    }

#pragma warning disable CS1591
    public void AddFile(string virtualPath, string filePath)
#pragma warning restore CS1591
    {
        string fullPath = Path.GetFullPath(filePath);
        long length = new System.IO.FileInfo(fullPath).Length;
        if (length > Array.MaxLength)
            throw new PackException(PackError.FileReadFailed, $"Asset '{virtualPath}' exceeds the supported size.");

        AddSource(virtualPath, length, () =>
        {
            using var stream = File.OpenRead(fullPath);
            if (stream.Length != length)
                throw new PackException(PackError.FileReadFailed, $"Asset '{virtualPath}' changed during the build.");

            byte[] data = new byte[(int)length];
            stream.ReadExactly(data);
            if (stream.ReadByte() != -1)
                throw new PackException(PackError.FileReadFailed, $"Asset '{virtualPath}' changed during the build.");
            return Prepare(data);
        });
    }

    internal void AddExistingFile(string path, SolidPackReader reader)
    {
        var info = reader.GetFileInfo(path);
        AddSource(path, info.StoredSize, () =>
            new StoredPayload(reader.ReadStoredFile(path), info.UncompressedSize, info.CRC32, info.IsCompressed));
    }

    private void AddSource(string path, long length, Func<StoredPayload> prepare)
    {
        path = PathNormalizer.Normalize(path);
        if (string.IsNullOrEmpty(path))
            throw new PackException(PackError.EmptyVirtualPath, "Virtual path cannot be empty.");
        if (Encoding.UTF8.GetByteCount(path) > ushort.MaxValue)
            throw new ArgumentException("Virtual path is too long.", nameof(path));
        if (!_paths.Add(path))
            throw new PackException(PackError.DuplicatePath, $"Duplicate file path: {path}");

        _files.Add(new FileSource(path, length, prepare));
    }

    /// <summary>
    /// Adds multiple files to the pack.
    /// </summary>
    /// <param name="files">The files to add.</param>
    public void AddFiles(IEnumerable<PackFile> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        foreach (var file in files)
            AddFile(file);
    }

    /// <summary>
    /// Builds the SolidPack archive.
    /// </summary>
    /// <returns>A <see cref="PackContainer"/> containing the pack data and metadata.</returns>
    /// <exception cref="InvalidOperationException">Thrown when no files have been added or the file count exceeds the maximum.</exception>
    public PackContainer Build() => Build(null, default);

    internal PackContainer Build(Action<string, bool> prepared, CancellationToken cancellationToken)
    {
        var plan = PrepareArchive(true, prepared, cancellationToken);
        byte[] pack = new byte[plan.PackLength];
        using var output = new MemoryStream(pack, 0, pack.Length, writable: true, publiclyVisible: true);
        WriteArchive(output, plan, plan.Payloads, cancellationToken);
        return new PackContainer
        {
            Data = pack,
            Key = plan.Key,
            FileCount = (ushort)plan.Entries.Count,
            VirtualPaths = plan.Entries.Select(entry => entry.VirtualPath).ToList(),
            OriginalSize = plan.OriginalSize,
            PackedSize = pack.Length
        };
    }

#pragma warning disable CS1591
    public byte[] BuildToFile(string outputPath)
#pragma warning restore CS1591
        => BuildToFile(outputPath, null, null, default);

    internal byte[] BuildToFile(string outputPath, Action<string, bool> prepared, Action<string, bool> written,
        CancellationToken cancellationToken)
    {
        string finalPath = Path.GetFullPath(outputPath);
        bool created = false;
        try
        {
            return BuildToStream(() =>
            {
                var output = new FileStream(finalPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                created = true;
                return output;
            }, prepared, written, cancellationToken);
        }
        catch
        {
            if (created)
            {
                try
                {
                    File.Delete(finalPath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            throw;
        }
    }

    internal byte[] BuildToStream(Func<Stream> openOutput, Action<string, bool> prepared, Action<string, bool> written,
        CancellationToken cancellationToken)
    {
        if (_options.Encrypt && _options.ChunkSizeKB == 0)
            throw new ArgumentException("Building directly to a file requires chunked encryption or an unencrypted archive.");

        var plan = PrepareArchive(false, prepared, cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var output = openOutput();
            WriteArchive(output, plan, ReadPlannedPayloads(plan, written, cancellationToken), cancellationToken);
            return plan.Key;
        }
        catch
        {
            if (plan.Key != null)
                CryptographicOperations.ZeroMemory(plan.Key);
            throw;
        }
    }

    private StoredPayload Prepare(byte[] source)
    {
        byte[] stored = source;
        bool compressed = false;
        if (_options.AdaptiveCompression && _options.Compression != CompressionAlgorithm.None)
            (stored, compressed) = AdaptiveCompressor.Compress(source, _options.Compression, _options.CompressionLevel);
        return new StoredPayload(stored, (uint)source.Length, Crc32.Compute(source), compressed);
    }

    private IEnumerable<StoredPayload> PrepareFiles(Action<string, bool> progress, CancellationToken cancellationToken)
    {
        int workers = Math.Clamp(Environment.ProcessorCount, 1, 8);
        for (int start = 0; start < _files.Count;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int count = 1;
            long bytes = _files[start].Length;
            while (count < workers && start + count < _files.Count)
            {
                long next = _files[start + count].Length;
                if (bytes + next > BuildBufferBudget / 4)
                    break;
                bytes += next;
                count++;
            }

            progress?.Invoke(_files[start].Path, false);
            if (count == 1)
            {
                yield return _files[start].Prepare();
            }
            else
            {
                var batch = new StoredPayload[count];
                try
                {
                    Parallel.For(0, count, new ParallelOptions { CancellationToken = cancellationToken },
                        index => batch[index] = _files[start + index].Prepare());
                }
                catch (AggregateException ex) when (ex.InnerExceptions.Count == 1)
                {
                    ExceptionDispatchInfo.Throw(ex.InnerException);
                }
                for (int i = 0; i < batch.Length; i++)
                {
                    var item = batch[i];
                    batch[i] = default;
                    yield return item;
                }
            }
            start += count;
        }
    }

    private ArchivePlan PrepareArchive(bool keepPayloads, Action<string, bool> prepared,
        CancellationToken cancellationToken)
    {
        if (_files.Count == 0)
            throw new PackException(PackError.NoFilesToPack, "No files to pack.");
        if (_files.Count > _options.MaxFilesPerPack)
            throw new PackException(PackError.TooManyFiles, $"File count exceeds {_options.MaxFilesPerPack}.");

        var entries = new List<FileEntry>(_files.Count);
        var payloads = keepPayloads ? new List<byte[]>(_files.Count) : null;
        var fingerprints = keepPayloads ? null : new List<byte[]>(_files.Count);
        long originalSize = 0;
        int dataLength = 0;

        foreach (var payload in PrepareFiles(prepared, cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            entries.Add(new FileEntry
            {
                VirtualPath = _files[entries.Count].Path,
                OffsetInData = (uint)dataLength,
                StoredSize = (uint)payload.Data.Length,
                UncompressedSize = payload.OriginalSize,
                IsCompressed = payload.IsCompressed,
                CRC32 = payload.Checksum
            });
            payloads?.Add(payload.Data);
            if (fingerprints != null)
                fingerprints.Add(SHA256.HashData(payload.Data));
            prepared?.Invoke(entries[^1].VirtualPath, true);
            dataLength = checked(dataLength + payload.Data.Length);
            originalSize += payload.OriginalSize;
        }

        int chunkSize = _options.ChunkSizeKB * 1024;
        bool chunked = _options.Encrypt && chunkSize > 0;
        int chunkCount = chunked && dataLength > 0 ? (dataLength - 1) / chunkSize + 1 : 0;
        int tagCount = _options.Encrypt ? (chunked ? chunkCount : 1) : 0;
        int storedDataLength = checked(dataLength + tagCount * AesGcmEncryptor.TagSize);
        byte[] header = BuildHeader(entries, dataLength, chunkSize, chunked, chunkCount);
        bool headerCompressed = false;
        if (_options.Compression != CompressionAlgorithm.None)
            (header, headerCompressed) = AdaptiveCompressor.Compress(header, _options.Compression, _options.CompressionLevel);

        byte[] key = _options.Encrypt ? AesGcmEncryptor.GenerateKey() : null;
        byte[] nonce = _options.Encrypt ? AesGcmEncryptor.GenerateNonce() : new byte[PackConstants.NonceSize];
        int storedHeaderLength = checked(header.Length + (_options.Encrypt ? AesGcmEncryptor.TagSize : 0));
        byte[] bootstrap = BuildBootstrap(storedHeaderLength, storedDataLength, nonce, headerCompressed, chunked);
        int packLength = checked(bootstrap.Length + storedHeaderLength + storedDataLength);
        return new ArchivePlan(entries, payloads, fingerprints, originalSize, dataLength, packLength,
            chunkSize, chunked, key, nonce, bootstrap, header);
    }

    private IEnumerable<byte[]> ReadPlannedPayloads(ArchivePlan plan, Action<string, bool> written,
        CancellationToken cancellationToken)
    {
        int index = 0;
        foreach (var payload in PrepareFiles(written, cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            FileEntry entry = plan.Entries[index];
            if (payload.OriginalSize != entry.UncompressedSize || payload.Checksum != entry.CRC32 ||
                payload.IsCompressed != entry.IsCompressed || payload.Data.Length != entry.StoredSize ||
                !SHA256.HashData(payload.Data).AsSpan().SequenceEqual(plan.Fingerprints[index]))
                throw new PackException(PackError.FileReadFailed, $"Asset '{entry.VirtualPath}' changed during the build.");
            index++;
            yield return payload.Data;
            written?.Invoke(entry.VirtualPath, true);
        }
    }

    private static void WriteArchive(Stream output, ArchivePlan plan, IEnumerable<byte[]> payloads,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        output.Write(plan.Bootstrap);
        if (plan.Key == null)
        {
            output.Write(plan.Header);
            foreach (byte[] payload in payloads)
            {
                cancellationToken.ThrowIfCancellationRequested();
                output.Write(payload);
            }
            return;
        }

        using var aes = new AesGcm(plan.Key, AesGcmEncryptor.TagSize);
        byte[] header = new byte[plan.Header.Length + AesGcmEncryptor.TagSize];
        AesGcmEncryptor.Encrypt(aes, plan.Header, plan.Nonce, plan.Bootstrap, header);
        output.Write(header);
        byte[] binding = PackAuthentication.GetDataBinding(header, PackConstants.CurrentVersion);
        if (plan.Chunked)
            WriteChunks(output, aes, plan, binding, payloads, cancellationToken);
        else
            WriteSolidPayload(output, aes, plan, binding, payloads, cancellationToken);
    }

    private static void WriteChunks(Stream output, AesGcm aes, ArchivePlan plan, byte[] binding,
        IEnumerable<byte[]> payloads, CancellationToken cancellationToken)
    {
        int size = Math.Min(plan.ChunkSize, plan.DataLength);
        byte[] pending = ArrayPool<byte>.Shared.Rent(size);
        byte[] encrypted = output is MemoryStream ? null : ArrayPool<byte>.Shared.Rent(size + AesGcmEncryptor.TagSize);
        int used = 0;
        int index = 0;
        try
        {
            foreach (byte[] payload in payloads)
            {
                ReadOnlySpan<byte> remaining = payload;
                while (!remaining.IsEmpty)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (used == 0 && remaining.Length >= size)
                    {
                        WriteChunk(output, aes, plan.Nonce, binding, index++, remaining[..size], encrypted);
                        remaining = remaining[size..];
                        continue;
                    }

                    int take = Math.Min(size - used, remaining.Length);
                    remaining[..take].CopyTo(pending.AsSpan(used));
                    used += take;
                    remaining = remaining[take..];
                    if (used == size)
                    {
                        WriteChunk(output, aes, plan.Nonce, binding, index++, pending.AsSpan(0, used), encrypted);
                        used = 0;
                    }
                }
            }
            if (used > 0)
                WriteChunk(output, aes, plan.Nonce, binding, index, pending.AsSpan(0, used), encrypted);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(pending, clearArray: true);
            if (encrypted != null)
                ArrayPool<byte>.Shared.Return(encrypted);
        }
    }

    private static void WriteChunk(Stream output, AesGcm aes, byte[] baseNonce, byte[] binding, int index,
        ReadOnlySpan<byte> data, byte[] encrypted)
    {
        Span<byte> nonce = stackalloc byte[PackConstants.NonceSize];
        Span<byte> associatedData = stackalloc byte[binding.Length + sizeof(int)];
        PackAuthentication.WriteNonce(baseNonce, (uint)index + 1, nonce);
        PackAuthentication.WriteChunkData(binding, index, associatedData);
        int length = data.Length + AesGcmEncryptor.TagSize;
        if (output is MemoryStream memory && memory.TryGetBuffer(out var buffer))
        {
            AesGcmEncryptor.Encrypt(aes, data, nonce, associatedData, buffer.AsSpan((int)output.Position, length));
            output.Position += length;
        }
        else
        {
            Span<byte> destination = encrypted.AsSpan(0, length);
            AesGcmEncryptor.Encrypt(aes, data, nonce, associatedData, destination);
            output.Write(destination);
        }
    }

    private static void WriteSolidPayload(Stream output, AesGcm aes, ArchivePlan plan, byte[] binding,
        IEnumerable<byte[]> payloads, CancellationToken cancellationToken)
    {
        Span<byte> nonce = stackalloc byte[PackConstants.NonceSize];
        PackAuthentication.WriteNonce(plan.Nonce, 1, nonce);
        byte[] source = new byte[plan.DataLength];
        int offset = 0;
        foreach (byte[] payload in payloads)
        {
            cancellationToken.ThrowIfCancellationRequested();
            payload.CopyTo(source, offset);
            offset += payload.Length;
        }
        var buffer = (MemoryStream)output;
        ArraySegment<byte> segment;
        if (!buffer.TryGetBuffer(out segment))
            throw new InvalidOperationException("The archive output buffer is unavailable.");
        try
        {
            int length = source.Length + AesGcmEncryptor.TagSize;
            AesGcmEncryptor.Encrypt(aes, source, nonce, binding, segment.AsSpan((int)output.Position, length));
            output.Position += length;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(source);
        }
    }

    private sealed record FileSource(string Path, long Length, Func<StoredPayload> Prepare);

    private readonly record struct StoredPayload(byte[] Data, uint OriginalSize, uint Checksum, bool IsCompressed);

    private sealed record ArchivePlan(List<FileEntry> Entries, List<byte[]> Payloads, List<byte[]> Fingerprints,
        long OriginalSize, int DataLength, int PackLength, int ChunkSize, bool Chunked, byte[] Key, byte[] Nonce,
        byte[] Bootstrap, byte[] Header);

    private byte[] BuildHeader(List<FileEntry> entries, int dataLength, int chunkSize, bool chunked, int chunkCount)
    {
        long headerSize = PackConstants.HeaderBlockFixedSize + (chunked ? 4L + 8L * chunkCount : 0);
        foreach (var entry in entries)
            headerSize += PackConstants.FileEntryFixedSize + Encoding.UTF8.GetByteCount(entry.VirtualPath);
        if (headerSize > PackConstants.MaxHeaderSize)
            throw new PackException(PackError.HeaderCorrupted, "The archive index exceeds the supported size.");

        using var stream = new MemoryStream((int)headerSize);
        using var writer = new BinaryWriter(stream);
        writer.Write(PackConstants.CurrentVersion);
        writer.Write((uint)PackConstants.HeaderBlockFixedSize);
        writer.Write((ushort)entries.Count);
        writer.Write((byte)_options.Compression);
        writer.Write((byte)_options.CompressionLevel);
        writer.Write((ushort)0);

        foreach (var entry in entries)
        {
            byte[] path = Encoding.UTF8.GetBytes(entry.VirtualPath);
            writer.Write((ushort)path.Length);
            writer.Write(entry.OffsetInData);
            writer.Write(entry.UncompressedSize);
            writer.Write(entry.StoredSize);
            writer.Write(entry.IsCompressed ? PackConstants.FlagFileCompressed : (byte)0);
            writer.Write(entry.CRC32);
            writer.Write(path);
        }

        if (chunked)
        {
            writer.Write((uint)chunkCount);
            int offset = 0;
            for (int index = 0; index < chunkCount; index++)
            {
                int size = Math.Min(chunkSize, dataLength - index * chunkSize) + AesGcmEncryptor.TagSize;
                writer.Write((uint)offset);
                writer.Write((uint)size);
                offset += size;
            }
        }

        return stream.ToArray();
    }

    private byte[] BuildBootstrap(int headerLength, int dataLength, byte[] nonce, bool headerCompressed, bool chunked)
    {
        using var stream = new MemoryStream(PackConstants.BootstrapHeaderSize);
        using var writer = new BinaryWriter(stream);

        byte flags = 0;
        if (_options.Encrypt) flags |= PackConstants.FlagHeaderEncrypted;
        if (headerCompressed) flags |= PackConstants.FlagHeaderCompressed;
        if (chunked) flags |= PackConstants.FlagChunked;
        if (_options.CaseSensitive) flags |= PackConstants.FlagCaseSensitive;
        if (!_options.AdaptiveCompression) flags |= PackConstants.FlagNonAdaptive;

        writer.Write(PackConstants.MagicBytes);
        writer.Write(PackConstants.CurrentVersion);
        writer.Write(flags);
        writer.Write((uint)headerLength);
        writer.Write((uint)dataLength);
        writer.Write((ushort)_files.Count);
        writer.Write(nonce);
        writer.Write((byte)_options.Compression);
        writer.Write(_options.ChunkSizeKB);
        return stream.ToArray();
    }

}
