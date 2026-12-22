using Microsoft.Data.Sqlite;

namespace Lurp.Storage;

internal static class IndexDatabaseErrors
{
    private const int Corrupt = 11;
    private const int NotADatabase = 26;

    public static bool IsUnreadable(Exception exception) =>
        exception is SqliteException { SqliteErrorCode: Corrupt or NotADatabase };

    public static string Reason(SqliteException exception) => exception.SqliteErrorCode switch
    {
        Corrupt => "database disk image is malformed",
        NotADatabase => "file is not a database",
        _ => throw new ArgumentOutOfRangeException(nameof(exception), exception.SqliteErrorCode, "Not an unreadable-database error.")
    };

    public static string Describe(Exception exception, string dbPath) =>
        exception is SqliteException sqlite && IsUnreadable(sqlite)
            ? SchemaVersionMessages.Unreadable(dbPath, Reason(sqlite))
            : exception.Message;
}
