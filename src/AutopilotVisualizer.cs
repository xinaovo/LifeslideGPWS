using UnityEngine;

namespace LifeslideGPWS
{
    /// <summary>
    /// Renders the autopilot's live planning state using screen-projected IMGUI primitives:
    ///  - Long-horizon level spline corridor centerline + FAR horizon marker
    ///  - CarnivorousPlant & DamageArea danger bubbles (red/magenta)
    ///  - Powerup pickups (green WILL+, cyan LEAP, violet KNOW)
    ///  - Yellow Time particles & locked golden stream ribbon
    ///  - All 35 candidate spherecast rays colored by clearance
    ///  - Smooth curved planned trajectory arc + locked aim reticle
    ///  - Top-right 7x5 VFH/lattice planner heatmap + radar markers + steering vector + status card
    /// </summary>
    public sealed class AutopilotVisualizer
    {
        private Texture2D _whiteTex;
        private Texture2D _panelBg;
        private GUIStyle _headerStyle;
        private GUIStyle _monoStyle;
        private GUIStyle _tinyStyle;
        private GUIStyle _rowStyle;
        private readonly Rect[] _labelRects = new Rect[30];
        private int _labelRectCount = 0;
        private bool _ready = false;

        private void EnsureResources()
        {
            if (_ready) return;

            _whiteTex = MakeTex(Color.white);
            _panelBg = MakeTex(new Color(0.03f, 0.05f, 0.09f, 0.86f));

            _headerStyle = new GUIStyle(GUI.skin.label);
            _headerStyle.fontSize = 15;
            _headerStyle.fontStyle = FontStyle.Bold;
            _headerStyle.alignment = TextAnchor.MiddleLeft;
            _headerStyle.normal.textColor = new Color(0.90f, 0.98f, 1.0f, 1.0f);

            _monoStyle = new GUIStyle(GUI.skin.label);
            _monoStyle.fontSize = 13;
            _monoStyle.fontStyle = FontStyle.Bold;
            _monoStyle.alignment = TextAnchor.MiddleLeft;
            _monoStyle.normal.textColor = new Color(0.86f, 0.97f, 0.92f, 0.98f);

            _tinyStyle = new GUIStyle(GUI.skin.label);
            _tinyStyle.fontSize = 12;
            _tinyStyle.fontStyle = FontStyle.Bold;
            _tinyStyle.alignment = TextAnchor.MiddleCenter;
            _tinyStyle.normal.textColor = new Color(0.90f, 0.95f, 0.98f, 0.98f);

            _rowStyle = new GUIStyle(GUI.skin.label);
            _rowStyle.fontSize = 11;
            _rowStyle.fontStyle = FontStyle.Bold;
            _rowStyle.alignment = TextAnchor.MiddleLeft;
            _rowStyle.normal.textColor = new Color(0.90f, 0.96f, 1.0f, 0.98f);

            _ready = true;
        }

        private static Texture2D MakeTex(Color c)
        {
            Texture2D t = new Texture2D(1, 1, TextureFormat.RGBA32, false);
            t.SetPixel(0, 0, c);
            t.Apply();
            return t;
        }

        public void Dispose()
        {
            if (_whiteTex != null) Object.Destroy(_whiteTex);
            if (_panelBg != null) Object.Destroy(_panelBg);
            _ready = false;
        }

        public void Draw(AutopilotPlan plan, AutopilotVizMode mode)
        {
            if (Event.current != null && Event.current.type != EventType.Repaint) return;
            if (mode == AutopilotVizMode.Off || !plan.Valid) return;
            if ((mode == AutopilotVizMode.Full || mode == AutopilotVizMode.Minimal) && !plan.Engaged) return;

            EnsureResources();
            Camera cam = Camera.main;
            if (cam == null && Camera.allCamerasCount > 0)
                cam = Camera.allCameras[0];

            bool drawFull = (mode == AutopilotVizMode.Full || mode == AutopilotVizMode.Always);

            if (cam != null)
            {
                if (drawFull)
                {
                    DrawSplineCorridor(cam, plan);
                    if (plan.UseMpc && plan.MpcPlans != null && plan.MpcPlanCount > 0)
                        DrawMpcTrajectories(cam, plan);
                    else
                        DrawSensorLattice(cam, plan);
                    DrawHazards(cam, plan);
                    DrawPowerups(cam, plan);
                    DrawHoops(cam, plan);
                    DrawTimeGems(cam, plan);
                }
                if (!plan.UseMpc || !drawFull)
                    DrawPlannedPathArc(cam, plan);
                DrawTargetReticle(cam, plan);
            }

            if (drawFull)
            {
                if (plan.UseMpc && plan.MpcPlans != null && plan.MpcPlanCount > 0)
                    DrawMpcPanel(plan);
                else
                    DrawPlannerPanel(plan);
            }
        }

