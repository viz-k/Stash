using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using ClipboardManager.Core;

namespace ClipboardManager.Storage;

internal sealed record CollectionInfo(long Id,string Name,bool Contains,long Count);

internal sealed partial class History
{
    static void AddOrganization(Database db)
    {
        db.Run("BEGIN IMMEDIATE");
        try
        {
            db.Run("ALTER TABLE clips ADD COLUMN pinned INTEGER NOT NULL DEFAULT 0");
            db.Run("CREATE TABLE collections(id INTEGER PRIMARY KEY AUTOINCREMENT,name TEXT NOT NULL COLLATE NOCASE UNIQUE)");
            db.Run("""
                CREATE TABLE members(clip INTEGER NOT NULL REFERENCES clips(id) ON DELETE CASCADE,
                    collection INTEGER NOT NULL REFERENCES collections(id) ON DELETE RESTRICT,
                    PRIMARY KEY(clip,collection))
                """);
            db.Run("CREATE INDEX by_collection ON members(collection,clip)");
            db.Run("""
                CREATE VIEW history AS SELECT clips.*,
                    EXISTS(SELECT 1 FROM members WHERE clip=clips.id) AS collected FROM clips
                """);
            db.Run("PRAGMA user_version=3");
            db.Run("COMMIT");
        }
        catch { db.RollbackIfActive(); throw; }
    }

    static void Expire(Database db,long cutoff) =>
        db.Run("DELETE FROM clips WHERE id IN (SELECT id FROM history WHERE created<=? AND NOT pinned AND NOT collected)",cutoff);

    internal Task<List<CollectionInfo>> Collections(long clip=0) => Work(db=>db.Query("""
        SELECT id,name,EXISTS(SELECT 1 FROM members WHERE collection=id AND clip=?),
            (SELECT count(*) FROM members WHERE collection=id)
        FROM collections ORDER BY name
        """,r=>new CollectionInfo(r.Number(0),r.Text(1),r.Number(2)!=0,r.Number(3)),clip));

    internal Task<bool> SaveCollection(string name,long id=0) => Work(db=>
    {
        name=name.Trim();
        if(name.Length is 0 or >64 || Array.Exists(name.ToCharArray(),char.IsControl)) return false;
        if(id==0) db.Run("INSERT OR IGNORE INTO collections(name) VALUES(?)",name);
        else db.Run("UPDATE OR IGNORE collections SET name=? WHERE id=?",name,id);
        return db.Scalar("SELECT changes()")=="1";
    });

    internal Task<bool> DeleteEmpty(long id) => Work(db=>
    {
        db.Run("DELETE FROM collections WHERE id=? AND NOT EXISTS(SELECT 1 FROM members WHERE collection=?)",id,id);
        return db.Scalar("SELECT changes()")=="1";
    });

    internal Task<bool> IsAvailable(long id) => Work(db=>db.Scalar(
        "SELECT 1 FROM history WHERE id=? AND deleted IS NULL AND (created>? OR pinned OR collected)",id,Now-Policy.Week)!=null);

    internal Task<bool> SetPinned(long id,bool value) =>
        Protect(id,db=>db.Run("UPDATE clips SET pinned=? WHERE id=?",value,id));

    internal Task<bool> SetMembership(long id,long collection,bool value) =>
        Protect(id,db=>db.Run(value
            ? "INSERT OR IGNORE INTO members(clip,collection) VALUES(?,?)"
            : "DELETE FROM members WHERE clip=? AND collection=?",id,collection));

    Task<bool> Protect(long id,Action<Database> change) => Work(db=>
    {
        long cutoff=Now-Policy.Week;
        bool expired;
        db.Run("BEGIN IMMEDIATE");
        try
        {
            if(db.Scalar("SELECT 1 FROM history WHERE id=? AND deleted IS NULL AND (created>? OR pinned OR collected)",id,cutoff)==null)
            {
                db.RollbackIfActive();
                return false;
            }
            change(db);
            db.Run("DELETE FROM clips WHERE id=? AND created<=? AND NOT pinned AND NOT EXISTS(SELECT 1 FROM members WHERE clip=?)",id,cutoff,id);
            expired=db.Scalar("SELECT changes()")=="1";
            db.Run("COMMIT");
        }
        catch { db.RollbackIfActive(); throw; }
        if(expired) blobs.Collect(db);
        return true;
    });
}
