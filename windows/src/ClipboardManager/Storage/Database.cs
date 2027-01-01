using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;

namespace ClipboardManager.Storage;

internal sealed class StorageFullException() : IOException("SQLite storage is full.");

// Access from a single serialized worker. Never include query parameters in errors.
internal sealed class Database : IDisposable
{
    const string Lib = "winsqlite3.dll";
    nint db;

    internal Database(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        try
        {
            Check(sqlite3_open16(path, out db));
            Check(sqlite3_busy_timeout(db, 1500));
            if (Scalar("PRAGMA journal_mode=WAL") != "wal") throw new IOException("WAL unavailable");
            Run("PRAGMA foreign_keys=ON");
            Run("PRAGMA secure_delete=ON");
        }
        catch { Dispose(); throw; }
    }

    internal void Run(string sql, params object[] args) => Query(sql, _ => 0, args);
    internal void RollbackIfActive()
    {
        // SQLite can end the transaction itself on SQLITE_FULL and I/O errors.
        if(sqlite3_get_autocommit(db)==0) Run("ROLLBACK");
    }
    internal string? Scalar(string sql, params object[] args) =>
        Query(sql, row => row.Text(0), args) is [var value] ? value : null;

    internal List<T> Query<T>(string sql, Func<Row,T> read, params object[] args)
    {
        Check(sqlite3_prepare16_v2(db, sql, -1, out var stmt, 0));
        try
        {
            for (int i = 0; i < args.Length; i++)
                Check(args[i] is string s ? sqlite3_bind_text16(stmt, i+1, s, checked(s.Length*2), -1)
                    : sqlite3_bind_int64(stmt, i+1, Convert.ToInt64(args[i])));
            List<T> result = [];
            int code;
            while ((code = sqlite3_step(stmt)) == 100) result.Add(read(new Row(stmt)));
            if (code != 101) Check(code);
            return result;
        }
        finally { sqlite3_finalize(stmt); }
    }

    internal readonly struct Row(nint handle)
    {
        public string Text(int index) => Marshal.PtrToStringUni(sqlite3_column_text16(handle,index)) ?? "";
        public long Number(int index) => sqlite3_column_int64(handle,index);
    }

    static void Check(int code)
    {
        if(code==13) throw new StorageFullException();
        if(code!=0) throw new IOException($"SQLite status {code}");
    }
    public void Dispose() { if (db != 0) { sqlite3_close(db); db = 0; } }

    [DllImport(Lib, CharSet=CharSet.Unicode, ExactSpelling=true)] static extern int sqlite3_open16(string path,out nint db);
    [DllImport(Lib)] static extern int sqlite3_close(nint db);
    [DllImport(Lib)] static extern int sqlite3_get_autocommit(nint db);
    [DllImport(Lib)] static extern int sqlite3_busy_timeout(nint db,int ms);
    [DllImport(Lib, CharSet=CharSet.Unicode, ExactSpelling=true)] static extern int sqlite3_prepare16_v2(nint db,string sql,int n,out nint stmt,nint tail);
    [DllImport(Lib, CharSet=CharSet.Unicode, ExactSpelling=true)] static extern int sqlite3_bind_text16(nint s,int i,string value,int bytes,nint destructor);
    [DllImport(Lib)] static extern int sqlite3_bind_int64(nint s,int i,long value);
    [DllImport(Lib)] static extern int sqlite3_step(nint s);
    [DllImport(Lib)] static extern int sqlite3_finalize(nint s);
    [DllImport(Lib)] static extern nint sqlite3_column_text16(nint s,int i);
    [DllImport(Lib)] static extern long sqlite3_column_int64(nint s,int i);
}
