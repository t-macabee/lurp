using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace Lurp.Storage;

internal sealed class SqliteInterruptScope : IDisposable
{
    private readonly CancellationTokenRegistration _registration;
    private bool _disposed;

    internal SqliteInterruptScope(SqliteConnection connection, CancellationToken cancellationToken)
    {
        if (!cancellationToken.CanBeCanceled)
            return;

        var handle = connection.Handle;
        _registration = cancellationToken.Register(() => raw.sqlite3_interrupt(handle));
    }

    private const int SqliteInterruptErrorCode = 9;

    internal static bool IsTokenInterrupt(SqliteException exception, CancellationToken cancellationToken) =>
        cancellationToken.IsCancellationRequested
        && exception.SqliteErrorCode == SqliteInterruptErrorCode;

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _registration.Dispose();
    }
}
