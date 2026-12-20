using System.IO;
using System.Numerics.Tensors;
using System.Runtime.InteropServices;
using Microsoft.Data.Sqlite;

namespace FaceGallery.Core;

public enum FileStatus { Pending = 0, Done = 1, Failed = 2, CloudOnly = 3 }

public sealed class FileRow
{
    public long Id; public string Path = ""; public long Size; public long Mtime; public bool IsVideo;
    public int Width, Height; public long Taken; public long DurationMs; public bool Liked; public FileStatus Status; public string? Error; public string? Hash;
}
public sealed record FaceRow(long Id, long FileId, long? PersonId, float X, float Y, float W, float H, long? TsMs);
public sealed record PersonRow(long Id, string? Name, byte[]? Cover);
public sealed record AnalysedFile(long Id, int Width, int Height, long? Taken, long DurationMs, byte[]? Thumb, FileStatus Status, string? Error, List<NewFace> Faces);
/// <summary>Box is normalised to 0..1 so it fits any display size.</summary>
public sealed record NewFace(float X, float Y, float W, float H, float Quality, long? TsMs, float[] Embedding, byte[] Crop);

/// <summary>Everything the app knows. Source files are never written to; likes, names and groups live only here.</summary>
public sealed class Db
{
    readonly string _cs;
    /// <summary>Held by every writer, so grouping never races with a merge or rename.</summary>
    readonly Lock _gate = new();

    static Db() => SQLitePCL.Batteries_V2.Init();

