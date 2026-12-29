using System;
using System.IO;
using System.Reflection;
using BepInEx;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace LifeslideGPWS
{
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    public sealed class LifeslideGpwsPlugin : BaseUnityPlugin
    {
        public const string PluginGuid = "com.lifeslide.gpws";
        public const string PluginName = "Lifeslide GPWS";
        public const string PluginVersion = "2.2.0";

        private GpwsConfig _config;
        private GpwsAudioEngine _audio;
        private GpwsEvaluator _evaluator;
        private AutopilotController _autopilot;
        private AutopilotVisualizer _visualizer;

        private GameSession _session;
        private PlayerController _player;
        private float _searchTimer = 0f;
        private float _logTimer = 0f;
        private bool _wasActiveFlight = false;

        // Toast annunciator for AP / Viz toggles when no GPWS alert is active
        private string _toastText = string.Empty;
        private float _toastUntil = 0f;

        // Automated zero-intervention test harness (only active when LIFESLIDE_GPWS_AUTOTEST=1)
        private bool _autoTestActive = false;
        private string _autoTestTargetLevel = string.Empty;
        private bool _autoTestCampaignMode = false;
        private int _autoTestCampaignGoalIdx = 8;
        private int _autoTestLevelsCleared = 0;
        private int _autoTestStartLevelIdx = -1;
        private string _autoTestStartLevelTitle = string.Empty;
        private bool _autoTestTriggeredLoad = false;
        private bool _autoTestFlightStarted = false;
        private bool _autoTestCompletedLevel = false;
        private float _autoTestStartTime = 0f;
        private float _autoTestFlightTime = 0f;
        private float _autoTestLogTimer = 0f;
        private float _autoTestMinSpeed = 999f;
        private float _autoTestMaxAbsBank = 0f;
        private float _autoTestMaxStall = 0f;
        private float _autoTestMinAgl = 999f;
        private float _autoTestSumCmdX = 0f;
        private int _autoTestSamples = 0;
        private int _autoTestDeaths = 0;
        private int _autoTestStallSamples = 0;
        private int _autoTestAvoidSamples = 0;
        private int _autoTestHazardAvoidSamples = 0;
        private int _autoTestEscapeSamples = 0;
        private int _autoTestDamageEvents = 0;
        private float _autoTestTotalDamage = 0f;
        private int _autoTestMaxTimeGems = 0;
        private int _autoTestMaxPowerupsUsed = 0;
        private PlayerVitality _autoTestVitality = null;
        private PlayerController _autoTestColPlayer = null;
        private PlayerPowerups _autoTestPowerups = null;
        private bool _autoTestQuitSent = false;

        // Cached IMGUI assets (zero per-frame allocations)
        private Texture2D _bgTex;
        private Texture2D _warnTex;
        private Texture2D _cautionTex;
        private Texture2D _infoTex;
        private GUIStyle _labelStyle;
        private GUIStyle _alertStyle;
        private bool _stylesReady = false;

        private void Awake()
        {
            _config = new GpwsConfig(Config);
            _audio = new GpwsAudioEngine(gameObject, _config, Logger);
            _evaluator = new GpwsEvaluator(_config, _audio);
            _autopilot = new AutopilotController(_config);
            _visualizer = new AutopilotVisualizer();

            string pluginDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
            string soundsDir = Path.Combine(pluginDir, "sounds");
            _audio.InitializeSoundsRoot(soundsDir, _config.SoundPack.Value);

            SceneManager.sceneLoaded += OnSceneLoaded;

            string autoTestEnv = System.Environment.GetEnvironmentVariable("LIFESLIDE_GPWS_AUTOTEST");
            if (autoTestEnv == "1")
            {
                _autoTestActive = true;
                _autoTestTargetLevel = System.Environment.GetEnvironmentVariable("LIFESLIDE_GPWS_AUTOTEST_LEVEL") ?? string.Empty;
                if (string.Equals(_autoTestTargetLevel, "CAMPAIGN8", StringComparison.OrdinalIgnoreCase))
                {
                    _autoTestCampaignMode = true;
                    _autoTestCampaignGoalIdx = 8;
                    _autoTestTargetLevel = "0";
                }
                else if (_autoTestTargetLevel.StartsWith("CAMPAIGN", StringComparison.OrdinalIgnoreCase))
                {
                    string[] parts = _autoTestTargetLevel.Substring(8).Split('-');
                    int sIdx, gIdx;
                    if (parts.Length == 2 && int.TryParse(parts[0], out sIdx) && int.TryParse(parts[1], out gIdx))
                    {
                        _autoTestCampaignMode = true;
                        _autoTestCampaignGoalIdx = gIdx;
                        _autoTestTargetLevel = sIdx.ToString();
                    }
                }
                _autoTestStartTime = Time.unscaledTime;
                _audio.ForceMuteAudio = true; // silence speaker in memory only (NEVER alters user cfg!)
                Logger.LogInfo(string.Format("AUTOTEST: Enabled (targetLevel='{0}', campaign={1}, goalIdx={2})", _autoTestTargetLevel, _autoTestCampaignMode, _autoTestCampaignGoalIdx));
            }

            Logger.LogInfo(string.Format(
                "{0} v{1} initialized (pack='{2}', {3} clips). Hotkeys: Viz={4}, AP={5}, Mute={6}, HUD={7}, Test={8}, Pack={9}",
                PluginName, PluginVersion, _audio.ActivePackName, _audio.LoadedClipCount,
                _config.AutopilotVizKey.Value, _config.AutopilotToggleKey.Value,
                _config.MuteKey.Value, _config.HudToggleKey.Value,
                _config.TestKey.Value, _config.CyclePackKey.Value));
        }

        private void OnDestroy()
        {
            SceneManager.sceneLoaded -= OnSceneLoaded;
            UnhookAutoTestVitality();
            if (_autopilot != null)
                _autopilot.Detach();
            if (_audio != null)
                _audio.DisposeClips();
            if (_visualizer != null)
                _visualizer.Dispose();
            if (_bgTex != null) Destroy(_bgTex);
            if (_warnTex != null) Destroy(_warnTex);
            if (_cautionTex != null) Destroy(_cautionTex);
            if (_infoTex != null) Destroy(_infoTex);
        }

        private void OnSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            UnhookAutoTestVitality();
            _session = null;
            _player = null;
            _wasActiveFlight = false;
            _searchTimer = 0f;
            _autopilot.Detach();
            _autopilot.Reset();
            _audio.ResetCooldownsAndStop();
            _evaluator.Reset();
        }

        private void Update()
        {
            HandleHotkeys();
            _audio.Tick();
            if (_autoTestActive)
                UpdateAutoTest();
        }

        private void OnAutoTestDamage(float dmg)
        {
            _autoTestDamageEvents++;
            _autoTestTotalDamage += dmg;
            if (dmg >= 0.05f || (_autoTestDamageEvents % 25) == 0)
            {
                Logger.LogInfo(string.Format("AUTOTEST DAMAGE: +{0:F1} (events={1}, total={2:F1}, t={3:F2}s)",
                    dmg, _autoTestDamageEvents, _autoTestTotalDamage, _autoTestFlightTime));
            }
        }

        private void OnAutoTestCollision(PlayerCollision col)
        {
            if (col == null) return;
            int maskVal = (_player != null) ? _player.collisionMask.value : 0;
            string hitInfo = "";
            try
            {
                Collider[] cols = Physics.OverlapSphere(col.contact, 1.5f, ~0, QueryTriggerInteraction.Collide);
                for (int i = 0; i < cols.Length && i < 4; i++)
                {
                    Collider c = cols[i];
                    if (c == null) continue;
                    bool inMask = ((1 << c.gameObject.layer) & maskVal) != 0;
                    hitInfo += string.Format(" [{0} L={1} trg={2} inM={3}]", c.name, c.gameObject.layer, c.isTrigger ? 1 : 0, inMask ? 1 : 0);
                }
            }
            catch { }
            Logger.LogInfo(string.Format("AUTOTEST COLLISION: '{0}' norm={1} at t={2:F2}s pos={3} mask={4}{5}",
                col.name ?? "?", col.normal.ToString("F2"), _autoTestFlightTime,
                (_player != null && _player.trs != null) ? _player.trs.position.ToString("F1") : "?",
                maskVal, hitInfo));
        }

        private void OnAutoTestPowerupCollect(Powerup p)
        {
            Logger.LogInfo("AUTOTEST POWERUP COLLECTED: " + (p != null ? p.type.ToString() : "null") + " at t=" + _autoTestFlightTime.ToString("F2") + "s");
        }

        private void OnAutoTestPowerupUse(Powerup p)
        {
            Logger.LogInfo("AUTOTEST POWERUP USED: " + (p != null ? p.type.ToString() : "null") + " at t=" + _autoTestFlightTime.ToString("F2") + "s");
        }

        private void UnhookAutoTestVitality()
        {
            if (_autoTestPowerups != null)
            {
                _autoTestPowerups.onCollectPowerup -= OnAutoTestPowerupCollect;
                _autoTestPowerups.onUsePowerup -= OnAutoTestPowerupUse;
                _autoTestPowerups = null;
            }
            if (_autoTestVitality != null)
            {
                _autoTestVitality.onDamage -= OnAutoTestDamage;
                _autoTestVitality = null;
            }
            if (_autoTestColPlayer != null)
            {
                _autoTestColPlayer.onPlayerCollision -= OnAutoTestCollision;
                _autoTestColPlayer = null;
            }
        }

        private void UpdateAutoTest()
        {
            if (_autoTestQuitSent) return;

            float elapsed = Time.unscaledTime - _autoTestStartTime;
            float maxElapsed = _autoTestCampaignMode ? 1200f : 260f;
            if (elapsed > maxElapsed)
            {
                FinishAutoTest("TIMEOUT");
                return;
            }

            if (!_autoTestTriggeredLoad && elapsed >= 3.5f)
            {
                HomeScreenController hsc = FindObjectOfType<HomeScreenController>();
                if (hsc != null)
                {
                    _autoTestTriggeredLoad = true;
                    if (!string.IsNullOrEmpty(_autoTestTargetLevel))
                        SelectTargetLevelInMemory(hsc, _autoTestTargetLevel);
                    Logger.LogInfo("AUTOTEST: Calling HomeScreenController.LoadStory() at t=" + elapsed.ToString("F1") + "s");
                    hsc.LoadStory();
                }
                else if (_session != null)
                {
                    _autoTestTriggeredLoad = true;
                }
            }

            if (_wasActiveFlight)
            {
                // Detect level completion!
                int curLvlIdx = (_session != null) ? _session.currentLevelIndex : -1;
                string curLvlTitle = (_session != null && _session.currentLevel != null) ? _session.currentLevel.title : "";

                if (!_autoTestFlightStarted)
                {
                    if (_autoTestCampaignMode && _autoTestStartLevelIdx >= 0 && curLvlIdx > _autoTestStartLevelIdx)
                    {
                        _autoTestLevelsCleared++;
                        Logger.LogInfo(string.Format(
                            "AUTOTEST: LEVEL COMPLETED (post-load)!! [{0}] '{1}' -> [{2}] '{3}' (cleared={4}, gems={5}, pwr={6}, dmg={7:F1})",
                            _autoTestStartLevelIdx, _autoTestStartLevelTitle, curLvlIdx, curLvlTitle,
                            _autoTestLevelsCleared, _autoTestMaxTimeGems, _autoTestMaxPowerupsUsed, _autoTestTotalDamage));
                        if (curLvlIdx >= _autoTestCampaignGoalIdx)
                        {
                            _autoTestCompletedLevel = true;
                            FinishAutoTest("CAMPAIGN_8_COMPLETED");
                            return;
                        }
                        _autoTestMaxTimeGems = 0;
                        _autoTestMaxPowerupsUsed = 0;
                        _autoTestDamageEvents = 0;
                        _autoTestTotalDamage = 0f;
                    }
                    _autoTestFlightStarted = true;
                    _autoTestStartLevelIdx = curLvlIdx;
                    _autoTestStartLevelTitle = curLvlTitle;
                    _autoTestFlightTime = 0f;
                    _autoTestLogTimer = 0f;
                    _autopilot.ResetOverrideCalls();
                    if (_player != null)
                    {
                        UnhookAutoTestVitality();
                        _autoTestVitality = _player.GetComponentInChildren<PlayerVitality>();
                        if (_autoTestVitality != null)
                            _autoTestVitality.onDamage += OnAutoTestDamage;
                        _autoTestColPlayer = _player;
                        _autoTestColPlayer.onPlayerCollision += OnAutoTestCollision;
                        _autoTestPowerups = _player.GetComponentInChildren<PlayerPowerups>();
                        if (_autoTestPowerups != null)
                        {
                            _autoTestPowerups.onCollectPowerup += OnAutoTestPowerupCollect;
                            _autoTestPowerups.onUsePowerup += OnAutoTestPowerupUse;
                        }
                        PlayerTutorials pt = _player.GetComponentInChildren<PlayerTutorials>();
                        if (pt != null) pt.enabled = false;
                    }
                    string planeName = (_player != null && _player.definition != null) ? _player.definition.name : "?";
                    float pMaxSpd = (_player != null && _player.stats != null) ? _player.stats.maxSpeed : -1f;
                    Logger.LogInfo(string.Format("AUTOTEST: Flight started on level [{0}] '{1}'! plane='{2}' maxSpd={3:F1}", curLvlIdx, curLvlTitle, planeName, pMaxSpd));
                }
                else if (_autoTestStartLevelIdx >= 0 && curLvlIdx > _autoTestStartLevelIdx)
                {
                    _autoTestLevelsCleared++;
                    Logger.LogInfo(string.Format(
                        "AUTOTEST: LEVEL COMPLETED!! [{0}] '{1}' -> [{2}] '{3}' at t={4:F2}s (cleared={5}, gems={6}, pwr={7}, dmg={8:F1})",
                        _autoTestStartLevelIdx, _autoTestStartLevelTitle, curLvlIdx, curLvlTitle,
                        _autoTestFlightTime, _autoTestLevelsCleared, _autoTestMaxTimeGems, _autoTestMaxPowerupsUsed, _autoTestTotalDamage));
                    if (_autoTestCampaignMode && curLvlIdx < _autoTestCampaignGoalIdx)
                    {
                        _autoTestStartLevelIdx = curLvlIdx;
                        _autoTestStartLevelTitle = curLvlTitle;
                        _autoTestFlightTime = 0f;
                        _autoTestLogTimer = 0f;
                        _autoTestDeaths = 0;
                        _autoTestMaxTimeGems = 0;
                        _autoTestMaxPowerupsUsed = 0;
                        _autoTestDamageEvents = 0;
                        _autoTestTotalDamage = 0f;
                        _autoTestMinSpeed = 999f;
                        _autoTestMinAgl = 999f;
                        _autoTestMaxAbsBank = 0f;
                        _autoTestMaxStall = 0f;
                        _autopilot.Reset();
                        return;
                    }
                    _autoTestCompletedLevel = true;
                    FinishAutoTest(_autoTestCampaignMode ? "CAMPAIGN_8_COMPLETED" : "LEVEL_COMPLETED");
                    return;
                }

                _autoTestFlightTime += Time.unscaledDeltaTime;
                _autoTestLogTimer += Time.unscaledDeltaTime;
                if (_autoTestLogTimer >= 0.6f)
                {
                    _autoTestLogTimer = 0f;
                    FlightTelemetry t = _evaluator.Current;
                    AutopilotPlan ap = _autopilot.Plan;
                    if (t.Valid && ap.Valid)
                    {
                        _autoTestSamples++;
                        _autoTestMinSpeed = Mathf.Min(_autoTestMinSpeed, t.SpeedUnits);
                        _autoTestMaxAbsBank = Mathf.Max(_autoTestMaxAbsBank, Mathf.Abs(t.BankDeg));
                        _autoTestMaxStall = Mathf.Max(_autoTestMaxStall, t.StallCoef);
                        if (t.HasGroundBelow)
                            _autoTestMinAgl = Mathf.Min(_autoTestMinAgl, t.AglUnits);
                        _autoTestSumCmdX += ap.CommandSteer.x;
                        _autoTestMaxTimeGems = Mathf.Max(_autoTestMaxTimeGems, ap.TimeGemsCollected);
                        _autoTestMaxPowerupsUsed = Mathf.Max(_autoTestMaxPowerupsUsed, ap.PowerupsUsed);
                        if (t.StallCoef >= 0.45f) _autoTestStallSamples++;
                        if (ap.State == AutopilotState.Avoid) _autoTestAvoidSamples++;
                        if (ap.State == AutopilotState.AvoidHazard) _autoTestHazardAvoidSamples++;
                        if (ap.State == AutopilotState.Escape) _autoTestEscapeSamples++;

                        float cL = 0f, cC = 0f, cR = 0f, cTop = 0f, cBot = 0f;
                        int nL = 0, nC = 0, nR = 0, nT = 0, nB = 0;
                        for (int i = 0; i < ap.RayCount; i++)
                        {
                            PlannerRaySample rs = ap.Rays[i];
                            if (rs.Col <= 1) { cL += rs.RawClearance; nL++; }
                            else if (rs.Col >= 5) { cR += rs.RawClearance; nR++; }
                            else { cC += rs.RawClearance; nC++; }
                            if (rs.Row == 0) { cTop += rs.RawClearance; nT++; }
                            if (rs.Row == AutopilotController.GridRows - 1) { cBot += rs.RawClearance; nB++; }
                        }
                        if (nL > 0) cL /= nL; if (nC > 0) cC /= nC; if (nR > 0) cR /= nR;
                        if (nT > 0) cTop /= nT; if (nB > 0) cBot /= nB;
                        PlannerRaySample br = (ap.BestIndex >= 0 && ap.BestIndex < ap.RayCount) ? ap.Rays[ap.BestIndex] : default(PlannerRaySample);

                        PlayerProgress pp = _player != null ? _player.GetComponentInChildren<PlayerProgress>() : null;
                        float prog = (pp != null) ? (pp.progress * 100f) : -1f;
                        string pStr = ap.HasTargetPowerup ? string.Format("({0}@{1:F0}u d={2} pw=({3:F0},c={4:F1}s,w={5},hz={6:F0}))", ap.TargetPowerupLabel, ap.TargetPowerupDist, (ap.TargetPowerupPos - ap.PlanePos).ToString("F0"), _autopilot.MpcLastPwrPlanInfo.x, _autopilot.MpcLastPwrPlanInfo.y, _autopilot.MpcLastPwrWill, _autopilot.MpcLastPwrPlanInfo.z) : (!string.IsNullOrEmpty(ap.HeldPowerupLabel) ? ("[" + ap.HeldPowerupLabel + "]") : "");
                        if (ap.UseMpc && ap.MpcPlanCount > 0)
                        {
                            string r2 = "";
                            string gInfo = "";
                            if (ap.MpcPlans != null)
                            {
                                if (ap.MpcRankedIndices != null && ap.MpcPlanCount >= 2)
                                {
                                    MpcPlanResult s1 = ap.MpcPlans[ap.MpcRankedIndices[1]];
                                    r2 = string.Format(" r2={0}({1:F0},c={2:F1}s)", s1.Name, s1.TotalScore, s1.CrashTime);
                                }
                                for (int mi = 0; mi < ap.MpcPlanCount; mi++)
                                {
                                    if (ap.MpcPlans[mi].Name == "GEM-RUN")
                                    {
                                        MpcPlanResult gm = ap.MpcPlans[mi];
                                        gInfo += string.Format(" gm=({0:F0},c={1:F1},g={2},hz={3:F0})", gm.TotalScore, gm.CrashTime, gm.GemsPredicted, gm.HazardPenalty);
                                    }
                                    else if (ap.MpcPlans[mi].Name == "GEM-CLU")
                                    {
                                        MpcPlanResult gc = ap.MpcPlans[mi];
                                        gInfo += string.Format(" gc=({0:F0},c={1:F1},g={2},hz={3:F0})", gc.TotalScore, gc.CrashTime, gc.GemsPredicted, gc.HazardPenalty);
                                    }
                                }
                            }
                            MpcPlanResult bw = (ap.MpcPlans != null && ap.MpcBestIndex >= 0 && ap.MpcBestIndex < ap.MpcPlanCount)
                                ? ap.MpcPlans[ap.MpcBestIndex] : default(MpcPlanResult);
                            string hpInfo = ap.HoopCount > 0 ? string.Format(" hp={0}(p={1},d={2:F0})", ap.HoopCount, bw.HoopsPredicted, bw.MinHoopDist) : "";
                            Logger.LogInfo(string.Format(
                                "AUTOTEST t={0:F1}s prog={1:F0}% st={2} tm={3:F0}s spd={4:F1} agl={5:F1}u p={6:F0} b={7:F0} lat={8:F0} mpc={9}({10:F0} c={11:F1}s g={12} w={13} av={14:F0} end={15:F0} p={16:F0}u hz={17:F0}){18}{29} ms={30:F1} cmd=({19:F2},{20:F2}) haz={21}({22:F0}u) g={23}/{24} pu={25}/{26}{27}{31} pos={28}",
                                _autoTestFlightTime, prog, ap.State,
                                ap.HasTimeController ? ap.RemainingTime : -1f,
                                t.SpeedUnits, t.HasGroundBelow ? t.AglUnits : -1f,
                                t.PitchDeg, t.BankDeg, ap.LateralOffset,
                                ap.MpcBestName ?? "?", ap.BestScore, bw.CrashTime,
                                bw.GemsPredicted, bw.CollectedWill ? 1 : 0,
                                bw.AvgSpeed, bw.EndSpeed, bw.ProgressUnits, bw.HazardPenalty, r2,
                                ap.CommandSteer.x, ap.CommandSteer.y,
                                ap.HazardCount, ap.NearestHazardDist < 900f ? ap.NearestHazardDist : -1f,
                                ap.TotalTimeGemsAhead, ap.TimeGemsCollected,
                                ap.PowerupCount, ap.PowerupsUsed, pStr,
                                ap.PlanePos.ToString("F0"), gInfo, _autopilot.MpcLastReplanMs, hpInfo));
                        }
                        else
                        {
                            Logger.LogInfo(string.Format(
                                "AUTOTEST t={0:F1}s prog={1:F0}% st={2} tm={3:F0}s spd={4:F1} agl={5:F1}u p={6:F0} b={7:F0} lat={8:F0} clrLCR=({9:F2}/{10:F2}/{11:F2}) TB=({12:F2}/{13:F2}) best=({14},{15} y={16:F0} p={17:F0} c={18:F2}) cmd=({19:F2},{20:F2}) haz={21}({22:F0}u) g={23}/{24} pu={25}/{26}{27} pos={28} ct={29}",
                                _autoTestFlightTime, prog, ap.State,
                                ap.HasTimeController ? ap.RemainingTime : -1f,
                                t.SpeedUnits, t.HasGroundBelow ? t.AglUnits : -1f,
                                t.PitchDeg, t.BankDeg, ap.LateralOffset,
                                cL, cC, cR, cTop, cBot,
                                br.Col, br.Row, br.YawDeg, br.PitchDeg, br.RawClearance,
                                ap.CommandSteer.x, ap.CommandSteer.y,
                                ap.HazardCount, ap.NearestHazardDist < 900f ? ap.NearestHazardDist : -1f,
                                ap.TotalTimeGemsAhead, ap.TimeGemsCollected,
                                ap.PowerupCount, ap.PowerupsUsed, pStr,
                                ap.PlanePos.ToString("F0"), ap.CorridorTarget.ToString("F0")));
                        }
                    }
                }

                if (_autoTestFlightTime >= 190f)
                {
                    FinishAutoTest("TIME_CAP_REACHED");
                    return;
                }
            }
            else if (_autoTestFlightStarted)
            {
                string sState = (_session != null) ? _session.sessionState.ToString() : "null";
                bool alive = (_player != null) && _player.isAlive;
                bool resp = (_player != null) && _player.isRespawning;
                bool oob = (_player != null) && _player.isOutOfBounds;
                int curLvlIdx = (_session != null) ? _session.currentLevelIndex : -1;
                string dmgType = (_autoTestVitality != null) ? _autoTestVitality.lastDamageType.ToString() : "?";

                // Ignore transient respawn/level transition gaps unless actually dead repeatedly
                if (_session != null && _session.sessionState == GameSession.GameSessionState.LOADING)
                    return;
                if (resp)
                    return;

                _autoTestDeaths++;
                Logger.LogInfo(string.Format(
                    "AUTOTEST: Flight ended/died #{0} at t={1:F2}s (lvl={2}, state={3}, alive={4}, oob={5}, lastDmg={6})",
                    _autoTestDeaths, _autoTestFlightTime, curLvlIdx, sState, alive, oob, dmgType));

                if (_autoTestDeaths >= 2 || !_autoTestCompletedLevel && (_autoTestDeaths >= 1 && sState == "DEAD"))
                {
                    FinishAutoTest("DIED_" + dmgType);
                    return;
                }
                _autoTestFlightStarted = false;
            }
        }

        private void SelectTargetLevelInMemory(HomeScreenController hsc, string levelName)
        {
            try
            {
                FieldInfo fi = typeof(HomeScreenController).GetField("_levelData", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                LevelData ld = (fi != null) ? (fi.GetValue(hsc) as LevelData) : null;
                if (ld == null)
                {
                    Logger.LogWarning("AUTOTEST: Could not read HomeScreenController._levelData");
                    return;
                }

                string lookupKey = string.Equals(levelName.Trim(), "Fighting", StringComparison.OrdinalIgnoreCase)
                    ? "LEVEL_TITLE_13"
                    : levelName.Trim();

                LifeslideLevel[] all = ld.GetAll();
                string lvlList = "";
                for (int i = 0; i < all.Length && i < 16; i++)
                    lvlList += string.Format(" [{0}:{1}]", i, all[i] != null ? (all[i].title ?? "?") : "null");
                Logger.LogInfo("AUTOTEST: Levels:" + lvlList);

                int targetIdx = -1;
                int parsedIdx;
                if (int.TryParse(levelName.Trim(), out parsedIdx) && parsedIdx >= 0 && parsedIdx < all.Length && all[parsedIdx] != null)
                {
                    targetIdx = parsedIdx;
                }
                else
                {
                    for (int i = 0; i < all.Length; i++)
                    {
                        if (all[i] == null) continue;
                        string t = all[i].title ?? "";
                        if (targetIdx < 0 && (string.Equals(t.Trim(), levelName.Trim(), StringComparison.OrdinalIgnoreCase)
                                           || string.Equals(t.Trim(), lookupKey, StringComparison.OrdinalIgnoreCase)))
                            targetIdx = i;
                    }
                }

                if (targetIdx < 0)
                {
                    Logger.LogWarning("AUTOTEST: Target level not found: " + levelName);
                    return;
                }

                // Set checkpoint IN MEMORY ONLY (do NOT call state.Save() so user's real save stays untouched!)
                GameState gs = GameStateSolidReference.state;
                if (gs != null && gs.data != null)
                {
                    float startTime = gs.defaults.time;
                    gs.data.SetSpeedrunMode(false);
                    gs.data.SetCheckpoint(true, targetIdx, startTime > 1f ? startTime : 55f, -1);
                    SelectTargetPlaneInMemory(gs.data, 1); // 0=fastest (Plane_8), 1=2nd fastest (Plane_3)
                    SuppressTutorialsInMemory(gs.data);
                    Logger.LogInfo(string.Format("AUTOTEST: Selected level [{0}] '{1}' in memory (time={2:F1}s, save file NOT modified)",
                        targetIdx, all[targetIdx].title, startTime));
                }
            }
            catch (Exception ex)
            {
                Logger.LogWarning("AUTOTEST: SelectTargetLevelInMemory failed: " + ex.Message);
            }
        }

        private void SuppressTutorialsInMemory(IGameStateData data)
        {
            try
            {
                Array vals = Enum.GetValues(typeof(TutorialType));
                int marked = 0;
                for (int i = 0; i < vals.Length; i++)
                {
                    TutorialType tt = (TutorialType)vals.GetValue(i);
                    // Preserve FLIGHT_TUTORIAL_2 (5) so Level 0 (CHAPTER_1_TITLE) keeps its real BirthHoop circle sequence!
                    if (tt == TutorialType.FLIGHT_TUTORIAL_2) continue;
                    data.RecordTutorial(tt, true);
                    marked++;
                }
                Logger.LogInfo(string.Format("AUTOTEST: Marked {0} tutorial prompts as passed in memory (kept FLIGHT_TUTORIAL_2 hoops active, save file NOT modified)", marked));
            }
            catch (Exception ex)
            {
                Logger.LogWarning("AUTOTEST: SuppressTutorialsInMemory failed: " + ex.Message);
            }
        }

        private void SelectTargetPlaneInMemory(IGameStateData data, int rankFromFastest)
        {
            try
            {
                PlaneData[] pds = Resources.FindObjectsOfTypeAll<PlaneData>();
                if (pds == null || pds.Length == 0 || pds[0] == null)
                {
                    Logger.LogWarning("AUTOTEST: PlaneData not found in memory");
                    return;
                }
                PlaneDefinition[] defs = pds[0].definitions;
                if (defs == null || defs.Length == 0) return;

                var order = new System.Collections.Generic.List<int>(defs.Length);
                string listing = "";
                for (int i = 0; i < defs.Length; i++)
                {
                    PlaneDefinition d = defs[i];
                    if (d == null) continue;
                    order.Add(i);
                    listing += string.Format(" [{0}:{1}={2:F1}(st={3:F0})]", i, d.name, d.maxSpeedValue, d.maxSteeringValue);
                }
                order.Sort((a, b) =>
                {
                    int cmp = defs[b].maxSpeedValue.CompareTo(defs[a].maxSpeedValue);
                    return cmp != 0 ? cmp : b.CompareTo(a);
                });

                int pickPos = Mathf.Clamp(rankFromFastest, 0, order.Count - 1);
                int pickedIdx = order[pickPos];
                data.SelectPlane(pickedIdx);
                Logger.LogInfo(string.Format("AUTOTEST: Selected plane rank #{0} [{1}] '{2}' (maxSpeedValue={3:F1}) from:{4}",
                    pickPos + 1, pickedIdx, defs[pickedIdx].name, defs[pickedIdx].maxSpeedValue, listing));
            }
            catch (Exception ex)
            {
                Logger.LogWarning("AUTOTEST: SelectTargetPlaneInMemory failed: " + ex.Message);
            }
        }

        private void FinishAutoTest(string reason)
        {
            if (_autoTestQuitSent) return;
            _autoTestQuitSent = true;
            float meanCmdX = _autoTestSamples > 0 ? (_autoTestSumCmdX / _autoTestSamples) : 0f;
            Logger.LogInfo(string.Format(
                "AUTOTEST SUMMARY [{0}]: lvl='{1}' t={2:F1}s completed={3} samples={4} gotTimeGems={5} pwrUsed={6} dmgEvents={7} totalDmg={8:F1} minSpd={9:F1} minAgl={10:F1}u maxBank={11:F1} maxStall={12:F2} stallN={13} avoidN={14} hazAvoidN={15} escapeN={16} meanCmdX={17:+0.00;-0.00;0.00} deaths={18}",
                reason, _autoTestStartLevelTitle, _autoTestFlightTime, _autoTestCompletedLevel,
                _autoTestSamples, _autoTestMaxTimeGems, _autoTestMaxPowerupsUsed,
                _autoTestDamageEvents, _autoTestTotalDamage,
                _autoTestMinSpeed, _autoTestMinAgl, _autoTestMaxAbsBank,
                _autoTestMaxStall, _autoTestStallSamples, _autoTestAvoidSamples,
                _autoTestHazardAvoidSamples, _autoTestEscapeSamples,
                meanCmdX, _autoTestDeaths));
            Application.Quit();
        }

        private void FixedUpdate()
        {
            RefreshPlayerReference(Time.fixedUnscaledDeltaTime);

            bool activeFlight = IsFlightActive();
            if (!activeFlight)
            {
                if (_wasActiveFlight)
                {
                    _wasActiveFlight = false;
                    _autopilot.Detach();
                    _autopilot.Reset();
                    _audio.ResetCooldownsAndStop();
                    _evaluator.Reset();
                }
                return;
            }

            if (!_wasActiveFlight)
            {
                _wasActiveFlight = true;
                _evaluator.Reset();
                _autopilot.Reset();
                _autopilot.AttachToPlayer(_player);
            }

            _evaluator.Evaluate(_player, Time.fixedDeltaTime);
            _autopilot.Step(_player, _evaluator.Current, Time.fixedDeltaTime);

            if (_config.LogTelemetry.Value)
            {
                _logTimer += Time.fixedDeltaTime;
                if (_logTimer >= 0.4f)
                {
                    _logTimer = 0f;
                    LogSnapshot();
                }
            }
        }

        private void ShowToast(string text, float duration = 1.6f)
        {
            _toastText = text;
            _toastUntil = Time.unscaledTime + duration;
        }

        private void HandleHotkeys()
        {
            if (Input.GetKeyDown(_config.MuteKey.Value))
            {
                _config.Enabled.Value = !_config.Enabled.Value;
                if (!_config.Enabled.Value)
                    _audio.ResetCooldownsAndStop();
                ShowToast(_config.Enabled.Value ? "GPWS AUDIO ON" : "GPWS MUTED");
                Logger.LogInfo("GPWS audio " + (_config.Enabled.Value ? "ENABLED" : "MUTED"));
            }

            if (Input.GetKeyDown(_config.HudToggleKey.Value))
            {
                _config.ShowHud.Value = !_config.ShowHud.Value;
                Logger.LogInfo("GPWS HUD " + (_config.ShowHud.Value ? "SHOWN" : "HIDDEN"));
            }

            if (Input.GetKeyDown(_config.TestKey.Value))
            {
                string key = _audio.HasClip("gpws_test")
                    ? "gpws_test"
                    : (_audio.HasClip("pull_up") ? "pull_up" : "minimums");
                string label = "TEST: " + GpwsAudioEngine.FormatPackLabel(_audio.ActivePackName);
                _audio.TryTrigger(key, label, AlertPriority.PullUp, AlertSeverity.Info, 0f, true);
                LogSnapshot();
            }

            if (Input.GetKeyDown(_config.CyclePackKey.Value))
            {
                _audio.CycleNextPack();
                Config.Save();
            }

            if (Input.GetKeyDown(_config.AutopilotToggleKey.Value))
            {
                _config.AutopilotEnabled.Value = !_config.AutopilotEnabled.Value;
                if (!_config.AutopilotEnabled.Value)
                {
                    _autopilot.Reset();
                    ShowToast("AUTOPILOT OFF");
                }
                else
                {
                    if (_player != null)
                        _autopilot.AttachToPlayer(_player);
                    ShowToast("AUTOPILOT ENGAGED");
                }
                Logger.LogInfo("Autopilot " + (_config.AutopilotEnabled.Value ? "ENGAGED" : "DISENGAGED"));
            }

            if (Input.GetKeyDown(_config.AutopilotVizKey.Value))
            {
                int next = ((int)_config.AutopilotViz.Value + 1) % 4;
                _config.AutopilotViz.Value = (AutopilotVizMode)next;
                Config.Save();
                ShowToast("AP VIZ: " + _config.AutopilotViz.Value.ToString().ToUpperInvariant());
                Logger.LogInfo("Autopilot visualization mode: " + _config.AutopilotViz.Value);
            }
        }

        private void RefreshPlayerReference(float dt)
        {
            if (_player != null && _player.isLocalPlayer)
                return;

            _searchTimer -= dt;
            if (_searchTimer > 0f) return;
            _searchTimer = 0.75f;

            if (_session == null)
                _session = FindObjectOfType<GameSession>();

            if (_session != null && _session.localPlayer != null)
            {
                _player = _session.localPlayer;
                return;
            }

            PlayerController[] players = FindObjectsOfType<PlayerController>();
            for (int i = 0; i < players.Length; i++)
            {
                if (players[i] != null && players[i].isLocalPlayer)
                {
                    _player = players[i];
                    if (_session == null)
                        _session = FindObjectOfType<GameSession>();
                    return;
                }
            }
        }

        private bool IsFlightActive()
        {
            if (_player == null || _player.physics == null) return false;
            if (_session != null && _session.sessionState != GameSession.GameSessionState.PLAYING) return false;
            if (!_player.isAliveAndPlaying || _player.isRespawning || _player.isOutOfBounds) return false;
            return true;
        }

        private void LogSnapshot()
        {
            FlightTelemetry t = _evaluator.Current;
            if (!t.Valid)
            {
                Logger.LogInfo(string.Format("GPWS pack='{0}': no active flight.", _audio.ActivePackName));
                return;
            }
            AutopilotPlan ap = _autopilot.Plan;
            Logger.LogInfo(string.Format(
                "GPWS [{0}] RA={1:F0}ft VS={2:F0}fpm SPD={3:F1}/{4:F1} BANK={5:F1} STALL={6:F2} | AP={7}({8}) TM={9:F1}s GOT={10} HAZ={11} PWR={12}(u={13})",
                _audio.ActivePackName,
                t.HasGroundBelow ? t.AglFeet : -1f,
                t.VerticalSpeedFpm,
                t.SpeedUnits,
                t.MaxSpeedUnits,
                t.BankDeg,
                t.StallCoef,
                ap.Engaged ? "ON" : "OFF",
                ap.State,
                ap.HasTimeController ? ap.RemainingTime : -1f,
                ap.TimeGemsCollected,
                ap.HazardCount,
                string.IsNullOrEmpty(ap.HeldPowerupLabel) ? "-" : ap.HeldPowerupLabel,
                ap.PowerupsUsed));
        }

        private void EnsureStyles()
        {
            if (_stylesReady) return;

            _bgTex = MakeTex(new Color(0.04f, 0.06f, 0.09f, 0.72f));
            _warnTex = MakeTex(new Color(0.85f, 0.10f, 0.10f, 0.90f));
            _cautionTex = MakeTex(new Color(0.92f, 0.62f, 0.05f, 0.90f));
            _infoTex = MakeTex(new Color(0.10f, 0.56f, 0.78f, 0.85f));

            _labelStyle = new GUIStyle(GUI.skin.label);
            _labelStyle.fontSize = 16;
            _labelStyle.fontStyle = FontStyle.Bold;
            _labelStyle.alignment = TextAnchor.MiddleCenter;
            _labelStyle.normal.textColor = new Color(0.86f, 1.0f, 0.90f, 0.98f);

            _alertStyle = new GUIStyle(GUI.skin.label);
            _alertStyle.fontSize = 28;
            _alertStyle.fontStyle = FontStyle.Bold;
            _alertStyle.alignment = TextAnchor.MiddleCenter;
            _alertStyle.normal.textColor = Color.white;

            _stylesReady = true;
        }

        private static Texture2D MakeTex(Color color)
        {
            Texture2D tex = new Texture2D(1, 1, TextureFormat.RGBA32, false);
            tex.SetPixel(0, 0, color);
            tex.Apply();
            return tex;
        }

        private void OnGUI()
        {
            if (Event.current != null && Event.current.type != EventType.Repaint) return;
            if (_wasActiveFlight && _autopilot != null && _visualizer != null)
                _visualizer.Draw(_autopilot.Plan, _config.AutopilotViz.Value);

            if (!_config.ShowHud.Value) return;

            bool hasActiveAlert = !string.IsNullOrEmpty(_audio.ActiveText);
            bool hasToast = !string.IsNullOrEmpty(_toastText) && Time.unscaledTime < _toastUntil;
            if (!_wasActiveFlight && !hasActiveAlert && !hasToast) return;

            EnsureStyles();

            if (hasActiveAlert)
            {
                bool flashOn = (_audio.ActiveSeverity != AlertSeverity.Warning) || (Mathf.FloorToInt(Time.unscaledTime * 5f) % 2 == 0);
                if (flashOn)
                {
                    Texture2D barTex = _infoTex;
                    if (_audio.ActiveSeverity == AlertSeverity.Warning) barTex = _warnTex;
                    else if (_audio.ActiveSeverity == AlertSeverity.Caution) barTex = _cautionTex;

                    float bw = 480f;
                    float bh = 56f;
                    Rect alertRect = new Rect((Screen.width - bw) * 0.5f, 34f, bw, bh);
                    GUI.DrawTexture(alertRect, barTex);
                    GUI.Label(alertRect, _audio.ActiveText, _alertStyle);
                }
            }
            else if (hasToast)
            {
                float bw = 400f;
                float bh = 46f;
                Rect toastRect = new Rect((Screen.width - bw) * 0.5f, 34f, bw, bh);
                GUI.DrawTexture(toastRect, _infoTex);
                GUI.Label(toastRect, _toastText, _alertStyle);
            }

            if (_wasActiveFlight && _evaluator.Current.Valid)
            {
                FlightTelemetry t = _evaluator.Current;
                string ra = t.HasGroundBelow ? string.Format("{0:F0} FT", t.AglFeet) : "--- FT";
                string vs = string.Format("{0:+0;-0;0} FPM", t.VerticalSpeedFpm);
                string spd = string.Format("{0:F0} KT", t.SpeedUnits * 2f);
                string bnk = string.Format("BNK {0:F0}\u00B0", Mathf.Abs(t.BankDeg));
                string tti = t.HasForwardHit ? string.Format("TTI {0:F1}s", t.ForwardTtiSeconds) : "CLR";
                string packTag = GpwsAudioEngine.FormatPackShortTag(_audio.ActivePackName);
                string apTag = _config.AutopilotEnabled.Value ? "AP:ON" : "AP:OFF";
                string state = _config.Enabled.Value ? packTag : "MUTE";

                string line = string.Format("{0}  |  {1}  |  RA {2}  |  VS {3}  |  SPD {4}  |  {5}  |  {6}",
                    state, apTag, ra, vs, spd, bnk, tti);

                float sw = 820f;
                float sh = 36f;
                Rect stripRect = new Rect((Screen.width - sw) * 0.5f, Screen.height - 52f, sw, sh);
                GUI.DrawTexture(stripRect, _bgTex);
                GUI.Label(stripRect, line, _labelStyle);
            }
        }
    }
}
