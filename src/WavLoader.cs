using System;
using System.IO;
using System.Text;
using UnityEngine;

namespace LifeslideGPWS
{
    /// <summary>
    /// Minimal synchronous RIFF/WAVE loader that builds Unity AudioClips directly
    /// from disk bytes. Avoids UnityWebRequest file:// quirks under Wine/Proton.
    /// Supports PCM 8/16/24/32-bit and IEEE float 32-bit.
    /// </summary>
    public static class WavLoader
    {
        public static AudioClip LoadFromFile(string path, string clipName)
        {
            if (!File.Exists(path))
                return null;

            byte[] data = File.ReadAllBytes(path);
            if (data.Length < 44)
                return null;

            string riff = Encoding.ASCII.GetString(data, 0, 4);
            string wave = Encoding.ASCII.GetString(data, 8, 4);
            if (riff != "RIFF" || wave != "WAVE")
                throw new InvalidDataException("Not a valid RIFF/WAVE file: " + path);

            int pos = 12;
            int audioFormat = 0;
            int channels = 0;
            int sampleRate = 0;
            int bitsPerSample = 0;
            int dataOffset = -1;
            int dataSize = 0;

            while (pos + 8 <= data.Length)
            {
                string chunkId = Encoding.ASCII.GetString(data, pos, 4);
                int chunkSize = BitConverter.ToInt32(data, pos + 4);
                pos += 8;

                if (chunkSize < 0 || pos + chunkSize > data.Length)
                    break;

                if (chunkId == "fmt " && chunkSize >= 16)
                {
                    audioFormat = BitConverter.ToInt16(data, pos);
                    channels = BitConverter.ToInt16(data, pos + 2);
                    sampleRate = BitConverter.ToInt32(data, pos + 4);
                    bitsPerSample = BitConverter.ToInt16(data, pos + 14);
                }
                else if (chunkId == "data")
                {
                    dataOffset = pos;
                    dataSize = chunkSize;
                    break;
                }

                pos += chunkSize;
                if ((chunkSize & 1) != 0)
                    pos++;
            }

            if (channels <= 0 || sampleRate <= 0 || bitsPerSample <= 0 || dataOffset < 0 || dataSize <= 0)
                throw new InvalidDataException("Incomplete WAV chunks in: " + path);

            int bytesPerSample = bitsPerSample / 8;
            if (bytesPerSample <= 0)
                throw new InvalidDataException("Invalid bits per sample in: " + path);

            int totalSamples = dataSize / bytesPerSample;
            int frameCount = totalSamples / channels;
            if (frameCount <= 0)
                return null;

            float[] samples = new float[frameCount * channels];

            if (audioFormat == 1) // PCM integer
            {
                if (bitsPerSample == 8)
                {
                    for (int i = 0; i < samples.Length; i++)
                        samples[i] = (data[dataOffset + i] - 128) / 128f;
                }
                else if (bitsPerSample == 16)
                {
                    for (int i = 0; i < samples.Length; i++)
                    {
                        short s = BitConverter.ToInt16(data, dataOffset + i * 2);
                        samples[i] = s / 32768f;
                    }
                }
                else if (bitsPerSample == 24)
                {
                    for (int i = 0; i < samples.Length; i++)
                    {
                        int idx = dataOffset + i * 3;
                        int val = data[idx] | (data[idx + 1] << 8) | (data[idx + 2] << 16);
                        if ((val & 0x800000) != 0)
                            val |= unchecked((int)0xFF000000);
                        samples[i] = val / 8388608f;
                    }
                }
                else if (bitsPerSample == 32)
                {
                    for (int i = 0; i < samples.Length; i++)
                    {
                        int s = BitConverter.ToInt32(data, dataOffset + i * 4);
                        samples[i] = (float)(s / 2147483648.0);
                    }
                }
                else
                {
                    throw new NotSupportedException("Unsupported PCM bit depth: " + bitsPerSample);
                }
            }
            else if (audioFormat == 3 && bitsPerSample == 32) // IEEE float
            {
                for (int i = 0; i < samples.Length; i++)
                    samples[i] = BitConverter.ToSingle(data, dataOffset + i * 4);
            }
            else
            {
                throw new NotSupportedException(
                    string.Format("Unsupported WAV format={0}, bits={1} in {2}", audioFormat, bitsPerSample, path));
            }

            AudioClip clip = AudioClip.Create(clipName, frameCount, channels, sampleRate, false);
            clip.SetData(samples, 0);
            return clip;
        }
    }
}
