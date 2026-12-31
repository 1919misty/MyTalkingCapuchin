// VoiceEchoController.cs
// Hold-to-talk pitch shifter.
//   - Hold the button  -> recording starts.
//   - Let go           -> recording stops and plays back pitched UP by pitchUpSemitones,
//                         with the SAME length (no speed change).

using System.Collections;
using UnityEngine;

[RequireComponent(typeof(AudioSource))]
public class VoiceEchoController : MonoBehaviour
{
    [Header("Recording")]
    public int sampleRate = 44100;
    public int maxRecordSeconds = 12;

    [Header("Pitch")]
    [Tooltip("Semitones up on release. 12 = one octave.")]
    [Range(0f, 24f)] public float pitchUpSemitones = 12f;
    [Tooltip("Grain size of the time-preserving pitch shifter (1024 - 4096).")]
    public int grainSize = 2048;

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

    AudioSource source;
    AudioClip rawClip;        // clip filled by Microphone.Start
    AudioClip processedClip;  // pitched clip that gets played
    float[] readBuffer;       // scratch buffer, size of rawClip
    readonly float[] outputBuffer = new float[256];
    float[] hannWindow;

    bool isRecording;
    bool holdActive;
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

    // ---------------- Button API ----------------
    // UI Button -> Event Trigger:
    //   Pointer Down  -> BeginHold
    //   Pointer Up    -> EndHold
    public void BeginHold()
    {
        holdActive = true;
        if (isRecording || IsPlaying) return;
        StartRecording();
    }

    public void EndHold()
    {
        holdActive = false;
        if (isRecording) StopRecordingAndPlay();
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
        {
            if (holdActive) BeginRecording(); // only if they are still holding the button
        }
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
    }

    public void StopRecordingAndPlay()
    {
        if (!isRecording) return;

        int pos = Microphone.GetPosition(null);
        Microphone.End(null);
        isRecording = false;

        if (rawClip == null) return;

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

        // Pitch up, keep the length. No resampling, no speed change.
        if (processedClip != null) Destroy(processedClip);
        processedClip = PitchShiftKeepLength(data, frames, channels, rawClip.frequency, pitchUpSemitones, "VoicePitched");

        source.clip = processedClip;
        source.pitch = 1f;   // important: no speed-up
        source.Play();
    }

    void Update()
    {
        if (isRecording)
        {
            if (rawClip != null && Microphone.GetPosition(null) >= rawClip.samples - 2)
                StopRecordingAndPlay();
            return;
        }

        UpdateLoudnessScale(source.isPlaying);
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

    // Overlap-add (Hann, 50% overlap) pitch shifter.
    // Each grain is read faster (ratio > 1 = higher pitch) but grains are laid down at a
    // fixed hop, so the total duration stays the same as the input.
    AudioClip PitchShiftKeepLength(float[] data, int frames, int channels, int frequency, float semitones, string name)
    {
        if (Mathf.Abs(semitones) < 0.01f)
        {
            AudioClip same = AudioClip.Create(name, frames, channels, frequency, false);
            same.SetData(data, 0);
            return same;
        }

        int grain = Mathf.Clamp(grainSize, 128, Mathf.Max(128, frames / 2));
        grain -= grain % 2;
        int hop = grain / 2;

        if (hannWindow == null || hannWindow.Length != grain)
        {
            hannWindow = new float[grain];
            for (int i = 0; i < grain; i++)
                hannWindow[i] = 0.5f - 0.5f * Mathf.Cos(2f * Mathf.PI * i / grain);
        }

        float ratio = Mathf.Pow(2f, semitones / 12f);
        float[] outData = new float[frames * channels];

        for (int outStart = 0; outStart < frames; outStart += hop)
        {
            float inStart = outStart * ratio;
            for (int k = 0; k < grain; k++)
            {
                int outIdx = outStart + k;
                if (outIdx >= frames) break;

                float srcPos = inStart + k * ratio;
                if (srcPos >= frames - 1) break;

                int i0 = (int)srcPos;
                float t = srcPos - i0;
                float w = hannWindow[k];

                for (int c = 0; c < channels; c++)
                {
                    float a = data[i0 * channels + c];
                    float b = data[(i0 + 1) * channels + c];
                    outData[outIdx * channels + c] += Mathf.Lerp(a, b, t) * w;
                }
            }
        }

        AudioClip clip = AudioClip.Create(name, frames, channels, frequency, false);
        clip.SetData(outData, 0);
        return clip;
    }
}
