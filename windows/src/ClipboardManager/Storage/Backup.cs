using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ClipboardManager.Core;

namespace ClipboardManager.Storage;

internal sealed partial class History
{
    const string Eligible="deleted IS NULL AND (created>? OR pinned OR collected)";

    internal Task<long> Export(string path,CancellationToken cancel=default) => Work(db=>
    {
        var cutoff=Now-Policy.Week;
        var groups=db.Query("SELECT id,name FROM collections ORDER BY id",r=>(Id:r.Number(0),Name:r.Text(1)));
        var indexes=groups.Select((g,i)=>(g.Id,i)).ToDictionary(g=>g.Id,g=>g.i);
        long count=long.Parse(db.Scalar($"SELECT count(*) FROM history WHERE {Eligible}",cutoff)!);
        BackupFile.Write(path,writer=>
        {
            BackupFile.Metadata(writer,new Manifest("Stash",1,groups.Select(g=>g.Name).ToArray(),count));
            long cursor=0;
            for(long i=0;i<count;i++)
            {
                cancel.ThrowIfCancellationRequested();
                var row=db.Query($"""
                    SELECT id,created,source,pinned,body,html,rtf,png
                    FROM history LEFT JOIN formats ON clip=id WHERE id>? AND {Eligible}
                    ORDER BY id LIMIT 1
                    """,r=>(Id:r.Number(0),Created:r.Number(1),Source:r.Text(2),Pinned:r.Number(3)!=0,
                        Body:r.Text(4),Html:r.Text(5),Rtf:r.Text(6),Png:r.Text(7)),cursor,cutoff).Single();
                cursor=row.Id;
                var membership=db.Query("SELECT collection FROM members WHERE clip=?",r=>indexes[r.Number(0)],cursor);
                BackupFile.Metadata(writer,new ClipHeader(row.Created,row.Source,row.Pinned,membership.ToArray()));
                BackupFile.WriteContent(writer,new Content(row.Body,blobs.Read(row.Html),blobs.Read(row.Rtf),blobs.Read(row.Png)));
            }
        },cancel);
        return count;
    });

    static long[] MergeGroups(Database db,string[] names,CancellationToken cancel)
    {
        var ids=new long[names.Length];
        HashSet<long> seen=[];
        for(int i=0;i<names.Length;i++)
        {
            cancel.ThrowIfCancellationRequested();
            string name=names[i];
            if(string.IsNullOrWhiteSpace(name) || name!=name.Trim() || name.Length>64 || name.Any(char.IsControl))
                throw new InvalidDataException();
            db.Run("INSERT OR IGNORE INTO collections(name) VALUES(?)",name);
            ids[i]=long.Parse(db.Scalar("SELECT id FROM collections WHERE name=?",name)!);
            if(!seen.Add(ids[i])) throw new InvalidDataException();
        }
        return ids;
    }

    internal Task<ImportResult> Import(string fileName,CancellationToken cancel=default,
        IProgress<(long Read,long Total)>? progress=null) => Work(db=>
    {
        using var file=new FileStream(fileName,FileMode.Open,FileAccess.Read,FileShare.Read);
        BackupFile.Verify(file,cancel);
        using var reader=new BinaryReader(file);
        var manifest=BackupFile.Metadata<Manifest>(reader);
        if(manifest is not {Format:"Stash",Version:1,Collections:not null,Count:>=0} ||
            manifest.Count>(file.Length-file.Position-32)/20) throw new InvalidDataException();

        long added=0,matched=0,expired=0,filtered=0,now=Now;
        db.Run("BEGIN IMMEDIATE");
        try
        {
            var groups=MergeGroups(db,manifest.Collections,cancel);
            long nextReport=0;
            for(long i=0;i<manifest.Count;i++)
            {
                cancel.ThrowIfCancellationRequested();
                if(progress!=null && i>0 && Environment.TickCount64>=nextReport)
                {
                    progress.Report((i,manifest.Count));
                    nextReport=Environment.TickCount64+150;
                }
                var header=BackupFile.Metadata<ClipHeader>(reader);
                if(header.Created<0 || header.Created>now || string.IsNullOrWhiteSpace(header.Source) ||
                    header.Source.Length>255 || header.Source.IndexOfAny(Path.GetInvalidFileNameChars())>=0 ||
                    header.Groups==null || header.Groups.Length>groups.Length ||
                    header.Groups.Any(index=>index<0 || index>=groups.Length) ||
                    header.Groups.Distinct().Count()!=header.Groups.Length) throw new InvalidDataException();
                var item=BackupFile.ReadContent(reader);
                if(!header.Pinned && header.Groups.Length==0 && header.Created<=now-Policy.Week)
                { expired++; continue; }
                if(item.ForStorage(header.Source,exclusions)!=item) { filtered++; continue; }

                string? existing=db.Scalar("""
                    SELECT id FROM clips LEFT JOIN formats ON clip=id
                    WHERE created=? AND source=? AND body=? AND deleted IS NULL
                    AND coalesce(html,'')=? AND coalesce(rtf,'')=? AND coalesce(png,'')=? LIMIT 1
                    """,header.Created,header.Source,item.Text,Blobs.Hash(item.Html),Blobs.Hash(item.Rtf),Blobs.Hash(item.Png));
                long id;
                if(existing==null)
                {
                    Insert(db,item,header.Source,header.Created,true);
                    id=long.Parse(db.Scalar("SELECT last_insert_rowid()")!);
                    added++;
                }
                else { id=long.Parse(existing); matched++; }
                if(header.Pinned) db.Run("UPDATE clips SET pinned=1 WHERE id=?",id);
                foreach(int index in header.Groups)
                    db.Run("INSERT OR IGNORE INTO members(clip,collection) VALUES(?,?)",id,groups[index]);
            }
            if(file.Position!=file.Length-32) throw new InvalidDataException();
            cancel.ThrowIfCancellationRequested();
            db.Run("COMMIT");
        }
        catch
        {
            db.RollbackIfActive();
            blobs.Collect(db);
            throw;
        }
        return new ImportResult(added,matched,expired,filtered);
    });

    // The caller stops capture and exits after reset so no stale UI state is saved.
    internal Task<bool> DeleteAll() => Work(db=>
    {
        db.Run("BEGIN IMMEDIATE");
        try
        {
            db.Run("DELETE FROM clips");
            db.Run("DELETE FROM collections");
            db.Run("DELETE FROM settings");
            db.Run("COMMIT");
        }
        catch { db.RollbackIfActive(); throw; }
        exclusions=AppExclusions.Defaults;
        try
        {
            blobs.Collect(db);
            return db.Query("PRAGMA wal_checkpoint(TRUNCATE)",r=>r.Number(0)).Single()==0;
        }
        catch(IOException) { return false; }
        catch(UnauthorizedAccessException) { return false; }
    });
}
