using System.Buffers;
using System.IO;
using System.Numerics.Tensors;
using Microsoft.ML.OnnxRuntime;

namespace FaceGallery.Core;

/// <summary>A face in pixel coordinates of the analysed image. Kps = 5 landmarks (x,y pairs).</summary>
public sealed record Face(float X, float Y, float W, float H, float Score, float[] Kps)
{
    public float[] Embedding = [];
    public float Quality;
}

/// <summary>
/// Detects faces and turns each into a unit vector. InsightFace (buffalo_sc) is used when it loads;
/// otherwise YuNet + SFace. Vectors of different engines are never comparable, hence <see cref="Name"/>.
/// </summary>
public sealed class FaceEngine : IDisposable
{
    const int Det = 640;
    // Where the 5 landmarks land in the 112x112 input both recognisers were trained on.
    static readonly float[] Template = [38.2946f, 51.6963f, 73.5318f, 51.5014f, 56.0252f, 71.7366f, 41.5493f, 92.3655f, 70.7299f, 92.2041f];

    readonly InferenceSession _detector, _recognizer;
    readonly bool _insight;

    public string Name => _insight ? "insightface" : "sface";
    public string DisplayName => _insight ? "InsightFace" : "YuNet + SFace (גיבוי)";
    /// <summary>Cosine needed to join an existing group / for two groups to be joined. Strict on purpose: merging by hand is easy, untangling is not.</summary>
    public (float Join, float Merge) Thresholds => _insight ? (0.38f, 0.45f) : (0.52f, 0.60f);