        private void DrawSplineCorridor(Camera cam, AutopilotPlan plan)
        {
            if (!plan.HasSpline || plan.SplineCount < 2) return;

            Color lineCol = new Color(0.20f, 0.88f, 1.0f, 0.62f);
            Vector2 prev;
            bool hasPrev = ProjectToGui(cam, plan.SplinePoints[0], out prev);
            for (int i = 1; i < plan.SplineCount; i++)
            {
                Vector2 cur;
                bool hasCur = ProjectToGui(cam, plan.SplinePoints[i], out cur);
                if (hasPrev && hasCur)
                {
                    DrawLine(prev, cur, 3.0f, lineCol);
                    if (i % 3 == 0)
                        DrawDiamond(cur, 5.5f, new Color(0.25f, 0.92f, 1.0f, 0.78f));
                }
                prev = cur;
                hasPrev = hasCur;
            }

            Vector2 tgt;
            if (plan.HasBestLane && plan.BestLaneKnots != null && plan.BestLaneKnotCount >= 2)
            {
                Color laneCol = new Color(0.18f, 1.0f, 0.62f, 0.88f);
                Vector2 lp;
                bool hasLp = ProjectToGui(cam, plan.BestLaneKnots[0], out lp);
                for (int k = 1; k < plan.BestLaneKnotCount; k++)
                {
                    Vector2 lc;
                    bool hasLc = ProjectToGui(cam, plan.BestLaneKnots[k], out lc);
                    if (hasLp && hasLc)
                    {
                        DrawLine(lp, lc, 4.0f, laneCol);
                        DrawDiamond(lc, 5.0f, laneCol);
                    }
                    lp = lc;
                    hasLp = hasLc;
                }
            }

            if (ProjectToGui(cam, plan.CorridorTarget, out tgt))
            {
                DrawDiamond(tgt, 10.5f, new Color(0.20f, 0.92f, 1.0f, 0.98f));
                DrawLabelAt(new Vector2(tgt.x - 52f, tgt.y - 26f), "CORRIDOR", new Color(0.35f, 0.94f, 1.0f, 0.96f));
            }

            Vector2 farTgt;
            if (ProjectToGui(cam, plan.FarCorridorTarget, out farTgt))
            {
                DrawDiamond(farTgt, 8.0f, new Color(0.35f, 0.78f, 1.0f, 0.88f));
                DrawLabelAt(new Vector2(farTgt.x - 52f, farTgt.y - 22f), "HORIZON", new Color(0.50f, 0.82f, 1.0f, 0.90f));
            }
        }

        private void DrawHazards(Camera cam, AutopilotPlan plan)
        {
            for (int i = 0; i < plan.HazardCount; i++)
            {
                HazardInfo h = plan.Hazards[i];
                Vector2 p;
                if (!ProjectToGui(cam, h.Center, out p)) continue;

                Color c = h.IsPlant
                    ? new Color(1.0f, 0.16f, 0.36f, 0.92f)
                    : new Color(1.0f, 0.42f, 0.12f, 0.85f);

                // Estimate projected bubble radius on screen
                float rPx = Mathf.Clamp((h.Radius * 360f) / Mathf.Max(8f, h.Distance), 10f, 85f);
                DrawRectOutline(new Rect(p.x - rPx, p.y - rPx, rPx * 2f, rPx * 2f), 1.6f, new Color(c.r, c.g, c.b, 0.65f));
                DrawCross(p, 7f, 2.0f, c);
                DrawLabelAt(new Vector2(p.x - 45f, p.y - rPx - 16f),
                    string.Format("{0} {1:F0}u", h.Label, h.Distance), c);
            }
        }

        private void DrawPowerups(Camera cam, AutopilotPlan plan)
        {
            for (int i = 0; i < plan.PowerupCount; i++)
            {
                PowerupInfo pw = plan.Powerups[i];
                Vector2 p;
                if (!ProjectToGui(cam, pw.Position, out p)) continue;

                Color c = PowerupColor(pw.Type, pw.IsTarget ? 1.0f : 0.85f);
                DrawDiamond(p, pw.IsTarget ? 10f : 6.5f, c);
                if (pw.IsTarget)
                {
                    Vector2 pp;
                    if (ProjectToGui(cam, plan.PlanePos, out pp))
                        DrawLine(pp, p, 2.0f, new Color(c.r, c.g, c.b, 0.65f));
                    DrawRectOutline(new Rect(p.x - 12f, p.y - 12f, 24f, 24f), 1.6f, c);
                }
                DrawLabelAt(new Vector2(p.x - 45f, p.y - 25f),
                    string.Format("{0} {1:F0}u", pw.Label, pw.Distance), c);
            }
        }

        private void DrawHoops(Camera cam, AutopilotPlan plan)
        {
            if (plan.Hoops == null || plan.HoopCount <= 0) return;
            Color hoopCol = new Color(0.25f, 0.96f, 1.0f, 0.92f);
            for (int i = 0; i < plan.HoopCount; i++)
            {
                Vector2 p;
                if (!ProjectToGui(cam, plan.Hoops[i], out p)) continue;
                float dist = Vector3.Distance(plan.PlanePos, plan.Hoops[i]);
                float sz = Mathf.Clamp(950f / Mathf.Max(20f, dist), 10f, 44f);
                DrawRectOutline(new Rect(p.x - sz * 0.5f, p.y - sz * 0.5f, sz, sz), 2.0f, hoopCol);
                if (i == 0)
                    DrawLabelAt(new Vector2(p.x - 36f, p.y - sz * 0.5f - 18f), string.Format("HOOP {0:F0}u", dist), hoopCol);
            }
        }

