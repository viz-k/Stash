using System.IO;
using System.Threading.Tasks;
using ClipboardManager.Core;

namespace ClipboardManager.Storage;

internal sealed record LocalUsage(long Entries,long Protected,long DatabaseBytes,long MediaBytes);

internal sealed partial class History
{
    volatile AppExclusions exclusions=AppExclusions.Defaults;
    internal AppExclusions Exclusions => exclusions;

    internal Task SetExclusions(AppExclusions updated) => Work(db=>
    {
        WriteSetting(db,"excludedApps",updated.Serialize());
        // Publish the immutable list only after SQLite accepts the setting.
        exclusions=updated;
        return true;
    });

    internal async Task<LocalUsage> Usage()
    {
        var counts=await Work(db=>db.Query("""
            SELECT count(*),sum(pinned OR collected) FROM history
            WHERE deleted IS NULL AND (created>? OR pinned OR collected)
            """,row=>(Total:row.Number(0),Protected:row.Number(1)),Now-Policy.Week)[0]).ConfigureAwait(false);

        // Enumerate file metadata off the database queue. A concurrent cleanup can remove a blob.
        return await Task.Run(()=>
        {
            long databaseBytes=0,mediaBytes=0;
            foreach(string suffix in new[]{"","-wal","-shm"})
            {
                var file=new FileInfo(path+suffix);
                if(file.Exists) databaseBytes+=file.Length;
            }
            var folder=new DirectoryInfo(path+".media");
            if(folder.Exists)
                foreach(var file in folder.EnumerateFiles("*.blob"))
                    if(file.Exists) mediaBytes+=file.Length;
            return new LocalUsage(counts.Total,counts.Protected,databaseBytes,mediaBytes);
        }).ConfigureAwait(false);
    }
}
