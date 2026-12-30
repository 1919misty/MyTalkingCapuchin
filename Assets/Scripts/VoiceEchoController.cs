// VoiceEchoController.cs
// Put this on a GameObject that has (or will get) an AudioSource - e.g. the CAPUCHIN root.
//
// Flow:
//   1. Listens on the microphone while you talk.
//   2. When you stop (silence for silenceHoldSeconds), recording stops.
//   3. The recording is first pitched DOWN by prePitchSemitones (default -3) by offline resampling.
//   4. That clip is played back HIGH pitched (playbackPitchSemitones, default +12 = one octave up).
//   5. While it plays, 'target' is scaled on Y between minScaleY and maxScaleY (1..2) from the loudness.
//
// iOS: the built-in Microphone API works on iOS; Unity adds NSMicrophoneUsageDescription automatically.
//      The first StartRecording() call shows the system microphone permission prompt.

using System.Collections;
using UnityEngine;

[RequireComponent(typeof(AudioSource))]
public class VoiceEchoController : MonoBehaviour
{
    [Header("Recording")]
    public int sampleRate = 44100;
    public int maxRecordSeconds = 12;
    [Tooltip("Automatically stop when the speaker goes quiet.")]
    public bool autoStopOnSilence = true;
    [Tooltip("Input level (dBFS) below which the mic counts as silent.")]
    public float silenceThresholdDb = -40f;
    [Tooltip("How long the speaker must stay quiet before recording stops.")]
    public float silenceHoldSeconds = 0.8f;
    [Tooltip("Never auto-stop before this much time has been recorded.")]
    public float minRecordSeconds = 0.35f;

    [Header("Pitch")]
    [Tooltip("Step 1: offline pitch shift of the recording in semitones (negative = lower).")]
    [Range(-12f, 12f)] public float prePitchSemitones = -3f;
    [Tooltip("Step 2: playback pitch in semitones above the pre-pitched clip. +12 = one octave up.")]
    [Range(0f, 24f)] public float playbackPitchSemitones = 12f;

    [Header("Loudness -> Scale Y")]
    [Tooltip("Object whose localScale.y follows the playback loudness.")]
    public Transform target;
    public float minScaleY = 1f;
    public float maxScaleY = 2f;
    [Tooltip("Playback level (dBFS) mapped to minScaleY.")]
    public float minDb = -45f;
    [Tooltip("Playback level (dBFS) mapped to maxScaleY.")]
    public float maxDb = -6f;
    public float scaleSmoothSpeed = 14f;

    [Header("Flow")]
    public bool recordOnStart = true;
    [Tooltip("After the echo finishes, start listening again automatically.")]
    public bool loopAfterPlayback = true;
#if ENABLE_LEGACY_INPUT_MANAGER
    [Tooltip("Optional desktop test key to force-stop the recording.")]
    public KeyCode manualStopKey = KeyCode.Space;
#endif

    AudioSource source;
    AudioClip rawClip;        // clip filled by Microphone.Start
    AudioClip processedClip;  // pre-pitched clip that gets played
    float[] readBuffer;       // scratch buffer, size of rawClip
    float[] pollBuffer;       // small scratch buffer for level polling
    readonly float[] outputBuffer = new float[256];

    bool isRecording;
    bool hasPlayed;
    int lastSample;
    float lastPollTime;
    float quietTime;
    float currentLoudness;
    Coroutine permissionRoutine;

    public bool IsRecording => isRecording;
    public bool IsPlaying => source != null && source.isPlaying;

    void Awake()
    {
        source = GetComponent<AudioSource>();
        source.playOnAwake = false;
        source.loop = false;
        source.spatialBlend = 0f; // 2D voice
    }

    void Start()
    {
        if (recordOnStart) StartRecording();
    }

    // Call from a UI Button if you prefer manual control.
    public void ToggleRecording()
    {
        if (isRecording) StopRecordingAndPlay();
        else StartRecording();
    }

    public void StartRecording()
    {
        if (isRecording) return;
        if (Microphone.devices.Length == 0)
        {
            Debug.LogWarning("[VoiceEcho] No microphone found.");
            return;
        }
        if (!Application.HasUserAuthorization(UserAuthorization.Microphone))
        {
            if (permissionRoutine == null)
                permissionRoutine = StartCoroutine(RequestMicPermission());
            return;
        }
        BeginRecording();
    }

    IEnumerator RequestMicPermission()
    {
        yield return Application.RequestUserAuthorization(UserAuthorization.Microphone);
        permissionRoutine = null;
        if (Application.HasUserAuthorization(UserAuthorization.Microphone))
            BeginRecording();
        else
            Debug.LogWarning("[VoiceEcho] Microphone permission denied.");
    }

    void BeginRecording()
    {
        source.Stop();
        if (processedClip != null) { Destroy(processedClip); processedClip = null; }
        if (rawClip != null) { Destroy(rawClip); rawClip = null; }

        rawClip = Microphone.Start(null, false, maxRecordSeconds, sampleRate);
        if (rawClip == null)
        {
            Debug.LogError("[VoiceEcho] Microphone.Start failed.");
            return;
        }

        int need = rawClip.samples * rawClip.channels;
        if (readBuffer == null || readBuffer.Length < need) readBuffer = new float[need];

        isRecording = true;
        lastSample = 0;
        lastPollTime = 0f;
        quietTime = 0f;
    }

