using System.Runtime.InteropServices;
using System.Text;

namespace Cuepoint.Music.Imports;

/// <summary>
/// A SQLite database, read through the SQLite the computer has already: Windows' own winsqlite3, the Mac's
/// libsqlite3, and Linux's, which nearly every distribution has. Enough to read other DJ software's libraries with
/// (and for tests, to write one), without a library of its own to ship for each kind of computer.
/// </summary>
sealed unsafe class SqliteDatabase : IDisposable
{
    const int OK = 0;
    const int ROW = 100;
    const int DONE = 101;
    const int OPEN_READONLY = 0x1;
    const int OPEN_READWRITE = 0x2;
    const int OPEN_CREATE = 0x4;
    const int OPEN_URI = 0x40;

    /// <summary>
    /// SQLite's functions, from the computer's own library; null if it hasn't one.
    /// </summary>
    sealed class Api
    {
        public delegate* unmanaged<byte*, nint*, int, byte*, int> Open;
        public delegate* unmanaged<nint, int> Close;
        public delegate* unmanaged<nint, byte*> ErrorMessage;
        public delegate* unmanaged<nint, byte*, int, nint*, byte**, int> Prepare;
        public delegate* unmanaged<nint, int> Step;
        public delegate* unmanaged<nint, int> Finalize;
        public delegate* unmanaged<nint, int> ColumnCount;
        public delegate* unmanaged<nint, int, byte*> ColumnName;
        public delegate* unmanaged<nint, int, int> ColumnType;
        public delegate* unmanaged<nint, int, long> ColumnInt64;
        public delegate* unmanaged<nint, int, double> ColumnDouble;
        public delegate* unmanaged<nint, int, byte*> ColumnText;
        public delegate* unmanaged<nint, int, void*> ColumnBlob;
        public delegate* unmanaged<nint, int, int> ColumnBytes;
    }

    static readonly Lazy<Api?> Functions = new(Load);

    static IEnumerable<string> LibraryNames =>
        OperatingSystem.IsWindows() ? ["winsqlite3", "sqlite3"]
        : OperatingSystem.IsMacOS() ? ["/usr/lib/libsqlite3.dylib", "libsqlite3.dylib"]
        : ["libsqlite3.so.0", "libsqlite3.so"];

    static Api? Load()
    {
        foreach (var name in LibraryNames)
        {
            if (!NativeLibrary.TryLoad(name, out var library))
                continue;
            nint Get(string function) => NativeLibrary.GetExport(library, function);
            try
            {
                return new Api
                {
                    Open = (delegate* unmanaged<byte*, nint*, int, byte*, int>)Get("sqlite3_open_v2"),
                    Close = (delegate* unmanaged<nint, int>)Get("sqlite3_close_v2"),
                    ErrorMessage = (delegate* unmanaged<nint, byte*>)Get("sqlite3_errmsg"),
                    Prepare = (delegate* unmanaged<nint, byte*, int, nint*, byte**, int>)Get("sqlite3_prepare_v2"),
                    Step = (delegate* unmanaged<nint, int>)Get("sqlite3_step"),
                    Finalize = (delegate* unmanaged<nint, int>)Get("sqlite3_finalize"),
                    ColumnCount = (delegate* unmanaged<nint, int>)Get("sqlite3_column_count"),
                    ColumnName = (delegate* unmanaged<nint, int, byte*>)Get("sqlite3_column_name"),
                    ColumnType = (delegate* unmanaged<nint, int, int>)Get("sqlite3_column_type"),
                    ColumnInt64 = (delegate* unmanaged<nint, int, long>)Get("sqlite3_column_int64"),
                    ColumnDouble = (delegate* unmanaged<nint, int, double>)Get("sqlite3_column_double"),
                    ColumnText = (delegate* unmanaged<nint, int, byte*>)Get("sqlite3_column_text"),
                    ColumnBlob = (delegate* unmanaged<nint, int, void*>)Get("sqlite3_column_blob"),
                    ColumnBytes = (delegate* unmanaged<nint, int, int>)Get("sqlite3_column_bytes"),
                };
            }
            catch (EntryPointNotFoundException)
            {
                NativeLibrary.Free(library);
            }
        }
        return null;
    }

    /// <summary>
    /// Whether the computer has a SQLite to read with.
    /// </summary>
    public static bool IsAvailable => Functions.Value is not null;

    readonly Api _api;
    nint _db;

    SqliteDatabase(Api api, nint db) => (_api, _db) = (api, db);

