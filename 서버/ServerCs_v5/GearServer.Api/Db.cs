// SQLite access. Mirrors the Python server: foreign keys on, 5 s busy timeout, writes start with BEGIN IMMEDIATE,
// and a write is rolled back unless it finishes without an exception.
using System.Text;
using Microsoft.Data.Sqlite;

namespace GearServer;

public sealed class Db
{
    public readonly string Path;
    public Db(string path) { Path = path; }

    public Conn Open(bool write = false) => new Conn(Path, write);

    public T Read<T>(Func<Conn, T> f)
    {
        using var con = Open(false);
        return f(con);
    }

    public T Write<T>(Func<Conn, T> f)
    {
        using var con = Open(true);
        var result = f(con);
        con.Commit();
        return result;
    }
}

public sealed class Conn : IDisposable
{
    public readonly SqliteConnection C;
    readonly bool _write;
    bool _committed;

    public Conn(string path, bool write)
    {
        // Mode=ReadWrite on purpose: never silently create a database at a wrong path.
        var cs = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWrite,
            DefaultTimeout = 5,
            Pooling = false,
        }.ToString();
        C = new SqliteConnection(cs);
        C.Open();
        _write = write;
        Exec("PRAGMA foreign_keys=ON");
        Exec("PRAGMA busy_timeout=5000");
        if (write) Exec("BEGIN IMMEDIATE");
    }

    public void Commit()
    {
        if (_write && !_committed) { Exec("COMMIT"); _committed = true; }
    }

    public void Dispose()
    {
        if (_write && !_committed)
        {
            try { Exec("ROLLBACK"); } catch { /* connection closes anyway */ }
        }
        C.Dispose();
    }

    // "?" placeholders -> $p0,$p1,... (Microsoft.Data.Sqlite binds by name)
    static string Rewrite(string sql, int count)
    {
        if (count == 0) return sql;
        var sb = new StringBuilder(sql.Length + 8);
        int n = 0;
        foreach (var ch in sql)
        {
            if (ch == '?') sb.Append("$p").Append(n++); else sb.Append(ch);
        }
        if (n != count) throw new InvalidOperationException($"SQL expects {n} parameters but got {count}");
        return sb.ToString();
    }

    static object Bind(object? v) => v switch
    {
        null => DBNull.Value,
        bool b => b ? 1L : 0L,
        int i => (long)i,
        _ => v,
    };

    SqliteCommand Cmd(string sql, object?[] args)
    {
        var cmd = C.CreateCommand();
        cmd.CommandText = Rewrite(sql, args.Length);
        for (int i = 0; i < args.Length; i++) cmd.Parameters.AddWithValue("$p" + i, Bind(args[i]));
        return cmd;
    }

    public int Exec(string sql, params object?[] args)
    {
        using var cmd = Cmd(sql, args);
        return cmd.ExecuteNonQuery();
    }

    public List<Dictionary<string, object?>> All(string sql, params object?[] args)
    {
        using var cmd = Cmd(sql, args);
        using var r = cmd.ExecuteReader();
        var list = new List<Dictionary<string, object?>>();
        while (r.Read())
        {
            var row = new Dictionary<string, object?>(r.FieldCount);
            for (int i = 0; i < r.FieldCount; i++)
                row[r.GetName(i)] = r.IsDBNull(i) ? null : r.GetValue(i);
            list.Add(row);
        }
        return list;
    }

    public Dictionary<string, object?>? One(string sql, params object?[] args)
    {
        var rows = All(sql, args);
        return rows.Count == 0 ? null : rows[0];
    }

    public object? Scalar(string sql, params object?[] args)
    {
        using var cmd = Cmd(sql, args);
        var v = cmd.ExecuteScalar();
        return v is DBNull ? null : v;
    }

    public long Count(string sql, params object?[] args) => Convert.ToInt64(Scalar(sql, args) ?? 0L);
}