        private void DrawTimeGems(Camera cam, AutopilotPlan plan)
        {
            Color gemCol = new Color(1.0f, 0.88f, 0.16f, 0.68f);
            for (int i = 0; i < plan.VisibleGemCount; i++)
            {
                Vector2 p;
                if (ProjectToGui(cam, plan.VisibleGems[i], out p))
                    DrawDiamond(p, 3.6f, gemCol);
            }

            if (plan.TargetStreamCount >= 2)
            {
                Color streamCol = new Color(1.0f, 0.90f, 0.15f, 0.72f);
                Vector2 prev;
                bool hasPrev = ProjectToGui(cam, plan.TargetStreamPoints[0], out prev);
                for (int i = 1; i < plan.TargetStreamCount; i++)
                {
                    Vector2 cur;
                    bool hasCur = ProjectToGui(cam, plan.TargetStreamPoints[i], out cur);
                    if (hasPrev && hasCur)
                        DrawLine(prev, cur, 2.2f, streamCol);
                    prev = cur;
                    hasPrev = hasCur;
                }
            }

            if (plan.HasTargetGem)
            {
                Vector2 gp, pp;
                if (ProjectToGui(cam, plan.TargetGemPos, out gp))
                {
                    Color lockCol = plan.UrgentTime
                        ? new Color(1.0f, 0.45f, 0.10f, 0.98f)
                        : new Color(1.0f, 0.90f, 0.12f, 0.95f);

                    if (ProjectToGui(cam, plan.PlanePos, out pp))
                        DrawLine(pp, gp, 1.6f, new Color(lockCol.r, lockCol.g, lockCol.b, 0.50f));

                    DrawDiamond(gp, 8.5f, lockCol);
                    DrawRectOutline(new Rect(gp.x - 10f, gp.y - 10f, 20f, 20f), 1.4f, lockCol);
                    DrawLabelAt(new Vector2(gp.x - 45f, gp.y - 26f),
                        string.Format("TIME {0:F0}u", plan.TargetGemDist), lockCol);
                }
            }
        }

        private void DrawMpcTrajectories(Camera cam, AutopilotPlan plan)
        {
            int count = plan.MpcPlanCount;
            if (count <= 0 || plan.MpcRankedIndices == null) return;

            float bestScore = plan.MpcPlans[plan.MpcRankedIndices[0]].TotalScore;
            float worstScore = plan.MpcPlans[plan.MpcRankedIndices[count - 1]].TotalScore;
            float range = Mathf.Max(10f, bestScore - worstScore);
            _labelRectCount = 0;

            // Draw worst -> best so higher-scoring & winning plans always render on top!
            for (int r = count - 1; r >= 0; r--)
            {
                int idx = plan.MpcRankedIndices[r];
                if (idx < 0 || idx >= count) continue;
                MpcPlanResult mp = plan.MpcPlans[idx];
                if (mp.Points == null || mp.PointCount < 2) continue;

                float norm = Mathf.Clamp01((mp.TotalScore - worstScore) / range);
                Color col;
                float baseWidth;
                if (mp.IsBest)
                {
                    col = StateToColor(plan.State, 0.98f);
                    baseWidth = 5.6f;
                }
                else if (mp.Crashed)
                {
                    col = new Color(1.0f, 0.20f, 0.18f, Mathf.Lerp(0.32f, 0.58f, norm));
                    baseWidth = 1.6f;
                }
                else if (mp.HitHazard)
                {
                    col = new Color(1.0f, 0.34f, 0.62f, 0.54f);
                    baseWidth = 1.8f;
                }
                else if (r <= 2)
                {
                    col = new Color(0.26f, 0.92f, 1.0f, 0.72f);
                    baseWidth = 2.6f;
                }
                else
                {
                    col = Color.Lerp(
                        new Color(0.35f, 0.52f, 0.85f, 0.36f),
                        new Color(0.95f, 0.88f, 0.24f, 0.58f),
                        norm);
                    baseWidth = 1.8f;
                }

                // Draw projected polyline
                Vector2 prev;
                bool hasPrev = ProjectToGui(cam, mp.Points[0], out prev);
                float nextTickT = 2.0f;
                Vector2 labelAnchor = prev;
                bool hasAnchor = false;
                int anchorIdx = mp.IsBest ? (mp.PointCount - 1) : Mathf.Clamp(mp.PointCount - 1, 1, Mathf.Max(1, Mathf.Min(mp.PointCount - 1, 16)));

                int step = mp.IsBest ? 1 : 2;
                for (int i = step; i < mp.PointCount; i += step)
                {
                    Vector2 cur;
                    bool hasCur = ProjectToGui(cam, mp.Points[i], out cur);
                    if (hasPrev && hasCur)
                    {
                        float w = mp.IsBest ? Mathf.Lerp(baseWidth, 2.8f, i / (float)mp.PointCount) : baseWidth;
                        DrawLine(prev, cur, w, col);
                    }
                    if (mp.IsBest && hasCur && mp.Times != null && mp.Times[i] >= nextTickT)
                    {
                        DrawDiamond(cur, 4.5f, Color.white);
                        nextTickT += 2.0f;
                    }
                    if (hasCur && (i >= anchorIdx || (!hasAnchor && i + step >= mp.PointCount)))
                    {
                        labelAnchor = cur;
                        hasAnchor = true;
                    }
                    prev = cur;
                    hasPrev = hasCur;
                }
                if (step > 1 && mp.PointCount > 1 && ((mp.PointCount - 1) % step) != 0)
                {
                    Vector2 lastPt;
                    if (hasPrev && ProjectToGui(cam, mp.Points[mp.PointCount - 1], out lastPt))
                    {
                        DrawLine(prev, lastPt, baseWidth, col);
                        labelAnchor = lastPt;
                        hasAnchor = true;
                    }
                }

                // Mark crash X
                if (mp.Crashed)
                {
                    Vector2 cp;
                    if (ProjectToGui(cam, mp.CrashPos, out cp))
                        DrawCross(cp, 6.0f, 2.0f, new Color(1.0f, 0.20f, 0.16f, 0.90f));
                }

                // Draw floating score label pills only when MpcShowAllScores is explicitly enabled
                // (all 24 plan names, score bars, and numeric scores stay cleanly in the top-right leaderboard!)
                if (hasAnchor && plan.MpcShowAllScores)
                {
                    // Clamp near screen bounds
                    float lx = Mathf.Clamp(labelAnchor.x - 42f, 8f, Screen.width - 372f);
                    float ly = Mathf.Clamp(labelAnchor.y - 10f, 8f, Screen.height - 76f);
                    string tag = mp.Crashed ? string.Format(" X{0:F1}s", mp.CrashTime)
                        : (mp.HitHazard ? " PL!"
                        : (mp.CollectedWill ? " W+"
                        : (mp.GemsPredicted > 0 ? string.Format(" G{0}", mp.GemsPredicted) : "")));
                    string text = string.Format("{0} {1:+0;-0;0}{2}", mp.Name, mp.TotalScore, tag);
                    float lw = mp.IsBest ? 128f : 104f;
                    float lh = mp.IsBest ? 20f : 16f;
                    Rect lr = new Rect(lx, ly, lw, lh);

                    // Lightweight de-overlap push for non-best pills
                    if (!mp.IsBest)
                    {
                        for (int k = 0; k < _labelRectCount; k++)
                        {
                            if (lr.Overlaps(_labelRects[k]))
                            {
                                lr.y = _labelRects[k].yMax + 1f;
                                if (lr.yMax > Screen.height - 64f)
                                    lr = Rect.zero;
                            }
                        }
                    }

                    if (lr.width > 1f && _labelRectCount < _labelRects.Length)
                    {
                        _labelRects[_labelRectCount++] = lr;
                        Color bg = mp.IsBest
                            ? new Color(0.03f, 0.16f, 0.12f, 0.90f)
                            : new Color(0.02f, 0.04f, 0.07f, 0.72f);
                        DrawRect(lr, bg);
                        if (mp.IsBest)
                            DrawRectOutline(lr, 1.4f, col);
                        Color prevC = GUI.color;
                        GUI.color = mp.IsBest ? Color.white : new Color(col.r, col.g, col.b, 0.96f);
                        GUI.Label(lr, text, mp.IsBest ? _tinyStyle : _rowStyle);
                        GUI.color = prevC;
                    }
                }
            }
        }