    /// <summary>
    /// Opens the database at <paramref name="path"/> to read, or with <paramref name="write"/> to write, made if it
    /// isn't there. One being written by the app it belongs to, which can't be opened to read as it is, is read as it
    /// stands. Throws <see cref="SqliteException"/> if it can't be opened, or there's no SQLite.
    /// </summary>
    public static SqliteDatabase Open(string path, bool write = false)
    {
        var api = Functions.Value ?? throw new SqliteException("This computer has no SQLite to read it with");
        if (write)
            return OpenWith(api, path, OPEN_READWRITE | OPEN_CREATE);
        SqliteDatabase? database = null;
        try
        {
            database = OpenWith(api, path, OPEN_READONLY);
            // Reading needs the write-ahead log's index, which a read-only database on a read-only folder may lack.
            database.Query("SELECT 1 FROM sqlite_master LIMIT 1");
            return database;
        }
        catch (SqliteException)
        {
            database?.Dispose();
            // Read as it stands, as if nothing could change it: "file:///C:/..." on Windows, "file:///Users/..." elsewhere.
            var full = Path.GetFullPath(path).Replace('\\', '/');
            var escaped = string.Join('/', full.Split('/').Select(part => part.EndsWith(':') ? part : Uri.EscapeDataString(part)));
            var uri = (escaped.StartsWith('/') ? "file://" : "file:///") + escaped + "?immutable=1";
            return OpenWith(api, uri, OPEN_READONLY | OPEN_URI);
        }
    }

    static SqliteDatabase OpenWith(Api api, string name, int flags)
    {
        nint db = 0;
        int result;
        fixed (byte* file = Utf8(name))
            result = api.Open(file, &db, flags, null);
        if (result == OK)
            return new SqliteDatabase(api, db);
        var message = db != 0 ? Text(api.ErrorMessage(db)) : $"error {result}";
        if (db != 0)
            api.Close(db);
        throw new SqliteException($"Couldn't open {name}: {message}");
    }

    /// <summary>
    /// The rows <paramref name="sql"/> gives, each a value for each column: a long, a double, a string, a byte array or
    /// null.
    /// </summary>
    public List<object?[]> Query(string sql)
    {
        var statement = Prepare(sql);
        try
        {
            var rows = new List<object?[]>();
            var columns = _api.ColumnCount(statement);
            while (true)
            {
                var step = _api.Step(statement);
                if (step == DONE)
                    return rows;
                if (step != ROW)
                    throw new SqliteException(Text(_api.ErrorMessage(_db)));
                var row = new object?[columns];
                for (var i = 0; i < columns; i++)
                    row[i] = Value(statement, i);
                rows.Add(row);
            }
        }
        finally
        {
            _api.Finalize(statement);
        }
    }

    /// <summary>
    /// The names of <paramref name="table"/>'s columns; none if there's no such table.
    /// </summary>
    public IReadOnlySet<string> Columns(string table) =>
        Query($"PRAGMA table_info(\"{table.Replace("\"", "\"\"")}\")").Select(row => row[1] as string).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Runs <paramref name="sql"/>, each statement in it in turn; for tests, to make a database.
    /// </summary>
    public void Execute(string sql)
    {
        var bytes = Utf8(sql);
        fixed (byte* start = bytes)
        {
            var at = start;
            while (*at != 0)
            {
                nint statement = 0;
                byte* tail = null;
                if (_api.Prepare(_db, at, -1, &statement, &tail) != OK)
                    throw new SqliteException(Text(_api.ErrorMessage(_db)));
                if (statement == 0)
                    break;
                var step = _api.Step(statement);
                _api.Finalize(statement);
                if (step is not (DONE or ROW))
                    throw new SqliteException(Text(_api.ErrorMessage(_db)));
                at = tail;
            }
        }
    }

    nint Prepare(string sql)
    {
        nint statement = 0;
        fixed (byte* text = Utf8(sql))
        {
            if (_api.Prepare(_db, text, -1, &statement, null) != OK)
                throw new SqliteException(Text(_api.ErrorMessage(_db)));
        }
        return statement;
    }

    object? Value(nint statement, int column) =>
        _api.ColumnType(statement, column) switch
        {
            1 => _api.ColumnInt64(statement, column),
            2 => _api.ColumnDouble(statement, column),
            3 => Text(_api.ColumnText(statement, column)),
            4 => new ReadOnlySpan<byte>(_api.ColumnBlob(statement, column), _api.ColumnBytes(statement, column)).ToArray(),
            _ => null,
        };

    static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text + '\0');

    static string Text(byte* text) => text == null ? "" : Marshal.PtrToStringUTF8((nint)text) ?? "";

    public void Dispose()
    {
        if (_db != 0)
            _api.Close(_db);
        _db = 0;
    }
}

sealed class SqliteException(string message) : Exception(message);
