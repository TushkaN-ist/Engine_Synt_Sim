#if UNITY_EDITOR
using System;
using UnityEngine;

namespace RpmSynth
{
    // Unity can only attach a MonoBehaviour compiled outside the Editor folder.
    // The preview source and this filter exist only in the editor.
    [ExecuteAlways, AddComponentMenu("")]
    public sealed class EnginePreviewFilter : MonoBehaviour
    {
        private volatile Action<float[]> render;
        private volatile Exception failure;
        private float[] mono;

        public Exception Failure => failure;

        public void Initialize(int blockSize, Action<float[]> renderBlock)
        {
            mono = new float[blockSize];
            render = renderBlock;
        }

        private void OnAudioFilterRead(float[] data, int channels)
        {
            // The input clip is silent. Generate only the block requested by the mixer.
            var callback = render;
            if (callback == null) return;
            try
            {
                if (channels == 1)
                {
                    callback(data);
                    return;
                }

                int frames = data.Length / channels;
                if (mono.Length != frames) mono = new float[frames];
                callback(mono);
                // Front left/right only, including on surround devices.
                for (int i = 0, offset = 0; i < frames; i++, offset += channels)
                    data[offset] = data[offset + 1] = mono[i];
            }
            catch (Exception exception)
            {
                Array.Clear(data, 0, data.Length);
                render = null;
                failure = exception;
            }
        }
    }
}
#endif
