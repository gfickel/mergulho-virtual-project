using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading.Tasks;
using NUnit.Framework;
using UnityEngine.TestTools;

/// <summary>
/// Opt-in end-to-end check of <see cref="DiagnosticsUploadJob"/> against a REAL
/// backend process: Unity's multipart encoder on one side, the endpoint's own
/// multipart parsing on the other. Everything else about the job is covered by
/// DiagnosticsTests without a network.
///
/// <para>Does nothing (and passes) unless <c>MV_DIAG_E2E_URL</c> points at a
/// running debug backend, e.g.</para>
/// <code>
///   make backend-debug        (needs the Firestore emulator; or mount only
///                              api.endpoints.diagnostics_api.router under /api/v1
///                              in a three-line FastAPI app with BACKEND_DEBUG=1)
///   MV_DIAG_E2E_URL=http://127.0.0.1:8000/api/v1/diagnostics make ds-test
/// </code>
/// <para>Last run 2026-11-26 against the router-only app: 201, bytes identical.</para>
/// <para>With <c>MV_DIAG_E2E_DIR</c> also set to the backend's
/// <c>local_storage/diagnostics</c> folder, the stored blob is compared byte for
/// byte with what was sent.</para>
/// </summary>
public class DiagnosticsUploadIntegrationTests
{
    string tempDir;

    [SetUp]
    public void SetUp()
    {
        tempDir = Path.Combine(Path.GetTempPath(), "mv-diag-e2e-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
    }

    [TearDown]
    public void TearDown()
    {
        AppCheckTokenProvider.TokenOverride = null;
        try { Directory.Delete(tempDir, recursive: true); } catch { }
    }

    [UnityTest]
    public IEnumerator Upload_AgainstRealBackend_Stores201AndMarksSent()
    {
        string url = Environment.GetEnvironmentVariable("MV_DIAG_E2E_URL");
        if (string.IsNullOrEmpty(url)) yield break;   // opt-in

        // A gzipped part with non-ASCII text, like a real pt-BR session.
        string installId = Guid.NewGuid().ToString("N");
        string sessionId = "20261126T120000Z-e2e" + installId.Substring(0, 3);
        const string name = "part-000.jsonl.gz";
        string path = Path.Combine(tempDir, name);
        byte[] plain = Encoding.UTF8.GetBytes(
            "{\"t\":0.000,\"k\":\"hdr\",\"tester\":\"João\"}\n{\"t\":1.250,\"k\":\"log\",\"lvl\":\"E\",\"msg\":\"não foi\"}\n");
        using (var file = File.Create(path))
        using (var gz = new GZipStream(file, CompressionMode.Compress))
            gz.Write(plain, 0, plain.Length);
        byte[] sent = File.ReadAllBytes(path);

        AppCheckTokenProvider.TokenOverride = _ => Task.FromResult("e2e-token");

        var job = new DiagnosticsUploadJob
        {
            Url = url,
            FilePath = path,
            Name = name,
            InstallId = installId,
            SessionId = sessionId,
            Tester = "João da Praia",
            AppVersion = "0.1.0-e2e",
        };

        JobResult? result = null;
        IEnumerator run = Drive(job.Execute(r => result = r));
        while (run.MoveNext()) yield return null;

        Assert.AreEqual(JobResult.Success, result, "job result (LastError: " + job.LastError + ")");
        Assert.IsTrue(DiagStore.IsSent(path), ".sent marker written");
        Assert.IsTrue(File.Exists(path), "the data file is kept");

        string storeDir = Environment.GetEnvironmentVariable("MV_DIAG_E2E_DIR");
        if (!string.IsNullOrEmpty(storeDir))
        {
            string stored = Path.Combine(storeDir, installId, sessionId, name);
            Assert.IsTrue(File.Exists(stored), "blob at " + stored);
            CollectionAssert.AreEqual(sent, File.ReadAllBytes(stored), "stored bytes equal sent bytes");
        }
    }

    /// <summary>Runs a coroutine and the coroutines it yields, one step per
    /// MoveNext — the EditMode runner only understands <c>yield return null</c>.</summary>
    static IEnumerator Drive(IEnumerator root)
    {
        var stack = new Stack<IEnumerator>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            IEnumerator top = stack.Peek();
            if (!top.MoveNext()) { stack.Pop(); continue; }
            if (top.Current is IEnumerator nested) stack.Push(nested);
            else yield return null;
        }
    }
}
