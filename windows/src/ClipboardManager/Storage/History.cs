using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using ClipboardManager.Core;
using ClipboardManager.Platform;
using System.Windows.Media.Imaging;

namespace ClipboardManager.Storage;

internal sealed class History(string path, TimeProvider clock) : IAsyncDisposable
{
    readonly ConcurrentExclusiveSchedulerPair workers = new(TaskScheduler.Default, 1);
    readonly Blobs blobs = new(path+".media");
    Database? database;
    long Now => clock.GetUtcNow().ToUnixTimeMilliseconds();
    internal const int PageSize = 60;
    Task<T> Work<T>(Func<Database,T> work) => Task.Factory.StartNew(
        () => work(database ?? throw new InvalidOperationException()), default,
        TaskCreationOptions.DenyChildAttach, workers.ExclusiveScheduler);

    internal Task Open() => Task.Factory.StartNew(() =>
    {
        database = new Database(path);
        var db = database;
        switch (db.Scalar("PRAGMA user_version"))
        {
            case "0":
                db.Run("BEGIN IMMEDIATE");
                try
                {
                    db.Run("CREATE TABLE clips(id INTEGER PRIMARY KEY AUTOINCREMENT, body TEXT NOT NULL, source TEXT NOT NULL, created INTEGER NOT NULL, deleted INTEGER)");
                    db.Run("CREATE INDEX age ON clips(created)");
                    db.Run("CREATE INDEX removed ON clips(deleted) WHERE deleted IS NOT NULL");
                    db.Run("CREATE TABLE settings(name TEXT PRIMARY KEY, value TEXT NOT NULL)");
                    db.Run("PRAGMA user_version=1");
                    db.Run("COMMIT");
                }
                catch { db.Run("ROLLBACK"); throw; }
                break;
            case "1": break;
            case "2": break;
            default: throw new InvalidDataException("Unknown schema");
        }
        if (db.Scalar("PRAGMA user_version") == "1")
        {
            db.Run("BEGIN IMMEDIATE");
            try
            {
                db.Run("""
                    CREATE TABLE formats(clip INTEGER PRIMARY KEY REFERENCES clips(id) ON DELETE CASCADE,
                        html TEXT NOT NULL, rtf TEXT NOT NULL, png TEXT NOT NULL, thumb TEXT NOT NULL,
                        width INTEGER NOT NULL, height INTEGER NOT NULL)
                    """);
                db.Run("PRAGMA user_version=2");
                db.Run("COMMIT");
            }
            catch { db.Run("ROLLBACK"); throw; }
        }
        db.Run("DELETE FROM clips WHERE created<=? OR deleted IS NOT NULL", Now-Policy.Week);
        blobs.Collect(db);
    }, default, TaskCreationOptions.None, workers.ExclusiveScheduler);

    internal Task<bool> Capture(string text,string source,long created) =>
        Capture(new Content(text),source,created);

    internal Task<bool> Capture(Content item,string source,long created) => Work(db =>
    {
        if (created <= Now-Policy.Week || item.ForStorage(source) is not Content screened) return false;
        item=screened;
        var png=item.Png ?? (item.Dib==null ? null : Pictures.FromDib(item.Dib));
        if (png==null && item.Html==null && item.Rtf==null)
        {
            db.Run("INSERT INTO clips(body,source,created) VALUES(?,?,?)",item.Text,source,created);
            return true;
        }
        int width=0,height=0;
        byte[]? thumb=null;
        if (png!=null)
        {
            var thumbnail=Pictures.Decode(png,128,out var original);
            (width,height)=original;
            thumb=Pictures.Encode(thumbnail);
        }
        var htmlId=blobs.Save(item.Html);
        var rtfId=blobs.Save(item.Rtf);
        var pngId=blobs.Save(png);
        var thumbId=blobs.Save(thumb);
        db.Run("BEGIN IMMEDIATE");
        try
        {
            db.Run("INSERT INTO clips(body,source,created) VALUES(?,?,?)",item.Text,source,created);
            db.Run("INSERT INTO formats VALUES(last_insert_rowid(),?,?,?,?,?,?)",htmlId,rtfId,pngId,thumbId,width,height);
            db.Run("COMMIT");
        }
        catch { db.Run("ROLLBACK"); throw; }
        return true;
    });

