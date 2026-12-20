// dotnet run                        -> checks grouping, storage and ZIP rules on generated data
// dotnet run -- scan <folder> <out> [fallback]  -> real scan; writes the face crops of every group to <out>
using System.Diagnostics;
using System.IO.Compression;
using FaceGallery.Core;

var models = Path.Combine(AppContext.BaseDirectory, "models");
var temp = Directory.CreateTempSubdirectory("facegallery-test").FullName;

if (args is ["scan", var folder, var output, ..])
{
    var sw = Stopwatch.StartNew();
    using var engine = FaceEngine.Create(models, Console.WriteLine, args.Length > 3);
    Console.WriteLine($"engine {engine.DisplayName} ready in {sw.ElapsedMilliseconds} ms");
    Directory.CreateDirectory(output);
    var db = new Db(Path.Combine(output, "lib.db"));
    var scanner = new Scanner(db, engine, Console.WriteLine);
    folder = Scanner.Canonical(folder);
    for (int pass = 1; pass <= 2; pass++)
    {
        sw.Restart();
        await scanner.ScanAsync(folder, new Progress<ScanProgress>(), default);
        Console.WriteLine($"pass {pass}: {sw.ElapsedMilliseconds} ms");
    }
    var files = db.Files(folder); var faces = db.Faces(folder);
    Console.WriteLine($"files {files.Count} videos {files.Count(f => f.IsVideo)} failed {files.Count(f => f.Status == FileStatus.Failed)} faces {faces.Count} persons {db.Persons().Count} peak {Process.GetCurrentProcess().PeakWorkingSet64 >> 20} MB");
    foreach (var f in files.Where(f => f.IsVideo)) Console.WriteLine($"  {f.Width}x{f.Height} {Format.Duration(f.DurationMs)} {f.Status} faces {faces.Count(x => x.FileId == f.Id)} {Path.GetFileName(f.Path)} {f.Error}");
    foreach (var f in faces) File.WriteAllBytes(Path.Combine(output, $"p{f.PersonId ?? 0:000}_f{f.Id}.jpg"), db.FaceCrop(f.Id)!);
    return 0;
}

