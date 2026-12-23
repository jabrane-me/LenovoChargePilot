using System.Text.Json;

namespace ChargePilot.Engine;

internal static class AtomicJsonFile
{
    private static readonly int[] DefaultRetryDelaysMs = [25, 50, 100, 200, 400];

    public static async Task<T?> ReadAsync<T>(
        string path,
        JsonSerializerOptions options,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            return default;
        }

        return await ExecuteWithRetryAsync(
            async ct =>
            {
                if (!File.Exists(path))
                {
                    return default;
                }

                await using FileStream stream = new(
                    path,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete,
                    bufferSize: 16 * 1024,
                    options: FileOptions.Asynchronous | FileOptions.SequentialScan);
                return await JsonSerializer.DeserializeAsync<T>(stream, options, ct);
            },
            DefaultRetryDelaysMs,
            cancellationToken);
    }

    public static Task WriteAsync<T>(
        string path,
        T value,
        JsonSerializerOptions options,
        CancellationToken cancellationToken) =>
        WriteAsync(path, value, options, DefaultRetryDelaysMs, cancellationToken);

    internal static async Task WriteAsync<T>(
        string path,
        T value,
        JsonSerializerOptions options,
        IReadOnlyList<int> retryDelaysMs,
        CancellationToken cancellationToken)
    {
        string? directory = Path.GetDirectoryName(path);
        if (string.IsNullOrWhiteSpace(directory))
        {
            throw new ArgumentException("The JSON path must include a directory.", nameof(path));
        }

        Directory.CreateDirectory(directory);
        string temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (FileStream stream = new(
                temporaryPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 16 * 1024,
                options: FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await JsonSerializer.SerializeAsync(stream, value, options, cancellationToken);
                await stream.FlushAsync(cancellationToken);
                stream.Flush(flushToDisk: true);
            }

            await ExecuteWithRetryAsync(
                _ =>
                {
                    File.Move(temporaryPath, path, overwrite: true);
                    return Task.FromResult(true);
                },
                retryDelaysMs,
                cancellationToken);
        }
        finally
        {
            TryDeleteBestEffort(temporaryPath);
        }
    }

    private static async Task<T> ExecuteWithRetryAsync<T>(
        Func<CancellationToken, Task<T>> operation,
        IReadOnlyList<int> retryDelaysMs,
        CancellationToken cancellationToken)
    {
        int attempt = 0;
        while (true)
        {
            try
            {
                return await operation(cancellationToken);
            }
            catch (Exception exception) when (IsTransientFileContention(exception) && attempt < retryDelaysMs.Count)
            {
                int delayMs = retryDelaysMs[attempt++];
                await Task.Delay(delayMs, cancellationToken);
            }
        }
    }

    private static bool IsTransientFileContention(Exception exception) =>
        exception is IOException or UnauthorizedAccessException;

    private static void TryDeleteBestEffort(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Never mask the primary write failure during temporary file cleanup.
        }
    }
}