        private void DrawMpcPanel(AutopilotPlan plan)
        {
            int count = plan.MpcPlanCount;
            float rowH = 15.2f;
            float listH = count * rowH;
            float panelW = 348f;
            float panelH = 42f + listH + 102f;
            float x0 = Screen.width - panelW - 18f;
            float y0 = 16f;

            GUI.DrawTexture(new Rect(x0, y0, panelW, panelH), _panelBg);
            Color accent = StateToColor(plan.State, 0.98f);
            DrawRect(new Rect(x0, y0, panelW, 4f), accent);

            string stateLabel = plan.Engaged
                ? string.Format("MPC {0:F0}s  \u00B7  {1}", plan.MpcHorizonSeconds, plan.MpcBestName ?? "?")
                : "MPC MONITOR (F6)";
            GUI.color = accent;
            GUI.Label(new Rect(x0 + 12f, y0 + 8f, panelW - 24f, 22f), stateLabel, _headerStyle);
            GUI.color = Color.white;

            // Score range for horizontal bars
            float bestScore = plan.MpcPlans[plan.MpcRankedIndices[0]].TotalScore;
            float worstScore = plan.MpcPlans[plan.MpcRankedIndices[count - 1]].TotalScore;
            float range = Mathf.Max(10f, bestScore - worstScore);

            float ly = y0 + 36f;
            float barX = x0 + 84f;
            float barW = 112f;

            for (int r = 0; r < count; r++)
            {
                int idx = plan.MpcRankedIndices[r];
                MpcPlanResult mp = plan.MpcPlans[idx];
                float ry = ly + r * rowH;

                if (mp.IsBest)
                    DrawRect(new Rect(x0 + 6f, ry, panelW - 12f, rowH - 1f), new Color(0.10f, 0.34f, 0.24f, 0.72f));

                Color rc = mp.IsBest ? accent
                    : (mp.Crashed ? new Color(1.0f, 0.32f, 0.28f, 0.95f)
                    : (mp.HitHazard ? new Color(1.0f, 0.42f, 0.72f, 0.95f)
                    : (r <= 2 ? new Color(0.40f, 0.94f, 1.0f, 0.95f) : new Color(0.84f, 0.90f, 0.96f, 0.88f))));

                // Rank + Plan name
                GUI.color = rc;
                GUI.Label(new Rect(x0 + 10f, ry, 80f, rowH),
                    string.Format("{0,2}.{1}", r + 1, mp.Name), _rowStyle);

                // Horizontal score bar
                float frac = Mathf.Clamp01((mp.TotalScore - worstScore) / range);
                DrawRect(new Rect(barX + 6f, ry + 3f, barW - 6f, rowH - 6f), new Color(0.10f, 0.14f, 0.20f, 0.85f));
                DrawRect(new Rect(barX + 6f, ry + 3f, Mathf.Max(2f, (barW - 6f) * frac), rowH - 6f), new Color(rc.r, rc.g, rc.b, mp.IsBest ? 0.92f : 0.70f));

                // Score + tags
                string tags = "";
                if (mp.Crashed) tags = string.Format(" C{0:F1}", mp.CrashTime);
                else if (mp.HitHazard) tags = " PL";
                if (mp.CollectedWill) tags += " W+";
                else if (mp.PowerupsPredicted > 0) tags += " P" + mp.PowerupsPredicted;
                if (mp.GemsPredicted > 0) tags += " G" + mp.GemsPredicted;
                if (mp.HoopsPredicted > 0) tags += " H" + mp.HoopsPredicted;

                GUI.Label(new Rect(barX + barW + 6f, ry, 136f, rowH),
                    string.Format("{0:+0;-0;0}{1}", mp.TotalScore, tags), _rowStyle);
                GUI.color = Color.white;
            }

            // Bottom CMD stick box & flight summary
            float sy = ly + listH + 8f;
            float boxSize = 62f;
            Rect steerBox = new Rect(x0 + 12f, sy, boxSize, boxSize);
            DrawRect(steerBox, new Color(0.08f, 0.12f, 0.17f, 0.94f));
            DrawRectOutline(steerBox, 1.5f, new Color(0.45f, 0.68f, 0.82f, 0.72f));
            Vector2 mid = new Vector2(steerBox.x + boxSize * 0.5f, steerBox.y + boxSize * 0.5f);
            DrawLine(new Vector2(steerBox.x + 2f, mid.y), new Vector2(steerBox.xMax - 2f, mid.y), 1f, new Color(1f, 1f, 1f, 0.22f));
            DrawLine(new Vector2(mid.x, steerBox.y + 2f), new Vector2(mid.x, steerBox.yMax - 2f), 1f, new Color(1f, 1f, 1f, 0.22f));
            Vector2 stickPt = new Vector2(
                mid.x + plan.CommandSteer.x * (boxSize * 0.44f),
                mid.y + plan.CommandSteer.y * (boxSize * 0.44f));
            DrawLine(mid, stickPt, 2.8f, accent);
            DrawRect(new Rect(stickPt.x - 4f, stickPt.y - 4f, 8f, 8f), Color.white);

            MpcPlanResult best = plan.MpcPlans[plan.MpcBestIndex];
            float tx = x0 + 84f;
            GUI.Label(new Rect(tx, sy, 252f, 19f),
                string.Format("AVG {0:F0}  END {1:F0}  PRG {2:F0}u", best.AvgSpeed, best.EndSpeed, best.ProgressUnits), _monoStyle);
            GUI.color = plan.UrgentTime
                ? new Color(1.0f, 0.45f, 0.16f, 1.0f)
                : new Color(1.0f, 0.92f, 0.28f, 1.0f);
            GUI.Label(new Rect(tx, sy + 20f, 252f, 19f),
                string.Format("TM {0}  G+{1}  HAZ {2}",
                    plan.HasTimeController ? string.Format("{0:F1}s", plan.RemainingTime) : "---",
                    plan.TimeGemsCollected, plan.HazardCount), _monoStyle);
            GUI.color = new Color(0.36f, 1.0f, 0.50f, 1.0f);
            GUI.Label(new Rect(tx, sy + 40f, 252f, 19f),
                string.Format("ITEM {0}  USED {1}  CMD ({2:F1},{3:F1})",
                    string.IsNullOrEmpty(plan.HeldPowerupLabel) ? "-" : plan.HeldPowerupLabel,
                    plan.PowerupsUsed, plan.CommandSteer.x, plan.CommandSteer.y), _monoStyle);
            GUI.color = Color.white;

            GUI.Label(new Rect(x0 + 10f, y0 + panelH - 22f, panelW - 20f, 18f),
                "F5 VIZ  \u00B7  F6 AP  \u00B7  F7 MUTE  \u00B7  F10 PACK", _tinyStyle);
        }