    public Db(string file)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        _cs = new SqliteConnectionStringBuilder { DataSource = file, ForeignKeys = true }.ToString();
        using var c = Open();
        Exec(c, """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS files(
              id INTEGER PRIMARY KEY, path TEXT NOT NULL UNIQUE, size INTEGER NOT NULL, mtime INTEGER NOT NULL, is_video INTEGER NOT NULL,
              width INTEGER NOT NULL DEFAULT 0, height INTEGER NOT NULL DEFAULT 0, taken INTEGER NOT NULL, duration_ms INTEGER NOT NULL DEFAULT 0,
              liked INTEGER NOT NULL DEFAULT 0, status INTEGER NOT NULL DEFAULT 0, error TEXT, hash TEXT, missing INTEGER NOT NULL DEFAULT 0);
            CREATE TABLE IF NOT EXISTS thumbs(file_id INTEGER PRIMARY KEY REFERENCES files(id) ON DELETE CASCADE, jpg BLOB NOT NULL);
            CREATE TABLE IF NOT EXISTS persons(id INTEGER PRIMARY KEY, name TEXT);
            CREATE TABLE IF NOT EXISTS faces(
              id INTEGER PRIMARY KEY, file_id INTEGER NOT NULL REFERENCES files(id) ON DELETE CASCADE,
              person_id INTEGER REFERENCES persons(id) ON DELETE SET NULL, engine TEXT NOT NULL,
              x REAL, y REAL, w REAL, h REAL, quality REAL NOT NULL, ts_ms INTEGER, emb BLOB NOT NULL, crop BLOB NOT NULL);
            CREATE INDEX IF NOT EXISTS faces_file ON faces(file_id);
            CREATE INDEX IF NOT EXISTS faces_person ON faces(person_id, quality);
            CREATE TABLE IF NOT EXISTS rejections(face_id INTEGER NOT NULL REFERENCES faces(id) ON DELETE CASCADE,
              person_id INTEGER NOT NULL REFERENCES persons(id) ON DELETE CASCADE, PRIMARY KEY(face_id, person_id));
            """);
    }

    SqliteConnection Open() { var c = new SqliteConnection(_cs); c.Open(); Exec(c, "PRAGMA synchronous=NORMAL"); return c; }

    static SqliteCommand Cmd(SqliteConnection c, string sql, params (string, object?)[] ps)
    {
        var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (k, v) in ps) cmd.Parameters.AddWithValue(k, v ?? DBNull.Value);
        return cmd;
    }
    static void Exec(SqliteConnection c, string sql, params (string, object?)[] ps) { using var cmd = Cmd(c, sql, ps); cmd.ExecuteNonQuery(); }
    static long NewPerson(SqliteConnection c, string? name) { using var cmd = Cmd(c, "INSERT INTO persons(name) VALUES($n) RETURNING id", ("$n", name)); return (long)cmd.ExecuteScalar()!; }

    T Write<T>(Func<SqliteConnection, T> work)
    {
        lock (_gate)
        {
            using var c = Open();
            using var tx = c.BeginTransaction();
            var r = work(c);
            tx.Commit();
            return r;
        }
    }
    void Write(Action<SqliteConnection> work) => Write(c => { work(c); return 0; });

    List<T> Read<T>(string sql, Func<SqliteDataReader, T> map, params (string, object?)[] ps)
    {
        using var c = Open();
        using var cmd = Cmd(c, sql, ps);
        using var r = cmd.ExecuteReader();
        var list = new List<T>();
        while (r.Read()) list.Add(map(r));
        return list;
    }

    // Paths under a folder form one contiguous index range: ']' is the character right after '\'.
    const string Under = "path > $lo AND path < $hi AND missing = 0";
    static (string, object?)[] Range(string root) { var r = root.TrimEnd('\\'); return [("$lo", r + "\\"), ("$hi", r + "]")]; }

    public List<FileRow> Files(string root) => Read(
        $"SELECT id,path,size,mtime,is_video,width,height,taken,duration_ms,liked,status,error,hash FROM files WHERE {Under}",
        r => new FileRow
        {
            Id = r.GetInt64(0), Path = r.GetString(1), Size = r.GetInt64(2), Mtime = r.GetInt64(3), IsVideo = r.GetBoolean(4), Width = r.GetInt32(5), Height = r.GetInt32(6),
            Taken = r.GetInt64(7), DurationMs = r.GetInt64(8), Liked = r.GetBoolean(9), Status = (FileStatus)r.GetInt32(10),
            Error = r.IsDBNull(11) ? null : r.GetString(11), Hash = r.IsDBNull(12) ? null : r.GetString(12)
        }, Range(root));

    /// <summary>
    /// Brings the index in line with the disk and returns what still needs analysis: new, changed and previously failed files.
    /// Files that vanished are only flagged, so their likes and faces return with them.
    /// </summary>
    public List<FileRow> Sync(string root, IEnumerable<FileRow> onDisk) => Write(c =>
    {
        Exec(c, $"UPDATE files SET missing = 1 WHERE {Under}", Range(root));
        using var up = Cmd(c, """
            INSERT INTO files(path,size,mtime,is_video,taken,status) VALUES($p,$s,$m,$v,$m,$st)
            ON CONFLICT(path) DO UPDATE SET missing = 0,
              status = CASE
                WHEN excluded.status = 3 THEN CASE files.status WHEN 1 THEN 1 ELSE 3 END
                WHEN files.size <> excluded.size OR files.mtime <> excluded.mtime OR files.status <> 1 THEN 0
                ELSE 1 END,
              hash = CASE WHEN files.size <> excluded.size OR files.mtime <> excluded.mtime THEN NULL ELSE files.hash END,
              size = excluded.size, mtime = excluded.mtime
            RETURNING id, status
            """, ("$p", ""), ("$s", 0L), ("$m", 0L), ("$v", false), ("$st", 0));
        var todo = new List<FileRow>();
        foreach (var f in onDisk)
        {
            up.Parameters[0].Value = f.Path; up.Parameters[1].Value = f.Size; up.Parameters[2].Value = f.Mtime; up.Parameters[3].Value = f.IsVideo; up.Parameters[4].Value = (int)f.Status;
            using var r = up.ExecuteReader();
            r.Read();
            f.Id = r.GetInt64(0);
            if (r.GetInt32(1) == (int)FileStatus.Pending) todo.Add(f);
        }
        return todo;
    });

    public void Save(IReadOnlyList<AnalysedFile> batch, string engine) => Write(c =>
    {
        foreach (var f in batch)
        {
            Exec(c, "UPDATE files SET width=$w,height=$h,taken=COALESCE($t,mtime),duration_ms=$d,status=$s,error=$e WHERE id=$id",
                ("$w", f.Width), ("$h", f.Height), ("$t", f.Taken), ("$d", f.DurationMs), ("$s", (int)f.Status), ("$e", f.Error), ("$id", f.Id));
            if (f.Thumb is not null) Exec(c, "INSERT OR REPLACE INTO thumbs VALUES($id,$j)", ("$id", f.Id), ("$j", f.Thumb));
            if (f.Status != FileStatus.Done) continue;
            Exec(c, "DELETE FROM faces WHERE file_id=$id", ("$id", f.Id));
            foreach (var x in f.Faces)
                Exec(c, "INSERT INTO faces(file_id,engine,x,y,w,h,quality,ts_ms,emb,crop) VALUES($f,$n,$x,$y,$w,$h,$q,$t,$e,$c)",
                    ("$f", f.Id), ("$n", engine), ("$x", x.X), ("$y", x.Y), ("$w", x.W), ("$h", x.H), ("$q", x.Quality), ("$t", x.TsMs),
                    ("$e", MemoryMarshal.AsBytes<float>(x.Embedding).ToArray()), ("$c", x.Crop));
        }
    });

    public byte[]? Thumb(long fileId) => Read("SELECT jpg FROM thumbs WHERE file_id=$id", r => r.GetFieldValue<byte[]>(0), ("$id", fileId)).FirstOrDefault();
    public byte[]? FaceCrop(long faceId) => Read("SELECT crop FROM faces WHERE id=$id", r => r.GetFieldValue<byte[]>(0), ("$id", faceId)).FirstOrDefault();

    public List<FaceRow> Faces(string root) => Read(
        $"SELECT f.id,f.file_id,f.person_id,f.x,f.y,f.w,f.h,f.ts_ms FROM faces f JOIN files ON files.id=f.file_id WHERE {Under}",
        r => new FaceRow(r.GetInt64(0), r.GetInt64(1), r.IsDBNull(2) ? null : r.GetInt64(2), r.GetFloat(3), r.GetFloat(4), r.GetFloat(5), r.GetFloat(6), r.IsDBNull(7) ? null : r.GetInt64(7)), Range(root));

    public List<PersonRow> Persons() => Read(
        "SELECT p.id,p.name,(SELECT crop FROM faces WHERE person_id=p.id ORDER BY quality DESC LIMIT 1) FROM persons p",
        r => new PersonRow(r.GetInt64(0), r.IsDBNull(1) ? null : r.GetString(1), r.IsDBNull(2) ? null : r.GetFieldValue<byte[]>(2)));

    public void SetLiked(IEnumerable<long> ids, bool liked) => Write(c =>
    {
        foreach (var id in ids) Exec(c, "UPDATE files SET liked=$l WHERE id=$id", ("$l", liked), ("$id", id));
    });

    public void SetHashes(IEnumerable<(long Id, string Hash)> rows) => Write(c =>
    {
        foreach (var (id, h) in rows) Exec(c, "UPDATE files SET hash=$h WHERE id=$id", ("$h", h), ("$id", id));
    });

    public void Rename(long person, string? name) =>
        Write(c => Exec(c, "UPDATE persons SET name=$n WHERE id=$id", ("$n", string.IsNullOrWhiteSpace(name) ? null : name.Trim()), ("$id", person)));

    public void Merge(long from, long into) => Write(c =>
    {
        if (from == into) return;
        Exec(c, "UPDATE faces SET person_id=$to WHERE person_id=$from", ("$to", into), ("$from", from));
        Exec(c, "UPDATE persons SET name=COALESCE(name,(SELECT name FROM persons WHERE id=$from)) WHERE id=$to", ("$to", into), ("$from", from));
        Exec(c, "DELETE FROM persons WHERE id=$from", ("$from", from));
    });

    /// <summary>Removes faces from a person and remembers it, so a later scan will not put them back.</summary>
    public void Reject(IEnumerable<long> faces) => Write(c =>
    {
        foreach (var f in faces)
        {
            Exec(c, "INSERT OR IGNORE INTO rejections SELECT id, person_id FROM faces WHERE id=$f AND person_id IS NOT NULL", ("$f", f));
            Exec(c, "UPDATE faces SET person_id=NULL WHERE id=$f", ("$f", f));
        }
    });

    /// <summary>Puts a face under a name, creating the person when the name is new. Leaving another group counts as a rejection there.</summary>
    public void AssignByName(long face, string name) => Write(c =>
    {
        name = name.Trim();
        if (name.Length == 0) return;
        using var find = Cmd(c, "SELECT id FROM persons WHERE name=$n", ("$n", name));
        long id = find.ExecuteScalar() as long? ?? NewPerson(c, name);
        Exec(c, "INSERT OR IGNORE INTO rejections SELECT id, person_id FROM faces WHERE id=$f AND person_id IS NOT NULL AND person_id<>$p", ("$f", face), ("$p", id));
        Exec(c, "DELETE FROM rejections WHERE face_id=$f AND person_id=$p", ("$f", face), ("$p", id));
        Exec(c, "UPDATE faces SET person_id=$p WHERE id=$f", ("$f", face), ("$p", id));
    });

    static float[] Vec(SqliteDataReader r, int col) => MemoryMarshal.Cast<byte, float>(r.GetFieldValue<byte[]>(col)).ToArray();

    static Dictionary<long, (float[] Sum, int Count)> Sums(SqliteConnection c, string engine)
    {
        var sums = new Dictionary<long, (float[] Sum, int Count)>();
        using var cmd = Cmd(c, "SELECT person_id, emb FROM faces WHERE person_id IS NOT NULL AND engine=$e", ("$e", engine));
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var v = Vec(r, 1); long p = r.GetInt64(0);
            if (sums.TryGetValue(p, out var s)) { TensorPrimitives.Add(s.Sum, v, s.Sum); sums[p] = (s.Sum, s.Count + 1); }
            else sums[p] = (v, 1);
        }
        return sums;
    }

    /// <summary>Groups every face that has no person yet. Existing groups and manual decisions are kept.</summary>
    public void Group(string engine, (float Join, float Merge) thresholds) => Write(c =>
    {
        Exec(c, "DELETE FROM persons WHERE name IS NULL AND NOT EXISTS(SELECT 1 FROM faces WHERE person_id = persons.id)");
        var clusterer = new Clusterer(thresholds.Join, thresholds.Merge);
        foreach (var (p, s) in Sums(c, engine)) clusterer.AddPerson(p, s.Sum, s.Count);

        var rejected = new HashSet<(long, long)>();
        using (var cmd = Cmd(c, "SELECT face_id, person_id FROM rejections"))
        using (var r = cmd.ExecuteReader()) while (r.Read()) rejected.Add((r.GetInt64(0), r.GetInt64(1)));

        using (var cmd = Cmd(c, "SELECT id, emb FROM faces WHERE person_id IS NULL AND engine=$e ORDER BY quality DESC", ("$e", engine)))
        using (var r = cmd.ExecuteReader()) while (r.Read()) clusterer.AddFace(r.GetInt64(0), Vec(r, 1), rejected);

        foreach (var g in clusterer.Finish(rejected))
        {
            long person = g.Person ?? NewPerson(c, null);
            foreach (var f in g.Faces) Exec(c, "UPDATE faces SET person_id=$p WHERE id=$f", ("$p", person), ("$f", f));
        }
    });

    /// <summary>Other people ordered by how much they look like this one, for the merge list.</summary>
    public List<long> MostSimilar(long person)
    {
        using var c = Open();
        using var cmd = Cmd(c, "SELECT engine FROM faces WHERE person_id=$p LIMIT 1", ("$p", person));
        if (cmd.ExecuteScalar() is not string engine) return [];
        var sums = Sums(c, engine);
        var me = sums[person].Sum;
        return [.. sums.Where(s => s.Key != person).OrderByDescending(s => TensorPrimitives.CosineSimilarity(me, s.Value.Sum)).Select(s => s.Key)];
    }
}
