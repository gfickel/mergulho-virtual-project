using System.Collections;
using System.Threading.Tasks;
using TMPro;
using UnityEngine;
using UnityEngine.Networking;

public class BackendServices : MonoBehaviour
{
    public TMP_Text countText;
    private const string ApiUrl = "https://mergulhovirtual.dev/api/v1/avistamentos/count";

    // Minting an App Check token is sub-second; past this the fetch is hung
    // (Firebase's dependency check not returning), not slow.
    private const float TokenWaitTimeoutSeconds = 10f;

    // Enforced by the transport. Without one a half-open socket never
    // completes and the label never leaves its initial text.
    private const int RequestTimeoutSeconds = 20;

    [System.Serializable]
    private class CountResponse
    {
        public int count;
    }

    void Start()
    {
        if (countText == null)
        {
            Debug.LogError("BackendServices: countText is not assigned!");
            return;
        }

        StartCoroutine(GetCount());
    }

    private IEnumerator GetCount()
    {
        // Fetch an App Check token first. Returns null until the Firebase
        // Unity SDK is installed AND FIREBASE_APPCHECK_ENABLED is defined —
        // see AppCheckTokenProvider.cs. Against a BACKEND_DEBUG=1 backend the
        // missing header is ignored; against the prod backend it would 401.
        Task<string> tokenTask = AppCheckTokenProvider.GetTokenAsync();
        // Bounded: a token fetch that never completes would otherwise park this
        // coroutine for ever. realtime, not Time.time, so a paused or slowed
        // timeScale cannot stretch the deadline.
        float tokenDeadline = Time.realtimeSinceStartup + TokenWaitTimeoutSeconds;
        while (!tokenTask.IsCompleted)
        {
            if (Time.realtimeSinceStartup >= tokenDeadline)
            {
                // No request was made, so this is not an http_fail for Diag.
                const string timedOut = "app check token timed out";
                Debug.LogError($"Error fetching count: {timedOut}");
                countText.text = "Error: " + timedOut;
                yield break;
            }
            yield return null;
        }
        string token = tokenTask.Status == TaskStatus.RanToCompletion ? tokenTask.Result : null;

        using (UnityWebRequest webRequest = UnityWebRequest.Get(ApiUrl))
        {
            if (!string.IsNullOrEmpty(token))
                webRequest.SetRequestHeader("X-Firebase-AppCheck", token);

            webRequest.timeout = RequestTimeoutSeconds;
            yield return webRequest.SendWebRequest();

            if (webRequest.result == UnityWebRequest.Result.ConnectionError ||
                webRequest.result == UnityWebRequest.Result.ProtocolError)
            {
                Debug.LogError($"Error fetching count: {webRequest.error}");
                // Path and status only — never the URL's host, a header or the token.
                Diag.HttpFailure("/api/v1/avistamentos/count", webRequest.responseCode, webRequest.error);
                countText.text = "Error: " + webRequest.error;
            }
            else
            {
                try
                {
                    string jsonResponse = webRequest.downloadHandler.text;
                    CountResponse response = JsonUtility.FromJson<CountResponse>(jsonResponse);

                    if (response != null)
                    {
                        countText.text = "Avistamentos: " + response.count.ToString();
                    }
                    else
                    {
                        Debug.LogError("Failed to parse response.");
                        countText.text = "Error: failed to parse response.";
                    }
                }
                catch (System.Exception e)
                {
                    Debug.LogError($"Exception parsing response: {e.Message}");
                    countText.text = "Error" + e.Message;
                }
            }
        }
    }
}
