using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace Lurp.Tests;

internal sealed class StatementTrace : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly List<string> _statements = [];
    private readonly strdelegate_trace _callback;

    public StatementTrace(SqliteConnection connection)
    {
        _connection = connection;
        _callback = (_, statement) => _statements.Add(statement);
    }

    public List<string> Statements => _statements;

    public void Start() => raw.sqlite3_trace(_connection.Handle, _callback, new object());

    public void Clear() => _statements.Clear();

    public void Dispose() => raw.sqlite3_trace(_connection.Handle, (strdelegate_trace)null!, new object());
}