        private void DrawSensorLattice(Camera cam, AutopilotPlan plan)
        {
            Vector2 originGui;
            if (!ProjectToGui(cam, plan.PlanePos, out originGui)) return;

            for (int i = 0; i < plan.RayCount; i++)
            {
                PlannerRaySample r = plan.Rays[i];
                if (r.IsBest) continue;

                Vector2 endGui;
                if (!ProjectToGui(cam, r.EndPoint, out endGui)) continue;

                Color c = r.HazardPenalty > 0f
                    ? new Color(1.0f, 0.18f, 0.42f, 0.50f)
                    : ClearanceToColor(r.RawClearance, r.Hit ? 0.36f : 0.16f);
                DrawLine(originGui, endGui, r.Hit ? 1.4f : 1.0f, c);

                if (r.Hit && r.RawClearance < 0.72f)
                    DrawCross(endGui, 3.6f, 1.4f, ClearanceToColor(r.RawClearance, 0.85f));
            }

            if (plan.BestIndex >= 0 && plan.BestIndex < plan.RayCount)
            {
                Vector2 bestEnd;
                if (ProjectToGui(cam, plan.Rays[plan.BestIndex].EndPoint, out bestEnd))
                    DrawLine(originGui, bestEnd, 2.4f, StateToColor(plan.State, 0.75f));
            }
        }

