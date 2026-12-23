using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ChargePilot.Core;

namespace ChargePilot.Engine;

public sealed class FileGuardianEventSink : IGuardianEventSink, IAsyncDisposable
{
    public const long DefaultMaximumFileBytes = 5L * 1024 * 1024;
    public const int DefaultRetainedFileCount = 3;

    private static readonly int[] RetryDelaysMs = [20, 40, 80, 160];
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly string path;
    private readonly long maximumFileBytes;
    private readonly int retainedFileCount;
    private readonly SemaphoreSlim gate = new(1, 1);
    private bool disposed;
    private string? lastWriteWarning;

    public FileGuardianEventSink(
        string logDirectory,
        long maximumFileBytes = DefaultMaximumFileBytes,
        int retainedFileCount = DefaultRetainedFileCount)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(logDirectory);
        if (maximumFileBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maximumFileBytes));
        }

        if (retainedFileCount < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(retainedFileCount));
        }

        Directory.CreateDirectory(logDirectory);
        path = Path.Combine(logDirectory, "engine.jsonl");
        this.maximumFileBytes = maximumFileBytes;
        this.retainedFileCount = retainedFileCount;
    }

    public string? LastWriteWarning => Volatile.Read(ref lastWriteWarning);

    public ValueTask OnTransitionAsync(
        GuardianTransition transition,
        CancellationToken cancellationToken = default) =>
        WriteAsync(new { Type = "transition", Data = transition }, cancellationToken);

    public ValueTask OnModeOperationAsync(
        ModeOperationRecord operation,
        CancellationToken cancellationToken = default) =>
        WriteAsync(new { Type = "mode-operation", Data = operation }, cancellationToken);

    public async ValueTask DisposeAsync()
    {
        await gate.WaitAsync();
        try
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
        }
        finally
        {
            gate.Release();
        }
    }

    private async ValueTask WriteAsync(object entry, CancellationToken cancellationToken)
    {
        string line = JsonSerializer.Serialize(entry, JsonOptions) + Environment.NewLine;
        int incomingBytes = Utf8NoBom.GetByteCount(line);
        await gate.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);

            for (int attempt = 0; attempt <= RetryDelaysMs.Length; attempt++)
            {
                try
                {
                    RotateIfNeeded(incomingBytes);
                    await File.AppendAllTextAsync(path, line, Utf8NoBom, cancellationToken);
                    Volatile.Write(ref lastWriteWarning, null);
                    return;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    if (attempt < RetryDelaysMs.Length)
                    {
                        await Task.Delay(RetryDelaysMs[attempt], cancellationToken);
                        continue;
                    }

                    // Isolate event-log I/O contention so a locked log file never
                    // crashes GuardianEngine or aborts a Conservation restore.
                    Volatile.Write(
                        ref lastWriteWarning,
                        $"Could not append Guardian event log after {attempt + 1} attempts: {exception.Message}");
                    return;
                }
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private void RotateIfNeeded(int incomingBytes)
    {
        if (!File.Exists(path))
        {
            return;
        }

        long currentBytes = new FileInfo(path).Length;
        if (currentBytes + incomingBytes <= maximumFileBytes)
        {
            return;
        }

        for (int index = retainedFileCount; index >= 1; index--)
        {
            string destination = $"{path}.{index}";
            string source = index == 1 ? path : $"{path}.{index - 1}";
            if (File.Exists(source))
            {
                File.Move(source, destination, overwrite: true);
            }
        }
    }
}
