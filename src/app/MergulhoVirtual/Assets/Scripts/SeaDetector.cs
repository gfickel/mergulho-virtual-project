// SeaDetector.cs
// Zero-shot "is the camera pointing at the sea?" detector,
// using a MobileCLIP2-S0 image encoder exported to ONNX
// (tools/sea_detector/export_mobileclip_onnx.py) and precomputed text
// embeddings (tools/sea_detector/precompute_text_embeddings.py).
//
// In this app it is driven by CameraFeedToInference, which calls Classify()
// with the AR camera texture every FRAME_INTERVAL seconds — so it inherits
// the same cadence and the same inferenceEnabled gating as the mobilenet
// classifier. The Update()-driven sourceTexture/webcam path below is kept
// for quick standalone testing (e.g. autoStartWebcam in the editor).
//
// Consume the result: poll IsSeaVisible / SmoothedScore, or wire the
// onSeaDetected / onSeaLost UnityEvents in the Inspector.

using System;
using UnityEngine;
using UnityEngine.Events;
using Unity.InferenceEngine;

public class SeaDetector : MonoBehaviour
{
    [Header("Model")]
    [Tooltip("The exported mobileclip_image_encoder.onnx. If left empty, loads Resources/mobileclip_image_encoder.")]
    public ModelAsset modelAsset;

    [Tooltip("sea_embeddings.json from precompute_text_embeddings.py. If left empty, loads Resources/sea_embeddings.")]
    public TextAsset embeddingsJson;

    [Tooltip("Must match the export resolution (256 for MobileCLIP S0/S1/S2, 224 for B)")]
    public int inputSize = 256;

    public BackendType backend = BackendType.GPUCompute;

    [Header("Input (standalone testing only — in the app CameraFeedToInference drives Classify())")]
    [Tooltip("Optional self-driven source (WebCamTexture, RenderTexture...). Leave empty in the app.")]
    public Texture sourceTexture;

    [Tooltip("For quick testing: grab the device camera automatically")]
    public bool autoStartWebcam = false;

    [Tooltip("Self-driven mode only: run inference every N frames")]
    [Range(1, 120)] public int inferenceInterval = 30;

    [Header("Detection tuning")]
    // Defaults tuned on the repo's Noronha beach photos vs. non-sea images
    // (tools/sea_detector/test_local_images.py): sea scored 0.56-0.99,
    // not-sea 0.01-0.31, so the on/off thresholds sit inside that gap.
    [Tooltip("Exponential smoothing factor per inference (higher = reacts faster)")]
    [Range(0.05f, 1f)] public float smoothing = 0.5f;

    [Tooltip("Score above which 'sea' turns ON")]
    [Range(0f, 1f)] public float onThreshold = 0.5f;

    [Tooltip("Score below which 'sea' turns OFF (hysteresis, must be < onThreshold)")]
    [Range(0f, 1f)] public float offThreshold = 0.35f;

    [Header("Debug")]
    [Tooltip("On startup, classify Resources/sea_selftest.png once and log the result. Expected (from tools/sea_detector, praia_do_sancho 256px): seaScore ~82.6% raw / ~81.5% if GPU linearizes, top3 sea/beach_sand/lake. A very different value means the on-device pipeline diverges from Python. Verified 2026-07-09: device reported 82.7%.")]
    public bool runSelfTest = false;

    [Header("Frame cost")]
    [Tooltip("Run one throw-away classification two frames after Start, i.e. behind the splash. The FIRST classification of an app session pays for the inference engine's own start-up (measured on a Galaxy S25, 2026-12-14: 1.8-3.2 s turning the first texture into a tensor plus 0.2-0.4 s scheduling, against ~3 ms afterwards). Without this it froze the first visit to the AR screen for 2.6-3.6 s; with it the splash stays up 1.5-3 s longer instead.")]
    public bool warmUpOnStart = true;

