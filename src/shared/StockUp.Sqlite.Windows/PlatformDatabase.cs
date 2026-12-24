using System.Runtime.InteropServices;

namespace StockUp.Persistence;

public sealed class PlatformDatabase : IDisposable
{
    private const string Library = "winsqlite3.dll";
    private const int Row = 100;
    private const int Done = 101;
    private IntPtr _db;

    public PlatformDatabase(string path)
    {
        try
        {
            Check(sqlite3_open(path, out _db));
            Check(sqlite3_busy_timeout(_db, 3000));
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void Execute(string sql, params string[] args) => Query(sql, args);

    public List<string[]> Query(string sql, params string[] args)
    {
        var rows = new List<string[]>();
        var status = sqlite3_prepare_v2(_db, sql, -1, out var statement, IntPtr.Zero);
        try
        {
            Check(status);
            for (var index = 0; index < args.Length; index++)
                Check(sqlite3_bind_text(statement, index + 1, args[index], -1, new IntPtr(-1)));

            int step;
            while ((step = sqlite3_step(statement)) == Row)
            {
                var row = new string[sqlite3_column_count(statement)];
                for (var index = 0; index < row.Length; index++)
                    row[index] = Marshal.PtrToStringUTF8(sqlite3_column_text(statement, index)) ?? "";
                rows.Add(row);
            }
            if (step != Done)
                throw Error(step);
            return rows;
        }
        finally
        {
            if (statement != IntPtr.Zero)
                sqlite3_finalize(statement);
        }
    }

    public T Transaction<T>(Func<T> action)
    {
        Execute("BEGIN IMMEDIATE");
        try
        {
            var result = action();
            Execute("COMMIT");
            return result;
        }
        catch
        {
            Execute("ROLLBACK");
            throw;
        }
    }

    private void Check(int code)
    {
        if (code != 0)
            throw Error(code);
    }

    private InvalidOperationException Error(int code) => new(
        $"SQLite {code}: {(_db == IntPtr.Zero ? "" : Marshal.PtrToStringUTF8(sqlite3_errmsg(_db)))}");

    public void Dispose()
    {
        if (_db != IntPtr.Zero)
        {
            sqlite3_close(_db);
            _db = IntPtr.Zero;
        }
    }

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_open([MarshalAs(UnmanagedType.LPUTF8Str)] string filename, out IntPtr db);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_busy_timeout(IntPtr db, int milliseconds);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_prepare_v2(IntPtr db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql,
        int bytes, out IntPtr statement, IntPtr tail);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_bind_text(IntPtr statement, int column,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string value, int bytes, IntPtr destructor);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_step(IntPtr statement);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_column_count(IntPtr statement);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr sqlite3_column_text(IntPtr statement, int column);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_finalize(IntPtr statement);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr sqlite3_errmsg(IntPtr db);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_close(IntPtr db);
}