        private void DrawPlannedPathArc(Camera cam, AutopilotPlan plan)
        {
            if (plan.PathArcCount < 2) return;

            Color arcCol = StateToColor(plan.State, 0.95f);
            Vector2 prev;
            bool hasPrev = ProjectToGui(cam, plan.PathArc[0], out prev);
            for (int i = 1; i < plan.PathArcCount; i++)
            {
                Vector2 cur;
                bool hasCur = ProjectToGui(cam, plan.PathArc[i], out cur);
                if (hasPrev && hasCur)
                {
                    float width = Mathf.Lerp(5.8f, 3.0f, i / (float)plan.PathArcCount);
                    DrawLine(prev, cur, width, arcCol);
                }
                prev = cur;
                hasPrev = hasCur;
            }
        }

        private void DrawTargetReticle(Camera cam, AutopilotPlan plan)
        {
            Vector3 aimWorld = plan.PlanePos + plan.SmoothedDir * Mathf.Min(plan.LookaheadDist * 0.45f, 40f);
            Vector2 p;
            if (!ProjectToGui(cam, aimWorld, out p)) return;

            Color c = StateToColor(plan.State, 0.98f);
            float s = 16f;
            DrawLine(new Vector2(p.x - s, p.y - s), new Vector2(p.x - 6f, p.y - s), 2.8f, c);
            DrawLine(new Vector2(p.x - s, p.y - s), new Vector2(p.x - s, p.y - 6f), 2.8f, c);
            DrawLine(new Vector2(p.x + s, p.y - s), new Vector2(p.x + 6f, p.y - s), 2.8f, c);
            DrawLine(new Vector2(p.x + s, p.y - s), new Vector2(p.x + s, p.y - 6f), 2.8f, c);
            DrawLine(new Vector2(p.x - s, p.y + s), new Vector2(p.x - 6f, p.y + s), 2.8f, c);
            DrawLine(new Vector2(p.x - s, p.y + s), new Vector2(p.x - s, p.y + 6f), 2.8f, c);
            DrawLine(new Vector2(p.x + s, p.y + s), new Vector2(p.x + 6f, p.y + s), 2.8f, c);
            DrawLine(new Vector2(p.x + s, p.y + s), new Vector2(p.x + s, p.y + 6f), 2.8f, c);
            DrawRect(new Rect(p.x - 2f, p.y - 2f, 4f, 4f), Color.white);
        }