    [Tooltip("Seconds over which one classification's model layers are scheduled. 0 = the whole model in the frame Classify() is called (the original behavior). Scheduling all 488 layers at once made the GPU hold up rendering: one 67-83 ms frame per classification, i.e. once a second (Galaxy S25, 2026-12-14: 56.8 fps average, against a flat 60.0 with the layers spread over 0.8 s). The cost is latency: a result arrives this much later. Tester builds read an override from sea_spread_seconds.txt in the app's files folder.")]
    public float scheduleSpreadSeconds = 0.8f;

    /// <summary>File in <c>Application.persistentDataPath</c> holding a number
    /// that overrides <see cref="scheduleSpreadSeconds"/>. Tester/development builds only.</summary>
    public const string SpreadFileName = "sea_spread_seconds.txt";

    /// <summary>
    /// How many layers to schedule in a frame that lasted <paramref name="frameSeconds"/>
    /// so that <paramref name="layerCount"/> layers take about
    /// <paramref name="spreadSeconds"/> in total. Time-based on purpose: the GPU
    /// load per second is the same at 30, 60 and 120 fps, and so is the latency.
    /// The frame time is clamped to 1/240-1/20 s so one long or bogus frame
    /// neither schedules the whole model at once nor stalls it. Always at least 1.
    /// </summary>
    public static int LayersForFrame(int layerCount, float frameSeconds, float spreadSeconds)
    {
        if (layerCount <= 0) return 1;
        if (spreadSeconds <= 0f) return layerCount;
        float dt = Mathf.Clamp(frameSeconds, 1f / 240f, 1f / 20f);
        return Mathf.Clamp(Mathf.CeilToInt(layerCount * dt / spreadSeconds), 1, layerCount);
    }

    [Header("Events")]
    public UnityEvent onSeaDetected;
    public UnityEvent onSeaLost;

    // ---- Public state -------------------------------------------------------
    public bool IsSeaVisible { get; private set; }
    public float SmoothedScore { get; private set; }
    public float RawScore { get; private set; }

    // Number of classification results that have landed (self-test excluded).
    // Lets a consumer tell a fresh IsSeaVisible from one left over from earlier.
    public int ClassificationCount { get; private set; }

    // Schedule -> readback-done wall time of the last async inference, so it
    // includes GPU wait and frame granularity (same span the mobilenet
    // classifier used to report). 0 until the first inference completes.
    public double LastInferenceMs { get; private set; }

    // ---- Internals ----------------------------------------------------------
    Worker worker;
    float[][] classEmbeddings;
    bool[] classIsSea;
    string[] classNames;
    float[] logits;
    float logitScale;
    int embeddingDim;
    int frameCounter;
    WebCamTexture webcam;

    Tensor pendingInput;
    Tensor<float> pendingOutput;
    bool inferenceInFlight;
    bool selfTestInFlight;
    bool warmUpInFlight;

    // Incremental scheduling (scheduleSpreadSeconds > 0): the iterator and how far it got.
    System.Collections.IEnumerator scheduleSteps;
    int scheduleFrames;
    System.Diagnostics.Stopwatch inferenceStopwatch;

    [Serializable]
    class ClassEmbedding { public string name; public bool isSea; public float[] embedding; }

    [Serializable]
    class EmbeddingSet { public int dim; public float logitScale; public ClassEmbedding[] classes; }