    public void StopRecordingAndPlay()
    {
        if (!isRecording) return;

        int pos = Microphone.GetPosition(null);
        Microphone.End(null);
        isRecording = false;

        int channels = rawClip.channels;
        int frames = Mathf.Clamp(pos, 0, rawClip.samples);
        if (frames < (int)(sampleRate * 0.1f))
        {
            Debug.LogWarning("[VoiceEcho] Recording too short, ignored.");
            return;
        }

        // Copy the recorded part out of the mic clip.
        rawClip.GetData(readBuffer, 0);
        float[] data = new float[frames * channels];
        System.Array.Copy(readBuffer, 0, data, 0, data.Length);

        // Step 1: pitch down offline (resample slower -> lower + longer).
        processedClip = Resample(data, frames, channels, rawClip.frequency, prePitchSemitones, "VoicePrePitched");

        // Step 2: play back high pitched.
        source.clip = processedClip;
        source.pitch = Mathf.Pow(2f, playbackPitchSemitones / 12f);
        source.Play();
        hasPlayed = true;
    }

    void Update()
    {
        if (isRecording)
        {
#if ENABLE_LEGACY_INPUT_MANAGER
            if (Input.GetKeyDown(manualStopKey)) { StopRecordingAndPlay(); return; }
#endif
            PollRecordingLevel();
            return;
        }

        if (source.isPlaying)
        {
            UpdateLoudnessScale(true);
        }
        else
        {
            UpdateLoudnessScale(false);
            if (hasPlayed && loopAfterPlayback && processedClip != null && permissionRoutine == null)
            {
                hasPlayed = false;
                StartRecording();
            }
        }
    }

    void PollRecordingLevel()
    {
        float now = Time.unscaledTime;
        if (now - lastPollTime < 0.08f) return;
        float dt = lastPollTime <= 0f ? 0.08f : now - lastPollTime;
        lastPollTime = now;

        int pos = Microphone.GetPosition(null);
        if (pos < lastSample) lastSample = 0; // safety if position wraps
        int newFrames = pos - lastSample;
        if (newFrames <= 0) return;

        int channels = rawClip.channels;
        int need = newFrames * channels;
        if (pollBuffer == null || pollBuffer.Length < need) pollBuffer = new float[need];
        rawClip.GetData(pollBuffer, lastSample);
        float sum = 0f;
        for (int i = 0; i < need; i++) sum += pollBuffer[i] * pollBuffer[i];
        float rms = Mathf.Sqrt(sum / Mathf.Max(1, need));
        lastSample = pos;

        float db = rms > 1e-6f ? 20f * Mathf.Log10(rms) : -120f;
        float elapsed = (float)pos / Mathf.Max(1, rawClip.frequency);

        if (db < silenceThresholdDb) quietTime += dt;
        else quietTime = 0f;

        if (autoStopOnSilence && elapsed >= minRecordSeconds && quietTime >= silenceHoldSeconds)
            StopRecordingAndPlay();
        else if (pos >= rawClip.samples - 2)
            StopRecordingAndPlay(); // hit the max length
    }

    void UpdateLoudnessScale(bool playing)
    {
        float target01 = 0f;
        if (playing)
        {
            source.GetOutputData(outputBuffer, 0);
            float sum = 0f;
            for (int i = 0; i < outputBuffer.Length; i++) sum += outputBuffer[i] * outputBuffer[i];
            float rms = Mathf.Sqrt(sum / outputBuffer.Length);
            float db = rms > 1e-6f ? 20f * Mathf.Log10(rms) : -120f;
            target01 = Mathf.Clamp01(Mathf.InverseLerp(minDb, maxDb, db));
        }

        float k = 1f - Mathf.Exp(-scaleSmoothSpeed * Time.deltaTime);
        currentLoudness = Mathf.Lerp(currentLoudness, target01, k);

        if (target != null)
        {
            Vector3 s = target.localScale;
            s.y = Mathf.Lerp(minScaleY, maxScaleY, currentLoudness);
            target.localScale = s;
        }
    }

    // Linear-interpolated resample. ratio > 1 reads faster (higher + shorter), ratio < 1 slower (lower + longer).
    static AudioClip Resample(float[] data, int frames, int channels, int frequency, float semitones, string name)
    {
        float ratio = Mathf.Pow(2f, semitones / 12f);
        int outFrames = Mathf.Max(1, Mathf.CeilToInt(frames / ratio));
        float[] outData = new float[outFrames * channels];

        for (int i = 0; i < outFrames; i++)
        {
            float srcPos = i * ratio;
            int i0 = Mathf.Min((int)srcPos, frames - 1);
            int i1 = Mathf.Min(i0 + 1, frames - 1);
            float t = Mathf.Clamp01(srcPos - i0);
            for (int c = 0; c < channels; c++)
                outData[i * channels + c] = Mathf.Lerp(data[i0 * channels + c], data[i1 * channels + c], t);
        }

        AudioClip clip = AudioClip.Create(name, outFrames, channels, frequency, false);
        clip.SetData(outData, 0);
        return clip;
    }
}