        private void DrawPlannerPanel(AutopilotPlan plan)
        {
            float panelW = 326f;
            float panelH = 342f;
            float x0 = Screen.width - panelW - 22f;
            float y0 = 22f;

            GUI.DrawTexture(new Rect(x0, y0, panelW, panelH), _panelBg);
            Color accent = StateToColor(plan.State, 0.98f);
            DrawRect(new Rect(x0, y0, panelW, 4f), accent);

            string stateName = plan.State.ToString().ToUpperInvariant();
            if (plan.State == AutopilotState.SeekTime) stateName = "SEEK TIME";
            else if (plan.State == AutopilotState.SeekPowerup) stateName = "SEEK " + plan.TargetPowerupLabel;
            else if (plan.State == AutopilotState.AvoidHazard) stateName = "AVOID HAZARD";
            else if (plan.State == AutopilotState.StallRecovery) stateName = "STALL REC";
            string stateLabel = plan.Engaged ? ("AP: " + stateName) : "AP: MONITOR (F6)";

            GUI.color = accent;
            GUI.Label(new Rect(x0 + 14f, y0 + 9f, panelW - 28f, 24f), stateLabel, _headerStyle);
            GUI.color = Color.white;

            // 7x5 Cost / Clearance Heatmap Grid (larger & clearer)
            float gx = x0 + 16f;
            float gy = y0 + 38f;
            float cw = 40f;
            float ch = 24f;
            float gap = 2.5f;
            float gridW = AutopilotController.GridCols * (cw + gap) - gap;
            float gridH = AutopilotController.GridRows * (ch + gap) - gap;

            for (int r = 0; r < AutopilotController.GridRows; r++)
            {
                for (int c = 0; c < AutopilotController.GridCols; c++)
                {
                    int idx = r * AutopilotController.GridCols + c;
                    PlannerRaySample s = plan.Rays[idx];
                    Rect cell = new Rect(gx + c * (cw + gap), gy + r * (ch + gap), cw, ch);

                    Color col = s.HazardPenalty > 0f
                        ? new Color(0.95f, 0.14f, 0.36f, 0.88f)
                        : ClearanceToColor(s.SmoothClearance, 0.82f);
                    DrawRect(cell, col);

                    if (s.IsBest)
                        DrawRectOutline(cell, 2.5f, Color.white);
                    else if (s.Hit && s.RawClearance < 0.35f)
                        DrawRectOutline(cell, 1.5f, new Color(1f, 0.15f, 0.15f, 0.95f));
                }
            }

            float yawSpan = (plan.State == AutopilotState.Escape) ? 62f : 36f;
            float pitchMin = (plan.State == AutopilotState.Escape) ? -14f : -20f;
            float pitchMax = (plan.State == AutopilotState.Escape) ? 24f : 24f;

            // Corridor target (cyan diamond)
            float nx = Mathf.InverseLerp(-yawSpan, yawSpan, plan.CorridorTargetYawDeg);
            float ny = Mathf.InverseLerp(pitchMax, pitchMin, plan.CorridorTargetPitchDeg);
            DrawDiamond(new Vector2(gx + nx * gridW, gy + ny * gridH), 6.5f, new Color(0.20f, 0.92f, 1.0f, 1.0f));

            // Target yellow Time gem (gold diamond)
            if (plan.HasTargetGem)
            {
                float gxN = Mathf.InverseLerp(-yawSpan, yawSpan, plan.TargetGemYawDeg);
                float gyN = Mathf.InverseLerp(pitchMax, pitchMin, plan.TargetGemPitchDeg);
                DrawDiamond(new Vector2(gx + gxN * gridW, gy + gyN * gridH), 7.0f, new Color(1.0f, 0.90f, 0.12f, 1.0f));
            }

            // Target powerup (lime green diamond)
            if (plan.HasTargetPowerup)
            {
                float pxN = Mathf.InverseLerp(-yawSpan, yawSpan, plan.TargetPowerupYawDeg);
                float pyN = Mathf.InverseLerp(pitchMax, pitchMin, plan.TargetPowerupPitchDeg);
                DrawDiamond(new Vector2(gx + pxN * gridW, gy + pyN * gridH), 7.2f, new Color(0.25f, 1.0f, 0.35f, 1.0f));
            }

            // Steering Vector Box
            float sy = gy + gridH + 14f;
            float boxSize = 64f;
            Rect steerBox = new Rect(x0 + 16f, sy, boxSize, boxSize);
            DrawRect(steerBox, new Color(0.08f, 0.12f, 0.17f, 0.94f));
            DrawRectOutline(steerBox, 1.5f, new Color(0.45f, 0.68f, 0.82f, 0.72f));
            Vector2 mid = new Vector2(steerBox.x + boxSize * 0.5f, steerBox.y + boxSize * 0.5f);
            DrawLine(new Vector2(steerBox.x + 2f, mid.y), new Vector2(steerBox.xMax - 2f, mid.y), 1f, new Color(1f, 1f, 1f, 0.22f));
            DrawLine(new Vector2(mid.x, steerBox.y + 2f), new Vector2(mid.x, steerBox.yMax - 2f), 1f, new Color(1f, 1f, 1f, 0.22f));
            Vector2 stickPt = new Vector2(
                mid.x + plan.CommandSteer.x * (boxSize * 0.42f),
                mid.y + plan.CommandSteer.y * (boxSize * 0.42f));
            DrawLine(mid, stickPt, 2.8f, accent);
            DrawRect(new Rect(stickPt.x - 4f, stickPt.y - 4f, 8f, 8f), Color.white);

            float tx = x0 + 92f;
            GUI.Label(new Rect(tx, sy + 1f, 224f, 20f),
                string.Format("YAW {0:+0.0;-0.0;0.0}\u00B0   PCH {1:+0.0;-0.0;0.0}\u00B0", plan.YawErrorDeg, plan.PitchErrorDeg), _monoStyle);
            GUI.Label(new Rect(tx, sy + 22f, 224f, 20f),
                string.Format("CLR {0:P0}   LA {1:F0}u", plan.BestClearance, plan.LookaheadDist), _monoStyle);
            GUI.Label(new Rect(tx, sy + 43f, 224f, 20f),
                string.Format("SPL {0}   HAZ {1}", plan.HasSpline ? string.Format("{0:F0}u", plan.CorridorDist) : "NONE", plan.HazardCount), _monoStyle);

            // Time & yellow particle row
            string timeStr = plan.HasTimeController ? string.Format("TIME {0:F1}s", plan.RemainingTime) : "TIME ---";
            string gemStr = plan.HasTargetGem
                ? string.Format("+{0}  {1:F0}u", plan.TimeGemsCollected, plan.TargetGemDist)
                : string.Format("+{0}  ({1})", plan.TimeGemsCollected, plan.TotalTimeGemsAhead);
            GUI.color = plan.UrgentTime
                ? new Color(1.0f, 0.42f, 0.16f, 1.0f)
                : new Color(1.0f, 0.92f, 0.28f, 1.0f);
            GUI.Label(new Rect(x0 + 16f, sy + boxSize + 10f, panelW - 28f, 20f),
                string.Format("{0}   |   {1}", timeStr, gemStr), _monoStyle);

            // Held powerup & used count row
            string heldStr = string.IsNullOrEmpty(plan.HeldPowerupLabel) ? "NONE" : plan.HeldPowerupLabel;
            GUI.color = new Color(0.36f, 1.0f, 0.50f, 1.0f);
            GUI.Label(new Rect(x0 + 16f, sy + boxSize + 31f, panelW - 28f, 20f),
                string.Format("ITEM {0}  |  USED {1}  |  URG {2:P0}", heldStr, plan.PowerupsUsed, plan.TimeUrgency), _monoStyle);
            GUI.color = Color.white;

            GUI.Label(new Rect(x0 + 10f, y0 + panelH - 24f, panelW - 20f, 18f),
                "F5 VIZ  \u00B7  F6 AP  \u00B7  F7 MUTE  \u00B7  F10 PACK", _tinyStyle);
        }