    void Start()
    {
        if (modelAsset == null)
            modelAsset = Resources.Load<ModelAsset>("mobileclip_image_encoder");
        if (embeddingsJson == null)
            embeddingsJson = Resources.Load<TextAsset>("sea_embeddings");
        if (modelAsset == null || embeddingsJson == null)
        {
            Debug.LogError("[SeaDetector] Missing model or embeddings (looked in Resources/mobileclip_image_encoder + Resources/sea_embeddings). Disabling.");
            enabled = false;
            return;
        }

        // --- load class embeddings ---
        var set = JsonUtility.FromJson<EmbeddingSet>(embeddingsJson.text);
        embeddingDim = set.dim;
        logitScale = set.logitScale;

        int n = set.classes.Length;
        classEmbeddings = new float[n][];
        classIsSea = new bool[n];
        classNames = new string[n];
        logits = new float[n];
        for (int i = 0; i < n; i++)
        {
            classEmbeddings[i] = set.classes[i].embedding;
            classIsSea[i] = set.classes[i].isSea;
            classNames[i] = set.classes[i].name;
        }
        Debug.Log($"[SeaDetector] Loaded {n} class embeddings (dim={embeddingDim}, scale={logitScale:F1})");

        // --- load model ---
        var model = ModelLoader.Load(modelAsset);
        worker = new Worker(model, backend);
        modelLayerCount = model.layers.Count;
        ReadSpreadOverride();

        if (warmUpOnStart && !runSelfTest) StartCoroutine(WarmUpBehindSplash());

        if (runSelfTest)
        {
            var testTexture = Resources.Load<Texture2D>("sea_selftest");
            if (testTexture != null)
            {
                selfTestInFlight = true;
                Classify(testTexture);
            }
            else
            {
                Debug.LogWarning("[SeaDetector] SELF-TEST skipped: Resources/sea_selftest.png not found");
            }
        }

        if (autoStartWebcam && sourceTexture == null)
        {
            webcam = new WebCamTexture();
            webcam.Play();
            sourceTexture = webcam;
        }
    }

    void Update()
    {
        // Finish an in-flight inference without blocking the main thread.
        StepSchedule();

        if (inferenceInFlight && pendingOutput != null && pendingOutput.IsReadbackRequestDone())
        {
            inferenceStopwatch.Stop();
            LastInferenceMs = inferenceStopwatch.Elapsed.TotalMilliseconds;

            float[] imageEmbedding = pendingOutput.DownloadToArray();
            pendingInput.Dispose();
            pendingInput = null;
            pendingOutput = null;
            inferenceInFlight = false;

            if (warmUpInFlight)
            {
                warmUpInFlight = false;   // throw-away run: no score, no log
                if (warmUpTexture != null) Destroy(warmUpTexture);
                warmUpTexture = null;
            }
            else if (selfTestInFlight)
            {
                // Parity check only — must not feed the EMA/hysteresis state.
                selfTestInFlight = false;
                LogSelfTest(imageEmbedding);
            }
            else
            {
                UpdateScore(ComputeSeaProbability(imageEmbedding));
            }
        }

        // Self-driven mode (webcam / manual sourceTexture) — unused in the app,
        // where CameraFeedToInference calls Classify() instead.
        if (sourceTexture != null && ++frameCounter % inferenceInterval == 0)
            Classify(sourceTexture);
    }

    /// <summary>Main-thread milliseconds the last <see cref="Classify"/> spent
    /// turning the texture into a tensor, and scheduling the model.</summary>
    public double LastTensorMs { get; private set; }
    public double LastScheduleMs { get; private set; }

    /// <summary>Schedule sea/not-sea inference on the given texture.
    /// Non-blocking; the score lands in IsSeaVisible / SmoothedScore about
    /// <see cref="scheduleSpreadSeconds"/> later (a few frames later when that
    /// is 0). Ignored if a previous inference is still in flight.</summary>
    public void Classify(Texture texture)
    {
        if (worker == null || texture == null || inferenceInFlight) return;

        // TextureConverter gives RGB floats in [0,1], NCHW — exactly what the
        // exported model expects (normalization is baked into the ONNX graph).
        var transform = new TextureTransform().SetDimensions(inputSize, inputSize, 3);
        var probe = System.Diagnostics.Stopwatch.StartNew();
        Tensor<float> input = TextureConverter.ToTensor(texture, transform);
        LastTensorMs = probe.Elapsed.TotalMilliseconds;

        inferenceStopwatch = System.Diagnostics.Stopwatch.StartNew();
        pendingInput = input;
        inferenceInFlight = true;

        if (scheduleSpreadSeconds > 0f)
        {
            // Spread over the following frames by StepSchedule (Update).
            scheduleSteps = worker.ScheduleIterable(input);
            scheduleFrames = 0;
            pendingOutput = null;
            LastScheduleMs = probe.Elapsed.TotalMilliseconds - LastTensorMs;
            LastScheduleFrames = 0;
            return;
        }

        worker.Schedule(input);

        var output = worker.PeekOutput() as Tensor<float>;
        output.ReadbackRequest();
        LastScheduleMs = probe.Elapsed.TotalMilliseconds - LastTensorMs;
        LastScheduleFrames = 1;

        pendingOutput = output;
    }

