namespace ImageViewer.Helpers.Ocr;

/// <summary>
/// 読み込み済みの PP-OCR のエンジン（ONNX Runtime のセッション）を、ウィンドウより長く保持します。
/// 常駐しているときに画像を開き直しても、モデルの読み込みと GPU（VRAM）への転送をやり直さないための仕組みです。
/// エンジンは 1 つのウィンドウだけが使うため、使用中は <see cref="Take"/> で取り出し、使い終わったら <see cref="Put"/> で返します。
/// 無効の間（既定）は何も保持せず、返されたエンジンはその場で解放します。
/// </summary>
public sealed class OcrEngineCache : IDisposable
{
    /// <summary>アプリ全体で共有するキャッシュ。検証では無効のままなので、通常の保存先にも GPU にも触れません。</summary>
    public static OcrEngineCache Shared { get; } = new();

    private readonly Lock gate = new();
    private readonly Dictionary<string, PaddleOcrEngine> engines = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Task> loading = new(StringComparer.OrdinalIgnoreCase);
    private bool enabled;

    /// <summary>エンジンを保持するかどうか。false にすると、保持しているエンジンをすべて解放します。</summary>
    public bool Enabled
    {
        get { lock (gate) return enabled; }
        set
        {
            lock (gate)
            {
                if (enabled == value) return;
                enabled = value;
            }
            if (!value) Clear();
        }
    }

    /// <summary>保持しているエンジンの数。</summary>
    public int Count { get { lock (gate) return engines.Count; } }

    /// <summary>モデルごとの識別子で保持しているエンジンがあるかどうか。</summary>
    public bool Contains(string key) { lock (gate) return engines.ContainsKey(key); }

    /// <summary>保持しているエンジンを取り出します。ない場合は null です。</summary>
    public PaddleOcrEngine? Take(string key)
    {
        lock (gate)
        {
            if (!engines.Remove(key, out var engine)) return null;
            return engine;
        }
    }

    /// <summary>先読み中であれば終わるのを待ってから、保持しているエンジンを取り出します。</summary>
    public async Task<PaddleOcrEngine?> TakeAsync(string key)
    {
        Task? pending;
        lock (gate) loading.TryGetValue(key, out pending);
        if (pending is not null)
        {
            try { await pending; }
            catch (Exception) { /* 先読みに失敗した場合は、呼び出し側が自分で読み込みます。 */ }
        }
        return Take(key);
    }

    /// <summary>
    /// 使い終わったエンジンを預けます。無効のときや、同じモデルのエンジンがすでにあるときは、渡されたエンジンを解放します。
    /// </summary>
    public void Put(string key, PaddleOcrEngine engine)
    {
        lock (gate)
        {
            if (enabled && !engines.ContainsKey(key))
            {
                engines[key] = engine;
                return;
            }
        }
        engine.Dispose();
    }

    /// <summary>モデルを背景で読み込んでおきます。すでに保持している場合や、読み込み中の場合は何もしません。</summary>
    public Task PreloadAsync(string key, Func<PaddleOcrEngine> create)
    {
        lock (gate)
        {
            if (!enabled || engines.ContainsKey(key)) return Task.CompletedTask;
            if (loading.TryGetValue(key, out var running)) return running;
            var task = Task.Run(() =>
            {
                PaddleOcrEngine? engine = null;
                try
                {
                    engine = create();
                    Put(key, engine);
                    engine = null;
                }
                finally
                {
                    engine?.Dispose();
                    lock (gate) loading.Remove(key);
                }
            });
            loading[key] = task;
            return task;
        }
    }

    /// <summary>保持しているエンジンをすべて解放します。</summary>
    public void Clear()
    {
        PaddleOcrEngine[] released;
        lock (gate)
        {
            released = [.. engines.Values];
            engines.Clear();
        }
        foreach (var engine in released) engine.Dispose();
    }

    public void Dispose() => Clear();
}
