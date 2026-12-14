using System;
using UnityEngine;

namespace Ceffy
{
    /// <summary>
    /// Plays the page audio captured from a <see cref="CeffyInstance"/> through this object's AudioSource,
    /// so the browser gets Unity's 3D positioning, rolloff, volume and mixer routing.
    /// Enable <c>Capture Audio</c> on the CeffyInstance before the page starts playing audio.
    /// Put this on its own GameObject with its own AudioSource: the component drives that source's output.
    /// </summary>
    [RequireComponent(typeof(AudioSource))]
    public class CeffyAudioSource : MonoBehaviour
    {
        private const int FifoCapacityFrames = 16384;
        private const int ScratchFrames = 4096;
        private const float PollInterval = 0.25f;

        [SerializeField] private CeffyInstance instance;

        private readonly float[] fifo = new float[FifoCapacityFrames * 2];
        private readonly float[] scratch = new float[ScratchFrames * 2];

        private AudioSource source;
        private AudioClip silentClip;
        private float nextPoll;

        // Written on the main thread, read on the audio thread.
        private volatile int browserId = -1;
        private volatile int sourceRate;
        private volatile int outputRate = 48000;

        // Audio thread only.
        private int lastBrowserId = -1;
        private int fifoFrames;
        private double position;

        private void Awake()
        {
            source = GetComponent<AudioSource>();
            outputRate = AudioSettings.outputSampleRate;
            AudioSettings.OnAudioConfigurationChanged += OnAudioConfigurationChanged;
        }

        private void Start()
        {
            // OnAudioFilterRead only runs while the source is playing, so give it a silent stereo loop to play.
            silentClip = AudioClip.Create("CeffyAudioSilence", 1024, 2, outputRate, false);
            source.clip = silentClip;
            source.loop = true;
            source.playOnAwake = false;
            source.Play();
        }

        private void OnDestroy()
        {
            AudioSettings.OnAudioConfigurationChanged -= OnAudioConfigurationChanged;
            if (silentClip != null) Destroy(silentClip);
        }

        private void Update()
        {
            if (Time.unscaledTime < nextPoll) return;
            nextPoll = Time.unscaledTime + PollInterval;

            int id = instance != null ? instance.AudioBrowserId : -1;
            if (id >= 0 && NativeBridge.Ceffy_AudioGetFormat(id, out int rate, out _) != 0 && rate > 0)
            {
                sourceRate = rate;
                browserId = id;
            }
            else
            {
                browserId = -1;
            }
        }

        private void OnAudioConfigurationChanged(bool deviceWasChanged)
        {
            outputRate = AudioSettings.outputSampleRate;
        }

        // Runs on the audio thread: no Unity object access, no allocations.
        private void OnAudioFilterRead(float[] data, int channels)
        {
            int id = browserId;
            int rate = sourceRate;
            int outRate = outputRate;

            if (id != lastBrowserId)
            {
                lastBrowserId = id;
                fifoFrames = 0;
                position = 0;
            }

            if (id < 0 || rate <= 0 || outRate <= 0)
            {
                Array.Clear(data, 0, data.Length);
                return;
            }

            int outFrames = data.Length / channels;
            double step = rate / (double)outRate;
            int needed = Math.Min((int)(position + outFrames * step) + 2, FifoCapacityFrames);

            while (fifoFrames < needed)
            {
                int want = Math.Min(needed - fifoFrames, ScratchFrames);
                int got = NativeBridge.Ceffy_AudioRead(id, scratch, want);
                if (got <= 0) break;
                Buffer.BlockCopy(scratch, 0, fifo, fifoFrames * 2 * sizeof(float), got * 2 * sizeof(float));
                fifoFrames += got;
            }

            int produced = 0;
            for (; produced < outFrames; produced++)
            {
                int i0 = (int)position;
                if (i0 + 1 >= fifoFrames) break; // underrun: fill the rest with silence

                float f = (float)(position - i0);
                int a = i0 * 2;
                float l = fifo[a] + (fifo[a + 2] - fifo[a]) * f;
                float r = fifo[a + 1] + (fifo[a + 3] - fifo[a + 1]) * f;

                int o = produced * channels;
                if (channels == 1)
                {
                    data[o] = (l + r) * 0.5f;
                }
                else
                {
                    data[o] = l;
                    data[o + 1] = r;
                    for (int c = 2; c < channels; c++) data[o + c] = 0f;
                }

                position += step;
            }

            for (int i = produced * channels; i < data.Length; i++) data[i] = 0f;

            int used = (int)position;
            if (used > 0)
            {
                int remain = Math.Max(0, fifoFrames - used);
                if (remain > 0) Buffer.BlockCopy(fifo, used * 2 * sizeof(float), fifo, 0, remain * 2 * sizeof(float));
                fifoFrames = remain;
                position -= used;
            }
        }
    }
}
