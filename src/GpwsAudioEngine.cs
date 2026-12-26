using System;
using System.Collections.Generic;
using System.IO;
using BepInEx.Logging;
using UnityEngine;

namespace LifeslideGPWS
{
    public enum AlertSeverity
    {
        None = 0,
        Info = 1,
        Caution = 2,
        Warning = 3
    }

    public enum AlertPriority
    {
        None = 0,
        Altitude = 10,
        BankAngle = 20,
        Overspeed = 30,
        DontSink = 35,
        SinkRate = 40,
        Fire = 45,
        Windshear = 50,
        CautionTerrain = 60,
        TooLowTerrain = 65,
        Stall = 75,
        TerrainTerrain = 80,
        PullUp = 100
    }

    public sealed class GpwsAudioEngine
    {
        private readonly Dictionary<string, AudioClip> _clips = new Dictionary<string, AudioClip>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, float> _lastPlayedTime = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        private readonly List<string> _availablePacks = new List<string>();
        private readonly AudioSource _source;
        private readonly ManualLogSource _log;
        private readonly GpwsConfig _config;

        private string _soundsRootDir = string.Empty;
        private AlertPriority _currentPriority = AlertPriority.None;
        private float _activeUntilUnscaled = 0f;

        public string ActiveText { get; private set; }
        public AlertSeverity ActiveSeverity { get; private set; }
        public string ActivePackName { get; private set; }
        public bool ForceMuteAudio { get; set; }
        public IList<string> AvailablePacks { get { return _availablePacks; } }
        public bool IsPlayingClip { get { return _source != null && _source.isPlaying; } }
        public int LoadedClipCount { get { return _clips.Count; } }

        public GpwsAudioEngine(GameObject host, GpwsConfig config, ManualLogSource log)
        {
            _config = config;
            _log = log;
            ActiveText = string.Empty;
            ActiveSeverity = AlertSeverity.None;
            ActivePackName = "default";

            _source = host.AddComponent<AudioSource>();
            _source.playOnAwake = false;
            _source.loop = false;
            _source.spatialBlend = 0f;
            _source.priority = 0;
            _source.bypassEffects = true;
            _source.bypassListenerEffects = true;
            _source.bypassReverbZones = true;
            _source.ignoreListenerPause = config.IgnoreGamePauseForAudio.Value;
            _source.volume = config.MasterVolume.Value;
        }

        public void InitializeSoundsRoot(string soundsRootDir, string preferredPack)
        {
            _soundsRootDir = soundsRootDir;
            DiscoverPacks();

            if (_availablePacks.Count > 0)
            {
                string chosen = preferredPack;
                int idx = FindPackIndex(chosen);
                if (idx < 0)
                {
                    chosen = _availablePacks[0];
                    _log.LogWarning(string.Format(
                        "Requested sound pack '{0}' not found; falling back to '{1}'.",
                        preferredPack, chosen));
                    _config.SoundPack.Value = chosen;
                }
                LoadPack(chosen);
            }
            else
            {
                // Backwards-compatible flat sounds/ folder support
                ActivePackName = "default";
                LoadClipsFromDirectory(soundsRootDir);
            }
        }

        public void DiscoverPacks()
        {
            _availablePacks.Clear();
            if (string.IsNullOrEmpty(_soundsRootDir) || !Directory.Exists(_soundsRootDir))
                return;

            string[] dirs = Directory.GetDirectories(_soundsRootDir);
            Array.Sort(dirs, StringComparer.OrdinalIgnoreCase);
            foreach (string dir in dirs)
            {
                string[] wavs = Directory.GetFiles(dir, "*.wav");
                if (wavs.Length > 0)
                    _availablePacks.Add(Path.GetFileName(dir));
            }
        }

        public bool LoadPack(string packName)
        {
            if (string.IsNullOrEmpty(_soundsRootDir) || string.IsNullOrEmpty(packName))
                return false;

            string packDir = Path.Combine(_soundsRootDir, packName);
            if (!Directory.Exists(packDir))
            {
                _log.LogWarning("GPWS sound pack directory not found: " + packDir);
                return false;
            }

            DisposeClips();
            ActivePackName = packName;
            _config.SoundPack.Value = packName;
            LoadClipsFromDirectory(packDir);
            return _clips.Count > 0;
        }

        public string CycleNextPack()
        {
            DiscoverPacks();
            if (_availablePacks.Count == 0)
                return ActivePackName;

            int idx = FindPackIndex(ActivePackName);
            int nextIdx = (idx + 1) % _availablePacks.Count;
            string nextPack = _availablePacks[nextIdx];
            LoadPack(nextPack);

            string display = FormatPackLabel(nextPack);
            string sampleKey = _clips.ContainsKey("gpws_test")
                ? "gpws_test"
                : (_clips.ContainsKey("minimums") ? "minimums" : "pull_up");
            TryTrigger(sampleKey, "AUDIO: " + display, AlertPriority.PullUp, AlertSeverity.Info, 0f, true);
            _log.LogInfo(string.Format("Switched GPWS sound pack to '{0}' ({1} clips)", nextPack, _clips.Count));
            return nextPack;
        }

        public static string FormatPackLabel(string packName)
        {
            if (string.IsNullOrEmpty(packName))
                return "GPWS";
            return packName.Replace('_', ' ').ToUpperInvariant();
        }

