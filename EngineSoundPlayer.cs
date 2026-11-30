using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace RpmSynth
{
    [AddComponentMenu("Audio/Engine Sound Player")]
    [RequireComponent(typeof(AudioSource))]
    public sealed class EngineSoundPlayer : MonoBehaviour
    {
        private static readonly List<EngineSoundPlayer> PendingPlayers = new List<EngineSoundPlayer>();
        private static readonly Action<int> RenderPendingPlayer = index => PendingPlayers[index].RenderPreparedBlocks();
        private const int ClipBlocks = 16;

        [SerializeField] private EngineSoundProfile profile;
        [SerializeField, Min(0)] private float rpm = 1000;
        [SerializeField, Range(0, 1)] private float load = 1;
        [SerializeField, Range(0, 1)] private float gain = EngineSoundSynth.DefaultPlaybackGain;
        [SerializeField, Range(0, 1)] private float texture = 0.5f;
        [SerializeField, Range(0, 2)] private float mechanicalDetail = 1f;
        [SerializeField, Range(0, 2)] private float resonantAttacks = 1f;
        // Keep previously serialized instance settings until the profile has a saved trim.
        [SerializeField, HideInInspector]
        private float backgroundTrimDb;
        private AudioSource source;
        private EngineSoundProfile playbackProfile;
        private AudioClip engineClip, previousClip;
        private bool previousLoop;
        private EngineSoundSynth synth;
        private int sampleRate;
        private float[] block;
        private float[][] renderBlocks;
        private int renderCount;
        private float renderRpm, renderLoad, renderGain, renderNoise, renderMechanical, renderAttacks, renderTrim;
        private int playhead, writeHead, queued;

        /// <summary>Sets crankshaft RPM, including speeds outside the recorded profile, and normalized load.</summary>
        public void SetEngineState(float engineRpm, float engineLoad)
        {
            Volatile.Write(ref rpm, engineRpm);
            Volatile.Write(ref load, engineLoad);
        }

        private void OnEnable()
        {
            if (profile == null || profile.MaximumRpm <= profile.MinimumRpm)
                return;
            playbackProfile = profile;
            source = GetComponent<AudioSource>();
            previousClip = source.clip;
            previousLoop = source.loop;
            StartPlayback();
            AudioSettings.OnAudioConfigurationChanged += OnAudioConfigurationChanged;
        }

        private void StartPlayback()
        {
            sampleRate = AudioSettings.outputSampleRate;
            AudioSettings.GetDSPBufferSize(out int blockSize, out _);
            block = new float[blockSize];
            renderBlocks = new float[ClipBlocks - 2][];
            renderBlocks[0] = block;
            synth = playbackProfile.CreateSynth(sampleRate, Volatile.Read(ref rpm), interactive: true);
            engineClip = AudioClip.Create("Engine synthesis", blockSize * ClipBlocks, 1, sampleRate, false);
            playhead = writeHead = queued = 0;
            FillAhead(0);
            source.clip = engineClip;
            source.loop = true;
            source.Play();
        }

        private void Update()
        {
            if (!IsPlayingClip()) return;
            int cursor = source.timeSamples;
            int advanced = (cursor - playhead + engineClip.samples) % engineClip.samples;
            playhead = cursor;
            queued -= advanced;
            if (queued < 0)
            {
                // Leave the mixer one block of room before writing after a stall or seek.
                queued = block.Length;
                writeHead = (cursor + queued) % engineClip.samples;
            }
            PrepareBlocks(Time.unscaledDeltaTime);
            if (renderCount > 0) PendingPlayers.Add(this);
        }

        private void LateUpdate()
        {
            // All players have collected their work in Update. Finish the batch in
            // the same frame and keep every AudioSource and AudioClip call on Unity's thread.
            if (PendingPlayers.Count == 0) return;
            try
            {
                for (int i = PendingPlayers.Count - 1; i >= 0; i--)
                    if (!PendingPlayers[i].IsPlayingClip()) PendingPlayers.RemoveAt(i);
#if !UNITY_WEBGL || UNITY_EDITOR
                if (PendingPlayers.Count >= 3 && Environment.ProcessorCount > 1)
                    Parallel.For(0, PendingPlayers.Count, RenderPendingPlayer);
                else
#endif
                    for (int i = 0; i < PendingPlayers.Count; i++) RenderPendingPlayer(i);

                foreach (var player in PendingPlayers) player.UploadPreparedBlocks();
            }
            finally
            {
                PendingPlayers.Clear();
            }
        }

        private bool IsPlayingClip() => engineClip != null && source.clip == engineClip && source.isPlaying;

        private void FillAhead(float frameSeconds)
        {
            PrepareBlocks(frameSeconds);
            RenderPreparedBlocks();
            UploadPreparedBlocks();
        }

        private void PrepareBlocks(float frameSeconds)
        {
            // Write into the mono clip before Unity applies volume, pitch and spatialization.
            float frames = Mathf.Max(2f * block.Length, frameSeconds * sampleRate);
            int target = Mathf.Clamp(Mathf.CeilToInt((frames + block.Length) * Mathf.Max(1f, source.pitch)),
                block.Length * 3, engineClip.samples - block.Length * 2);
            renderCount = Math.Max(0, (target - queued + block.Length - 1) / block.Length);
            if (renderCount == 0) return;
            renderTrim = playbackProfile != null && playbackProfile.HasSavedBackgroundTrim
                ? playbackProfile.BackgroundTrimDb : backgroundTrimDb;
            renderNoise = playbackProfile != null && playbackProfile.HasSavedNoiseAndVariation
                ? playbackProfile.NoiseAndVariation : Volatile.Read(ref texture);
            renderRpm = Volatile.Read(ref rpm);
            renderLoad = Volatile.Read(ref load);
            renderGain = Volatile.Read(ref gain);
            renderMechanical = Volatile.Read(ref mechanicalDetail);
            renderAttacks = Volatile.Read(ref resonantAttacks);
            for (int i = 1; i < renderCount; i++)
                if (renderBlocks[i] == null) renderBlocks[i] = new float[block.Length];
        }

        private void RenderPreparedBlocks()
        {
            for (int i = 0; i < renderCount; i++)
                synth.Render(renderBlocks[i], renderRpm, renderLoad, renderGain, renderNoise,
                    renderMechanical, renderAttacks, renderTrim);
        }

        private void UploadPreparedBlocks()
        {
            for (int i = 0; i < renderCount; i++)
            {
                engineClip.SetData(renderBlocks[i], writeHead);
                writeHead = (writeHead + block.Length) % engineClip.samples;
                queued += block.Length;
            }
            renderCount = 0;
        }

        private void OnAudioConfigurationChanged(bool deviceWasChanged)
        {
            if (engineClip == null || source.clip != engineClip || playbackProfile == null) return;
            int rate = AudioSettings.outputSampleRate;
            AudioSettings.GetDSPBufferSize(out int blockSize, out _);
            if (rate != sampleRate || blockSize != block.Length)
            {
                PendingPlayers.Remove(this);
                var oldClip = engineClip;
                StartPlayback();
                Destroy(oldClip);
            }
        }

        private void OnDisable()
        {
            PendingPlayers.Remove(this);
            AudioSettings.OnAudioConfigurationChanged -= OnAudioConfigurationChanged;
            synth = null;
            playbackProfile = null;
            renderBlocks = null;
            block = null;
            if (engineClip == null) return;
            if (source != null && source.clip == engineClip)
            {
                source.Stop();
                source.clip = previousClip;
                source.loop = previousLoop;
            }
            Destroy(engineClip);
            engineClip = null;
        }
    }
}
