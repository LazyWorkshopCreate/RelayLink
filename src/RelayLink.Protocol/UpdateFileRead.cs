namespace RelayLink.Protocol;

public sealed class UpdateFileReadBusyException() : IOException("Update file reader capacity is exhausted.");

public sealed class UpdateFileRead(FileStream stream, Action release) : IDisposable
{
    private Action? close = release;
    public FileStream Stream { get; } = stream;

    public void Dispose()
    {
        var action = Interlocked.Exchange(ref close, null);
        if (action is null) return;
        try { Stream.Dispose(); }
        finally { action(); }
    }
}