    /// <summary>Frames the last classification's scheduling was spread over
    /// (1 = all in the Classify frame).</summary>
    public int LastScheduleFrames { get; private set; }

    int modelLayerCount;

    /// <summary>Advances an incremental schedule by this frame's share of the
    /// layers (<see cref="LayersForFrame"/>); when the last layer is scheduled,
    /// requests the readback.</summary>
    void StepSchedule()
    {
        if (scheduleSteps == null) return;

        var probe = System.Diagnostics.Stopwatch.StartNew();
        scheduleFrames++;
        int steps = LayersForFrame(modelLayerCount, Time.unscaledDeltaTime, scheduleSpreadSeconds);
        bool more = true;
        for (int i = 0; i < steps && more; i++) more = scheduleSteps.MoveNext();
        LastScheduleMs += probe.Elapsed.TotalMilliseconds;
        if (more) return;

        scheduleSteps = null;
        LastScheduleFrames = scheduleFrames;
        var output = worker.PeekOutput() as Tensor<float>;
        output.ReadbackRequest();
        pendingOutput = output;
    }

    Texture2D warmUpTexture;

    /// <summary>
    /// The throw-away first classification (see <see cref="warmUpOnStart"/>).
    /// It blocks the main thread for seconds, so it waits two frames: by then
    /// the splash image is on screen, and a frozen still image is not visible.
    /// </summary>
    System.Collections.IEnumerator WarmUpBehindSplash()
    {
        yield return null;
        yield return null;
        if (worker == null || inferenceInFlight) yield break;

        // Any texture will do: the point is the first ToTensor + Schedule +
        // readback, not the answer. Kept alive until the run completes (Update).
        var probe = System.Diagnostics.Stopwatch.StartNew();
        warmUpTexture = new Texture2D(8, 8, TextureFormat.RGBA32, false);
        float savedSpread = scheduleSpreadSeconds;
        scheduleSpreadSeconds = 0f;  // all at once: nothing but the splash is on screen
        warmUpInFlight = true;
        Classify(warmUpTexture);
        scheduleSpreadSeconds = savedSpread;

        Diag.Event("sea_warmup",
            "tensor_ms", LastTensorMs,
            "schedule_ms", LastScheduleMs,
            "total_ms", probe.Elapsed.TotalMilliseconds,
            "layers", modelLayerCount,
            "spread_s", scheduleSpreadSeconds);
    }

    void ReadSpreadOverride()
    {
        if (!DiagnosticsBuild.Enabled && !Debug.isDebugBuild) return;
        try
        {
            string path = System.IO.Path.Combine(Application.persistentDataPath, SpreadFileName);
            if (!System.IO.File.Exists(path)) return;
            if (float.TryParse(System.IO.File.ReadAllText(path).Trim(), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out float value) && value >= 0f && value <= 10f)
            {
                scheduleSpreadSeconds = value;
                Debug.Log($"[SeaDetector] scheduleSpreadSeconds overridden to {value} by {path}");
            }
        }
        catch (Exception) { }
    }

    void UpdateScore(float rawScore)
    {
        RawScore = rawScore;

        // Exponential moving average -> stable score
        SmoothedScore = Mathf.Lerp(SmoothedScore, RawScore, smoothing);
        ClassificationCount++;

        Debug.Log($"[SeaDetector] raw={RawScore:P0} smoothed={SmoothedScore:P0} top={GetTopClassName()} visible={IsSeaVisible} runtime={LastInferenceMs:F1} ms");

        // Hysteresis so the state doesn't flicker at the boundary
        if (!IsSeaVisible && SmoothedScore >= onThreshold)
        {
            IsSeaVisible = true;
            Debug.Log("[SeaDetector] Sea DETECTED");
            onSeaDetected?.Invoke();
        }
        else if (IsSeaVisible && SmoothedScore <= offThreshold)
        {
            IsSeaVisible = false;
            Debug.Log("[SeaDetector] Sea lost");
            onSeaLost?.Invoke();
        }
    }

