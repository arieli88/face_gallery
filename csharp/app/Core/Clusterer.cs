using System.Numerics.Tensors;

namespace FaceGallery.Core;

/// <summary>
/// Compares each face with one average vector per group instead of with every other face: O(faces x groups), not O(faces²),
/// and new scans extend existing groups. Feed faces best-quality first so averages start out reliable.
/// </summary>
public sealed class Clusterer(float join, float merge)
{
    public sealed class Group(long? person, float[] sum, int count)
    {
        public readonly long? Person = person;
        public readonly float[] Sum = sum;
        public int Count = count;
        public readonly List<long> Faces = [];
        public readonly float[] Unit = Normalize(sum, new float[sum.Length]);

        public void Absorb(float[] v, int n) { TensorPrimitives.Add(Sum, v, Sum); Count += n; Normalize(Sum, Unit); }
        static float[] Normalize(float[] v, float[] into) { TensorPrimitives.Divide(v, Math.Max(TensorPrimitives.Norm(v), 1e-9f), into); return into; }
    }

    readonly List<Group> _groups = [];

    public void AddPerson(long id, float[] sum, int count) => _groups.Add(new(id, sum, count));

    public void AddFace(long face, float[] v, HashSet<(long, long)> rejected)
    {
        Group? best = null; float top = join;
        foreach (var g in _groups)
        {
            float s = TensorPrimitives.Dot(g.Unit, v);
            if (s >= top && !(g.Person is long p && rejected.Contains((face, p)))) { top = s; best = g; }
        }
        if (best is null) _groups.Add(best = new(null, (float[])v.Clone(), 1));
        else best.Absorb(v, 1);
        best.Faces.Add(face);
    }

    /// <summary>Joins new groups that turned out to be the same person; returns groups that gained faces. Lone faces stay unidentified.</summary>
    public IEnumerable<Group> Finish(HashSet<(long, long)> rejected)
    {
        for (bool changed = true; changed;)
        {
            changed = false;
            foreach (var g in _groups.Where(g => g.Person is null).OrderBy(g => g.Count).ToList())
            {
                Group? best = null; float top = merge;
                foreach (var o in _groups)
                {
                    if (o == g) continue;
                    float s = TensorPrimitives.Dot(g.Unit, o.Unit);
                    if (s >= top && !(o.Person is long p && g.Faces.Exists(f => rejected.Contains((f, p))))) { top = s; best = o; }
                }
                if (best is null) continue;
                best.Absorb(g.Sum, g.Count);
                best.Faces.AddRange(g.Faces);
                _groups.Remove(g);
                changed = true;
            }
        }
        return _groups.Where(g => g.Faces.Count > 0 && (g.Person is not null || g.Faces.Count >= 2));
    }
}