int failed = 0;
void Check(string name, bool ok) { Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {name}"); if (!ok) failed++; }

// ---- grouping ----
var rnd = new Random(7);
float[] Noise() { var v = new float[512]; for (int i = 0; i < 512; i++) v[i] = (float)(rnd.NextDouble() + rnd.NextDouble() + rnd.NextDouble() - 1.5); return Unit(v); }
float[] Unit(float[] v) { var n = MathF.Sqrt(v.Sum(x => x * x)); return [.. v.Select(x => x / n)]; }
float[] Like(float[] a, float noise) { var b = Noise(); return Unit([.. a.Select((x, i) => x + noise * b[i])]); }
NewFace Face(float[] e) => new(0, 0, .1f, .1f, 1, null, e, [1]);

var root = Path.Combine(temp, "אלבום [חוף]");
Directory.CreateDirectory(Path.Combine(root, "א")); Directory.CreateDirectory(Path.Combine(root, "ב"));
var db1 = new Db(Path.Combine(temp, "t.db"));
FileRow Row(string rel) { var p = Path.Combine(root, rel); if (!File.Exists(p)) File.WriteAllText(p, rel); var i = new FileInfo(p); return new() { Path = p, Size = i.Length, Mtime = i.LastWriteTimeUtc.Ticks }; }
var names = Enumerable.Range(0, 12).Select(i => $"{(i % 2 == 0 ? "א" : "ב")}\\{i / 2}.jpg").ToArray();
var todo = db1.Sync(root, names.Select(Row));
Check("all new files need analysis", todo.Count == 12);
float[] dana = Noise(), roni = Noise();
// 0-4 Dana, 5-9 Roni, 10 both, 11 a stranger seen once
db1.Save([.. todo.Select((f, i) => new AnalysedFile(f.Id, 10, 10, null, 0, [1], FileStatus.Done, null,
    i < 5 ? [Face(Like(dana, .8f))] : i < 10 ? [Face(Like(roni, .8f))] : i == 10 ? [Face(Like(dana, .8f)), Face(Like(roni, .8f))] : [Face(Noise())]))], "insightface");
db1.Group("insightface", (.42f, .5f));
var fs = db1.Faces(root);
long P(int file, int k = 0) => fs.Where(f => f.FileId == todo[file].Id).ElementAt(k).PersonId ?? 0;
Check("two people found", db1.Persons().Count == 2);
Check("same person, same group", Enumerable.Range(0, 5).All(i => P(i) == P(0)) && Enumerable.Range(5, 5).All(i => P(i) == P(5)) && P(0) != P(5));
Check("shared photo belongs to both, stored once", P(10) == P(0) && P(10, 1) == P(5) && db1.Files(root).Count == 12);
Check("person seen once stays unidentified", P(11) == 0);

db1.Rename(P(0), " דנה ");
var wrong = fs.First(f => f.FileId == todo[1].Id);
db1.Reject([wrong.Id]);
db1.SetLiked([todo[2].Id], true);
db1.Group("insightface", (.42f, .5f));
Check("removed face is not put back", db1.Faces(root).First(f => f.Id == wrong.Id).PersonId is null);
Check("name is trimmed and kept", db1.Persons().Any(p => p.Name == "דנה"));
db1.AssignByName(wrong.Id, "דנה");
Check("assigning by existing name joins that person", db1.Faces(root).First(f => f.Id == wrong.Id).PersonId == P(0));
db1.Merge(P(0), P(5));
Check("merge keeps the name", db1.Persons() is [{ Name: "דנה" }]);

// ---- incremental sync ----
Check("unchanged files are skipped", db1.Sync(root, names.Select(Row)).Count == 0);
Check("vanished file is hidden", db1.Sync(root, names.Where((_, i) => i != 2).Select(Row)).Count == 0 && db1.Files(root).Count == 11);
db1.Sync(root, names.Select(Row));
Check("like survives a file that came back", db1.Files(root).Single(f => f.Id == todo[2].Id).Liked);
Directory.CreateDirectory(root + "2");
Check("sibling folder with a similar name is separate", db1.Files(root[..^1]).Count == 0);

// ---- zip ----
var items = names.Select(n => new ExportItem(Path.Combine(root, n), 10, false, "דנה; רוני")).Append(new(Path.Combine(root, "missing.jpg"), 1, false, "")).ToList();
var before = names.ToDictionary(n => n, n => File.GetLastWriteTimeUtc(Path.Combine(root, n)));
var target = Path.Combine(temp, "יצוא.zip");
var (flat, skipped) = ZipExporter.Export(target, root, items, false, true, null, default);
using (var z = ZipFile.OpenRead(flat))
{
    Check("flat: all files, unique names, report", z.Entries.Count == 13 && z.Entries.Select(e => e.FullName).Distinct().Count() == 13 && z.Entries.All(e => !e.FullName.Contains('/')));
    Check("flat: clash numbered", z.GetEntry("0 (1).jpg") is { } e && new StreamReader(e.Open()).ReadToEnd() == "ב\\0.jpg");
}
Check("unreadable file reported, not fatal", skipped.Count == 1);
var (tree, _) = ZipExporter.Export(target, root, items, true, false, null, default);
Check("existing zip is not overwritten", tree.EndsWith("יצוא (1).zip") && File.Exists(target));
using (var z = ZipFile.OpenRead(tree)) Check("tree: folders kept", z.GetEntry("א/0.jpg") is not null && z.Entries.Count == 12);
using var cts = new CancellationTokenSource(); cts.Cancel();
try { ZipExporter.Export(target, root, items, false, false, null, cts.Token); Check("cancel throws", false); } catch (OperationCanceledException) { }
Check("cancel leaves no partial file", Directory.GetFiles(temp, "*.partial").Length == 0);
Check("sources untouched", names.All(n => File.ReadAllText(Path.Combine(root, n)) == n && File.GetLastWriteTimeUtc(Path.Combine(root, n)) == before[n]));

// ---- engines ----
foreach (var fallback in new[] { false, true }) { using var e = FaceEngine.Create(models, _ => { }, fallback); Check($"engine loads: {e.Name}", e.Name == (fallback ? "sface" : "insightface")); }
var only = Directory.CreateDirectory(Path.Combine(temp, "m")).FullName;
foreach (var m in new[] { "yunet.onnx", "sface.onnx" }) File.Copy(Path.Combine(models, m), Path.Combine(only, m));
using (var e = FaceEngine.Create(only, _ => { })) Check("falls back by itself when InsightFace is missing", e.Name == "sface");

Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
Directory.Delete(temp, true);
Console.WriteLine(failed == 0 ? "ALL PASSED" : $"{failed} FAILED");
return failed;