    float ComputeSeaProbability(float[] imageEmbedding)
    {
        // Cosine similarity == dot product (both sides are L2-normalized),
        // scaled by CLIP's learned temperature, then softmax over classes.
        int n = classEmbeddings.Length;
        float maxLogit = float.MinValue;
        for (int i = 0; i < n; i++)
        {
            float dot = 0f;
            float[] cls = classEmbeddings[i];
            for (int d = 0; d < embeddingDim; d++) dot += imageEmbedding[d] * cls[d];
            logits[i] = dot * logitScale;
            if (logits[i] > maxLogit) maxLogit = logits[i];
        }

        float sum = 0f;
        for (int i = 0; i < n; i++)
        {
            logits[i] = Mathf.Exp(logits[i] - maxLogit); // stable softmax
            sum += logits[i];
        }

        float seaProb = 0f;
        for (int i = 0; i < n; i++)
        {
            float p = logits[i] / sum;
            if (classIsSea[i]) seaProb += p;
        }
        return seaProb;
    }

    /// <summary>Debug: classify synchronously (blocks on GPU readback) without
    /// touching the smoothed score / detection state. Returns (seaScore, topClass).</summary>
    public (float score, string top) ClassifyBlocking(Texture texture)
    {
        if (worker == null || texture == null || inferenceInFlight || scheduleSteps != null) return (-1f, "(busy)");

        var transform = new TextureTransform().SetDimensions(inputSize, inputSize, 3);
        using Tensor<float> input = TextureConverter.ToTensor(texture, transform);
        worker.Schedule(input);
        var output = worker.PeekOutput() as Tensor<float>;
        using Tensor<float> cpu = output.ReadbackAndClone();
        float score = ComputeSeaProbability(cpu.DownloadToArray());
        return (score, GetTopClassName());
    }

    // Detailed one-shot log to compare the on-device pipeline against the
    // Python reference (tools/sea_detector/test_local_images.py on sea_selftest.png).
    void LogSelfTest(float[] imageEmbedding)
    {
        float seaProb = ComputeSeaProbability(imageEmbedding); // fills logits[] with exp values
        float sum = 0f;
        for (int i = 0; i < logits.Length; i++) sum += logits[i];

        var sb = new System.Text.StringBuilder();
        sb.Append($"[SeaDetector] SELF-TEST seaScore={seaProb:P1} (expected ~82.6% raw / ~81.5% linearized)\n  classes:");
        for (int i = 0; i < logits.Length; i++)
            sb.Append($" {classNames[i]}={logits[i] / sum:P1}");
        sb.Append("\n  embedding[0:8] =");
        for (int d = 0; d < 8 && d < imageEmbedding.Length; d++)
            sb.Append($" {imageEmbedding[d]:F4}");
        sb.Append("\n  (python raw:  0.0723 -0.0193 0.0049 -0.0010 -0.0210 -0.0175 0.0032 -0.0011)");
        sb.Append("\n  (python lin.: 0.0642 -0.0231 0.0048 0.0002 -0.0260 -0.0094 0.0000 -0.0061)");
        Debug.Log(sb.ToString());
    }

    /// <summary>Optional: top class name for debugging overlays.</summary>
    public string GetTopClassName()
    {
        if (logits == null) return "";
        int best = 0;
        for (int i = 1; i < logits.Length; i++)
            if (logits[i] > logits[best]) best = i;
        return classNames[best];
    }

    void OnDestroy()
    {
        pendingInput?.Dispose();
        worker?.Dispose();
        if (webcam != null) webcam.Stop();
    }
}