    FaceEngine(string dir, bool insight)
    {
        _insight = insight;
        // One thread per call: parallelism comes from analysing several files at once, which scales better.
        using var o = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1, LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR };
        _detector = new(Path.Combine(dir, insight ? "det_500m.onnx" : "yunet.onnx"), o);
        _recognizer = new(Path.Combine(dir, insight ? "w600k_mbf.onnx" : "sface.onnx"), o);
        // Prove both models run before committing to this engine.
        var blank = new Pixels(new byte[112 * 112 * 4], 112, 112);
        Detect(blank);
        Embed(blank, new Face(0, 0, 112, 112, 1, Template));
    }

    public static FaceEngine Create(string modelDir, Action<string> log, bool forceFallback = false)
    {
        if (!forceFallback)
            try { return new(modelDir, true); }
            catch (Exception e) { log($"InsightFace did not load, using the fallback engine: {e.Message}"); }
        return new(modelDir, false);
    }

    public List<Face> Analyze(Pixels image)
    {
        var faces = Detect(image);
        foreach (var f in faces) Embed(image, f);
        return faces;
    }

    static float[] Run(InferenceSession s, float[] input, long[] shape, int length, Action<IReadOnlyList<OrtValue>>? read = null)
    {
        using var opts = new RunOptions();
        using var tensor = OrtValue.CreateTensorValueFromMemory(OrtMemoryInfo.DefaultInstance, input.AsMemory(0, length), shape);
        using var res = s.Run(opts, [s.InputNames[0]], [tensor], s.OutputNames);
        if (read is null) return res[0].GetTensorDataAsSpan<float>().ToArray();
        read(res);
        return [];
    }

    List<Face> Detect(Pixels img)
    {
        const int n = Det * Det;
        float scale = Math.Min((float)Det / img.Width, (float)Det / img.Height);
        var buf = ArrayPool<float>.Shared.Rent(n * 3);
        var found = new List<Face>();
        try
        {
            buf.AsSpan(0, n * 3).Fill(_insight ? -127.5f / 128 : 0);
            int w = Math.Min(Det, (int)(img.Width * scale)), h = Math.Min(Det, (int)(img.Height * scale));
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    Sample(img, (x + .5f) / scale - .5f, (y + .5f) / scale - .5f, out float b, out float g, out float r);
                    int i = y * Det + x;
                    if (_insight) { buf[i] = (r - 127.5f) / 128; buf[n + i] = (g - 127.5f) / 128; buf[2 * n + i] = (b - 127.5f) / 128; }
                    else { buf[i] = b; buf[n + i] = g; buf[2 * n + i] = r; }
                }
            Run(_detector, buf, [1, 3, Det, Det], n * 3, o => { if (_insight) DecodeScrfd(o, found); else DecodeYuNet(o, found); });
        }
        finally { ArrayPool<float>.Shared.Return(buf); }

        var result = new List<Face>();
        foreach (var f in Suppress(found))
        {
            var k = new float[10];
            for (int i = 0; i < 10; i++) k[i] = f.Kps[i] / scale;
            float x1 = Math.Clamp(f.X / scale, 0, img.Width), y1 = Math.Clamp(f.Y / scale, 0, img.Height);
            float x2 = Math.Clamp((f.X + f.W) / scale, 0, img.Width), y2 = Math.Clamp((f.Y + f.H) / scale, 0, img.Height);
            if (Math.Min(x2 - x1, y2 - y1) < 24) continue; // too few pixels to tell people apart
            result.Add(new(x1, y1, x2 - x1, y2 - y1, f.Score, k));
        }
        return result;
    }

    static void DecodeScrfd(IReadOnlyList<OrtValue> o, List<Face> found)
    {
        for (int level = 0; level < 3; level++)
        {
            int stride = 8 << level, cols = Det / stride;
            var score = o[level].GetTensorDataAsSpan<float>();
            var box = o[level + 3].GetTensorDataAsSpan<float>();
            var kps = o[level + 6].GetTensorDataAsSpan<float>();
            for (int i = 0; i < score.Length; i++)
            {
                if (score[i] < 0.55f) continue;
                float cx = i / 2 % cols * stride, cy = i / 2 / cols * stride; // two anchors per cell
                float l = box[i * 4] * stride, t = box[i * 4 + 1] * stride, r = box[i * 4 + 2] * stride, b = box[i * 4 + 3] * stride;
                var k = new float[10];
                for (int j = 0; j < 5; j++) { k[j * 2] = cx + kps[i * 10 + j * 2] * stride; k[j * 2 + 1] = cy + kps[i * 10 + j * 2 + 1] * stride; }
                found.Add(new(cx - l, cy - t, l + r, t + b, score[i], k));
            }
        }
    }

    static void DecodeYuNet(IReadOnlyList<OrtValue> o, List<Face> found)
    {
        for (int level = 0; level < 3; level++)
        {
            int stride = 8 << level, cols = Det / stride;
            var cls = o[level].GetTensorDataAsSpan<float>();
            var obj = o[level + 3].GetTensorDataAsSpan<float>();
            var box = o[level + 6].GetTensorDataAsSpan<float>();
            var kps = o[level + 9].GetTensorDataAsSpan<float>();
            for (int i = 0; i < cls.Length; i++)
            {
                float score = MathF.Sqrt(Math.Clamp(cls[i], 0, 1) * Math.Clamp(obj[i], 0, 1));
                if (score < 0.7f) continue;
                int c = i % cols, r = i / cols;
                float w = MathF.Exp(box[i * 4 + 2]) * stride, h = MathF.Exp(box[i * 4 + 3]) * stride;
                float cx = (c + box[i * 4]) * stride, cy = (r + box[i * 4 + 1]) * stride;
                var k = new float[10];
                for (int j = 0; j < 5; j++) { k[j * 2] = (c + kps[i * 10 + j * 2]) * stride; k[j * 2 + 1] = (r + kps[i * 10 + j * 2 + 1]) * stride; }
                found.Add(new(cx - w / 2, cy - h / 2, w, h, score, k));
            }
        }
    }

    static List<Face> Suppress(List<Face> faces)
    {
        faces.Sort((a, b) => b.Score.CompareTo(a.Score));
        var keep = new List<Face>();
        foreach (var f in faces)
            if (!keep.Exists(k => Overlap(k, f) > 0.4f)) keep.Add(f);
        return keep;
    }

    static float Overlap(Face a, Face b)
    {
        float w = Math.Min(a.X + a.W, b.X + b.W) - Math.Max(a.X, b.X), h = Math.Min(a.Y + a.H, b.Y + b.H) - Math.Max(a.Y, b.Y);
        return w <= 0 || h <= 0 ? 0 : w * h / (a.W * a.H + b.W * b.H - w * h);
    }

    void Embed(Pixels img, Face f)
    {
        const int s = 112, n = s * s;
        // Least-squares similarity transform (scale + rotation a,b and shift) from template to image.
        float mx = 0, my = 0, ux = 0, uy = 0;
        for (int i = 0; i < 5; i++) { mx += Template[i * 2]; my += Template[i * 2 + 1]; ux += f.Kps[i * 2]; uy += f.Kps[i * 2 + 1]; }
        mx /= 5; my /= 5; ux /= 5; uy /= 5;
        float a = 0, b = 0, d = 0;
        for (int i = 0; i < 5; i++)
        {
            float tx = Template[i * 2] - mx, ty = Template[i * 2 + 1] - my, px = f.Kps[i * 2] - ux, py = f.Kps[i * 2 + 1] - uy;
            a += tx * px + ty * py; b += tx * py - ty * px; d += tx * tx + ty * ty;
        }
        a /= d; b /= d;

        var buf = new float[n * 3];
        for (int y = 0; y < s; y++)
            for (int x = 0; x < s; x++)
            {
                Sample(img, a * (x - mx) - b * (y - my) + ux, b * (x - mx) + a * (y - my) + uy, out float bl, out float g, out float r);
                int i = y * s + x;
                if (_insight) { buf[i] = r / 127.5f - 1; buf[n + i] = g / 127.5f - 1; buf[2 * n + i] = bl / 127.5f - 1; }
                else { buf[i] = r; buf[n + i] = g; buf[2 * n + i] = bl; }
            }
        var e = Run(_recognizer, buf, [1, 3, s, s], n * 3);
        // Sharp, frontal faces tend to give a longer raw vector, so its length doubles as a quality score.
        f.Quality = TensorPrimitives.Norm(e);
        if (f.Quality > 0) TensorPrimitives.Divide(e, f.Quality, e);
        f.Embedding = e;
    }

    /// <summary>Bilinear sample; black outside the image.</summary>
    static void Sample(Pixels p, float x, float y, out float b, out float g, out float r)
    {
        if (x < -0.5f || y < -0.5f || x > p.Width - .5f || y > p.Height - .5f) { b = g = r = 0; return; }
        x = Math.Clamp(x, 0, p.Width - 1); y = Math.Clamp(y, 0, p.Height - 1);
        int x0 = (int)x, y0 = (int)y, x1 = Math.Min(x0 + 1, p.Width - 1), y1 = Math.Min(y0 + 1, p.Height - 1);
        float fx = x - x0, fy = y - y0;
        float w00 = (1 - fx) * (1 - fy), w10 = fx * (1 - fy), w01 = (1 - fx) * fy, w11 = fx * fy;
        var d = p.Bgra;
        int i00 = (y0 * p.Width + x0) * 4, i10 = (y0 * p.Width + x1) * 4, i01 = (y1 * p.Width + x0) * 4, i11 = (y1 * p.Width + x1) * 4;
        b = d[i00] * w00 + d[i10] * w10 + d[i01] * w01 + d[i11] * w11;
        g = d[i00 + 1] * w00 + d[i10 + 1] * w10 + d[i01 + 1] * w01 + d[i11 + 1] * w11;
        r = d[i00 + 2] * w00 + d[i10 + 2] * w10 + d[i01 + 2] * w01 + d[i11 + 2] * w11;
    }

    public void Dispose() { _detector.Dispose(); _recognizer.Dispose(); }
}