        public static string FormatPackShortTag(string packName)
        {
            if (string.IsNullOrEmpty(packName))
                return "GPWS";
            string lower = packName.ToLowerInvariant();
            if (lower.Contains("a220")) return "A220";
            if (lower.Contains("boeing")) return "BOEING";
            if (lower.Contains("mk8") || lower.Contains("honeywell")) return "MK-VIII";
            if (lower.Contains("synth")) return "SYNTH";
            return packName.Length <= 8 ? packName.ToUpperInvariant() : packName.Substring(0, 8).ToUpperInvariant();
        }

        private int FindPackIndex(string packName)
        {
            if (string.IsNullOrEmpty(packName))
                return -1;
            for (int i = 0; i < _availablePacks.Count; i++)
            {
                if (string.Equals(_availablePacks[i], packName, StringComparison.OrdinalIgnoreCase))
                    return i;
            }
            return -1;
        }

        private void LoadClipsFromDirectory(string soundsDir)
        {
            if (!Directory.Exists(soundsDir))
            {
                _log.LogWarning("GPWS sounds directory not found: " + soundsDir);
                return;
            }

            string[] files = Directory.GetFiles(soundsDir, "*.wav");
            Array.Sort(files, StringComparer.OrdinalIgnoreCase);
            foreach (string file in files)
            {
                string key = Path.GetFileNameWithoutExtension(file);
                try
                {
                    AudioClip clip = WavLoader.LoadFromFile(file, "gpws_" + ActivePackName + "_" + key);
                    if (clip != null)
                        _clips[key] = clip;
                }
                catch (Exception ex)
                {
                    _log.LogWarning("Failed to load WAV '" + file + "': " + ex.Message);
                }
            }

            _log.LogInfo(string.Format("Loaded {0} GPWS sound clip(s) for pack '{1}' from {2}",
                _clips.Count, ActivePackName, soundsDir));
        }

        public bool HasClip(string clipKey)
        {
            return _clips.ContainsKey(clipKey);
        }

        public void Tick()
        {
            float now = Time.unscaledTime;
            _source.ignoreListenerPause = _config.IgnoreGamePauseForAudio.Value;
            _source.volume = (_config.Enabled.Value && !ForceMuteAudio) ? Mathf.Clamp01(_config.MasterVolume.Value) : 0f;

            if (!_source.isPlaying && now >= _activeUntilUnscaled)
            {
                _currentPriority = AlertPriority.None;
                ActiveText = string.Empty;
                ActiveSeverity = AlertSeverity.None;
            }
        }

        public bool TryTrigger(
            string clipKey,
            string displayText,
            AlertPriority priority,
            AlertSeverity severity,
            float cooldownSeconds,
            bool bypassCooldown = false)
        {
            if (!_config.Enabled.Value && !bypassCooldown)
                return false;

            float now = Time.unscaledTime;
            float scaledCooldown = cooldownSeconds * Mathf.Max(0.25f, _config.AlertCooldownMultiplier.Value);

            if (!bypassCooldown)
            {
                float last;
                if (_lastPlayedTime.TryGetValue(clipKey, out last) && (now - last) < scaledCooldown)
                    return false;
            }

            // Priority arbitration: higher priority can interrupt active callout immediately;
            // equal or lower priority waits until the current callout finishes.
            if (_source.isPlaying && priority <= _currentPriority && !bypassCooldown)
                return false;

            AudioClip clip;
            bool hasClip = _clips.TryGetValue(clipKey, out clip);
            if (!hasClip && !bypassCooldown)
            {
                // Still show visual annunciator even if a pack omits an optional clip
                _lastPlayedTime[clipKey] = now;
                _currentPriority = priority;
                ActiveText = displayText;
                ActiveSeverity = severity;
                _activeUntilUnscaled = now + 1.25f;
                return true;
            }

            _lastPlayedTime[clipKey] = now;
            _currentPriority = priority;
            ActiveText = displayText;
            ActiveSeverity = severity;

            if (hasClip && clip != null)
            {
                _source.Stop();
                _source.clip = clip;
                _source.volume = ForceMuteAudio
                    ? 0f
                    : (bypassCooldown
                        ? Mathf.Clamp01(Mathf.Max(0.30f, _config.MasterVolume.Value))
                        : Mathf.Clamp01(_config.MasterVolume.Value));
                _source.Play();
                _activeUntilUnscaled = now + Mathf.Max(0.95f, clip.length + 0.15f);
            }
            else
            {
                _activeUntilUnscaled = now + 1.4f;
            }

            return true;
        }

        public void ResetCooldownsAndStop()
        {
            _lastPlayedTime.Clear();
            _currentPriority = AlertPriority.None;
            ActiveText = string.Empty;
            ActiveSeverity = AlertSeverity.None;
            _activeUntilUnscaled = 0f;
            if (_source != null && _source.isPlaying)
                _source.Stop();
        }

        public void DisposeClips()
        {
            ResetCooldownsAndStop();
            foreach (AudioClip clip in _clips.Values)
            {
                if (clip != null)
                    UnityEngine.Object.Destroy(clip);
            }
            _clips.Clear();
        }
    }
}