        private static bool ProjectToGui(Camera cam, Vector3 worldPos, out Vector2 guiPos)
        {
            Vector3 sp = cam.WorldToScreenPoint(worldPos);
            if (sp.z <= 0.1f)
            {
                guiPos = Vector2.zero;
                return false;
            }
            guiPos = new Vector2(sp.x, Screen.height - sp.y);
            return true;
        }

        private static Color PowerupColor(Powerup.PowerupType t, float alpha)
        {
            switch (t)
            {
                case Powerup.PowerupType.Will: return new Color(0.22f, 1.0f, 0.36f, alpha);
                case Powerup.PowerupType.Leap: return new Color(0.22f, 0.88f, 1.0f, alpha);
                case Powerup.PowerupType.Knowledge: return new Color(0.80f, 0.45f, 1.0f, alpha);
                default: return new Color(0.4f, 1.0f, 0.6f, alpha);
            }
        }

        private static Color ClearanceToColor(float c, float alpha)
        {
            if (c < 0.45f)
                return Color.Lerp(new Color(0.95f, 0.16f, 0.16f, alpha), new Color(0.96f, 0.72f, 0.12f, alpha), c / 0.45f);
            return Color.Lerp(new Color(0.96f, 0.72f, 0.12f, alpha), new Color(0.14f, 0.84f, 0.42f, alpha), (c - 0.45f) / 0.55f);
        }

        private static Color StateToColor(AutopilotState s, float alpha)
        {
            switch (s)
            {
                case AutopilotState.Navigate: return new Color(0.18f, 0.95f, 0.58f, alpha);
                case AutopilotState.SeekTime: return new Color(1.0f, 0.90f, 0.14f, alpha);
                case AutopilotState.SeekPowerup: return new Color(0.26f, 1.0f, 0.38f, alpha);
                case AutopilotState.Avoid: return new Color(1.0f, 0.65f, 0.12f, alpha);
                case AutopilotState.AvoidHazard: return new Color(1.0f, 0.22f, 0.44f, alpha);
                case AutopilotState.Escape: return new Color(1.0f, 0.22f, 0.22f, alpha);
                case AutopilotState.StallRecovery: return new Color(0.35f, 0.75f, 1.0f, alpha);
                default: return new Color(0.60f, 0.78f, 0.90f, alpha);
            }
        }

        private void DrawRect(Rect r, Color c)
        {
            Color prev = GUI.color;
            GUI.color = c;
            GUI.DrawTexture(r, _whiteTex);
            GUI.color = prev;
        }

        private void DrawRectOutline(Rect r, float t, Color c)
        {
            DrawRect(new Rect(r.x, r.y, r.width, t), c);
            DrawRect(new Rect(r.x, r.yMax - t, r.width, t), c);
            DrawRect(new Rect(r.x, r.y, t, r.height), c);
            DrawRect(new Rect(r.xMax - t, r.y, t, r.height), c);
        }

        private void DrawLine(Vector2 a, Vector2 b, float width, Color c)
        {
            Vector2 d = b - a;
            float len = d.magnitude;
            if (len < 0.5f) return;

            float angle = Mathf.Atan2(d.y, d.x) * Mathf.Rad2Deg;
            Matrix4x4 prevM = GUI.matrix;
            Color prevC = GUI.color;
            GUI.color = c;
            GUIUtility.RotateAroundPivot(angle, a);
            GUI.DrawTexture(new Rect(a.x, a.y - width * 0.5f, len, width), _whiteTex);
            GUI.matrix = prevM;
            GUI.color = prevC;
        }

        private void DrawDiamond(Vector2 p, float r, Color c)
        {
            DrawLine(new Vector2(p.x, p.y - r), new Vector2(p.x + r, p.y), 1.6f, c);
            DrawLine(new Vector2(p.x + r, p.y), new Vector2(p.x, p.y + r), 1.6f, c);
            DrawLine(new Vector2(p.x, p.y + r), new Vector2(p.x - r, p.y), 1.6f, c);
            DrawLine(new Vector2(p.x - r, p.y), new Vector2(p.x, p.y - r), 1.6f, c);
        }

        private void DrawCross(Vector2 p, float r, float w, Color c)
        {
            DrawLine(new Vector2(p.x - r, p.y - r), new Vector2(p.x + r, p.y + r), w, c);
            DrawLine(new Vector2(p.x - r, p.y + r), new Vector2(p.x + r, p.y - r), w, c);
        }

        private void DrawLabelAt(Vector2 pos, string text, Color c)
        {
            Rect r = new Rect(pos.x, pos.y, 110f, 20f);
            DrawRect(r, new Color(0.02f, 0.04f, 0.07f, 0.62f));
            Color prev = GUI.color;
            GUI.color = c;
            GUI.Label(r, text, _tinyStyle);
            GUI.color = prev;
        }
    }
}
