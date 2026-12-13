namespace Void.Packer.CLI.Services;

internal sealed class OutputFiles : IDisposable
{
    private readonly CancellationToken _token;
    private readonly List<(string Path, byte[] Original)> _changes = [];
    private bool _committed;

    internal OutputFiles(CancellationToken token) => _token = token;

    internal static bool Exists(string path)
    {
        FileAttributes attributes;
        try
        {
            attributes = File.GetAttributes(path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }

        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new IOException($"'{path}' is a directory or a link and cannot be used as an output file.");
            
        return true;
    }

    internal Stream Open(string path, bool replace)
    {
        _token.ThrowIfCancellationRequested();
        if (replace && !Exists(path))
            throw new IOException($"'{path}' disappeared after the overwrite was approved.");

        var stream = new FileStream(path, replace ? FileMode.Open : FileMode.CreateNew,
            replace ? FileAccess.ReadWrite : FileAccess.Write, FileShare.None);
        try
        {
            byte[] original = replace ? ReadOriginal(stream) : null;
            _changes.Add((path, original));
            if (replace)
            {
                stream.Position = 0;
                stream.SetLength(0);
            }
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    internal void Write(string path, byte[] data, bool replace)
    {
        using var output = Open(path, replace);
        for (int offset = 0; offset < data.Length;)
        {
            _token.ThrowIfCancellationRequested();
            int length = Math.Min(256 * 1024, data.Length - offset);
            output.Write(data.AsSpan(offset, length));
            offset += length;
        }
    }

    internal void Remove(string path)
    {
        if (!Exists(path))
            throw new IOException($"'{path}' disappeared after the overwrite was approved.");
        byte[] original;
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            original = ReadOriginal(stream);
        try
        {
            _token.ThrowIfCancellationRequested();
            File.Delete(path);
            _changes.Add((path, original));
        }
        catch
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(original);
            throw;
        }
    }

    internal void Commit()
    {
        _token.ThrowIfCancellationRequested();
        _committed = true;
    }

    private byte[] ReadOriginal(FileStream stream)
    {
        var data = new byte[checked((int)stream.Length)];
        for (int offset = 0; offset < data.Length;)
        {
            _token.ThrowIfCancellationRequested();
            int length = Math.Min(256 * 1024, data.Length - offset);
            stream.ReadExactly(data.AsSpan(offset, length));
            offset += length;
        }
        return data;
    }

    public void Dispose()
    {
        for (int index = _changes.Count - 1; index >= 0; index--)
        {
            var (path, original) = _changes[index];
            try
            {
                if (!_committed)
                {
                    bool exists = Exists(path);
                    if (original != null)
                    {
                        using var output = new FileStream(path, exists ? FileMode.Truncate : FileMode.CreateNew,
                            FileAccess.Write, FileShare.None);
                        output.Write(original);
                    }
                    else if (exists)
                    {
                        File.Delete(path);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"Could not restore '{Terminal.Plain(path)}': {Terminal.Plain(ex.Message)}");
            }
            finally
            {
                if (original != null && Path.GetExtension(path).Equals(".key", StringComparison.OrdinalIgnoreCase))
                    System.Security.Cryptography.CryptographicOperations.ZeroMemory(original);
            }
        }
        _changes.Clear();
    }
}