    internal Task<Content?> Fetch(long id,bool plain=false) => Work<Content?>(db =>
    {
        var body=db.Scalar("SELECT body FROM clips WHERE id=? AND deleted IS NULL AND created>?",id,Now-Policy.Week);
        if (body==null) return null;
        if (plain) return body.Length==0 ? null : new Content(body);
        var ids=db.Query("SELECT html,rtf,png FROM formats WHERE clip=?",r=>new[]{r.Text(0),r.Text(1),r.Text(2)},id);
        return ids.Count==0 ? new Content(body) : new Content(body,blobs.Read(ids[0][0]),blobs.Read(ids[0][1]),blobs.Read(ids[0][2]));
    });

    internal Task<BitmapSource> Thumbnail(string id) => Work(_=>Pictures.Decode(blobs.Read(id)!,128));
    internal Task<List<Entry>> Page(string search, long before = long.MaxValue, Filter filter = Filter.All) => Work(db =>
    {
        var cutoff = Now-Policy.Week;
        // Start in formats so an image-only request never materializes pages of text.
        if (filter == Filter.Images)
            return db.Query("""
                SELECT clip,source,created,width,height,thumb
                FROM formats CROSS JOIN clips ON clips.id=formats.clip
                WHERE clip<? AND width>0 AND deleted IS NULL AND created>?
                    AND (?='' OR instr(lower(source),lower(?))>0)
                ORDER BY clip DESC LIMIT ?
                """, r => new Entry(r.Number(0),"",r.Text(1),r.Number(2),
                    (int)r.Number(3),(int)r.Number(4),r.Text(5)),
                before,cutoff,search,search,PageSize);
        List<Entry> matches = [];
        while (matches.Count < PageSize)
        {
            var batch = db.Query("""
            SELECT id,substr(body,1,240),source,created,width,height,thumb,length(html)+length(rtf)>0 FROM clips LEFT JOIN formats ON clip=id
            WHERE id<? AND deleted IS NULL AND created>? AND
                (?='' OR instr(lower(body),lower(?))>0 OR instr(lower(source),lower(?))>0)
            ORDER BY id DESC LIMIT ?
            """, r => new Entry(r.Number(0),r.Text(1),r.Text(2),r.Number(3),(int)r.Number(4),(int)r.Number(5),r.Text(6),r.Number(7)!=0),
            before,cutoff,search,search,search,PageSize);
            foreach (var row in batch)
            {
                var kind = row.IsImage ? Filter.Images : row.IsLink ? Filter.Links : Filter.Text;
                if (filter == Filter.All || kind == filter) matches.Add(row);
                if (matches.Count == PageSize) break;
            }
            if (batch.Count < PageSize) break;
            before = batch[^1].Id;
        }
        return matches;
    });

    internal Task<string?> Read(long id) => Work(db => db.Scalar(
        "SELECT body FROM clips WHERE id=? AND deleted IS NULL AND created>?",id,Now-Policy.Week));
    internal Task Delete(long id) => Work(db =>
    {
        db.Run("UPDATE clips SET deleted=? WHERE id=? AND deleted IS NULL",Now+5000,id);
        return true;
    });
    internal Task<bool> Undo(long id) => Work(db =>
    {
        var now = Now;
        db.Run("UPDATE clips SET deleted=NULL WHERE id=? AND deleted>? AND created>?",id,now,now-Policy.Week);
        return db.Scalar("SELECT changes()") == "1";
    });

    internal Task<long?> Maintain() => Work<long?>(db =>
    {
        var now = Now;
        db.Run("DELETE FROM clips WHERE created<=?",now-Policy.Week);
        bool changed=db.Scalar("SELECT changes()")!="0";
        db.Run("DELETE FROM clips WHERE deleted<=?",now);
        if (changed || db.Scalar("SELECT changes()")!="0") blobs.Collect(db);
        var expiry = db.Scalar("SELECT min(created) FROM clips");
        var deletion = db.Scalar("SELECT min(deleted) FROM clips WHERE deleted IS NOT NULL");
        long? next = long.TryParse(expiry,out long created) ? created + Policy.Week : null;
        if (long.TryParse(deletion,out long due) && (next == null || due < next)) next = due;
        return next;
    });
    internal Task Clear() => Work(db => { db.Run("DELETE FROM clips"); blobs.Collect(db); return true; });
    internal Task<string?> Setting(string key) => Work(db => db.Scalar("SELECT value FROM settings WHERE name=?",key));
    internal Task Save(string key,string value) => Work(db =>
    {
        db.Run("INSERT INTO settings VALUES(?,?) ON CONFLICT(name) DO UPDATE SET value=excluded.value",key,value);
        return true;
    });

    public async ValueTask DisposeAsync()
    {
        workers.Complete();
        await workers.Completion.ConfigureAwait(false);
        database?.Dispose();
    }
}
