using Android.Database;
using Android.Database.Sqlite;

namespace StockUp.Persistence;

internal sealed class PlatformDatabase(string path) : IDisposable
{
    private static readonly IDatabaseErrorHandler CorruptionHandler = new PreserveCorruptDatabase();
    private readonly SQLiteDatabase _db = SQLiteDatabase.OpenOrCreateDatabase(path, null, CorruptionHandler)
        ?? throw new InvalidOperationException("No se pudo abrir SQLite.");

    internal void Execute(string sql, params string[] args)
    {
        if (args.Length == 0)
        {
            _db.ExecSQL(sql);
            return;
        }

        using var statement = _db.CompileStatement(sql)
            ?? throw new InvalidOperationException("Error al preparar la escritura local.");
        for (var index = 0; index < args.Length; index++)
            statement.BindString(index + 1, args[index]);
        statement.Execute();
    }

    internal List<string[]> Query(string sql, params string[] args)
    {
        using var cursor = _db.RawQuery(sql, args) ?? throw new InvalidOperationException("Error al consultar SQLite.");
        var rows = new List<string[]>();
        while (cursor.MoveToNext())
        {
            var row = new string[cursor.ColumnCount];
            for (var index = 0; index < row.Length; index++)
                row[index] = cursor.GetString(index) ?? "";
            rows.Add(row);
        }
        return rows;
    }

    internal T Transaction<T>(Func<T> action)
    {
        _db.BeginTransaction();
        try
        {
            var result = action();
            _db.SetTransactionSuccessful();
            return result;
        }
        finally
        {
            _db.EndTransaction();
        }
    }

    public void Dispose()
    {
        _db.Close();
        _db.Dispose();
    }

    private sealed class PreserveCorruptDatabase : Java.Lang.Object, IDatabaseErrorHandler
    {
        public void OnCorruption(SQLiteDatabase? dbObj)
        {
            // Keep the database and its sidecar files. SQLite still reports the failed operation.
        }
    }
}
