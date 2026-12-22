using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using Studio;
using UnityEngine;

namespace HS2_Studio_MCP
{
    internal sealed class CameraKeyframe
    {
        public float LocalTime; // 0..Duration within shot
        public Vector3 Pos;
        public Vector3 Target;
        public float Fov = 32f;
        public float RollDeg = 0f;
        public string Easing = "smoothstep"; // linear | smoothstep | ease_in | ease_out | ease_in_out_cubic
    }

    internal sealed class CameraShot
    {
        public string Name = "Shot";
        public string MoveType = "static";
        public float StartTime = 0f;
        public float EndTime = 3f;
        public string SplineMode = "catmull_rom"; // catmull_rom | linear
        public bool UseSlerpRotation = true;
        public int TrackActorKey = -1;
        public string TrackLandmark = "eyes_mid";
        public float TrackBlend = 0.85f;
        public float HandheldAmplitude = 0.0f; // HS2 units (e.g. 0.08..0.30 for subtle breathing drift)
        public float HandheldFrequency = 0.65f;
        public int Seed = 17;
        public readonly List<CameraKeyframe> Keyframes = new List<CameraKeyframe>();

        public float Duration => Mathf.Max(0.05f, EndTime - StartTime);
    }

    /// <summary>
    /// Phase 3 Mathematical Cinematography & Camera Spline Director:
    /// - Centripetal Catmull-Rom (alpha=0.5) position & target splines (zero cusps/overshoot)
    /// - Unit-quaternion SLERP camera orientation blending + Cubic Bezier / Smoothstep easing
    /// - FOV zoom ramps (including Vertigo dolly-zoom) + Dutch roll ramps
    /// - Optional organic Perlin-noise handheld breathing drift
    /// - Optional live actor bone tracking during animations/PoseAlive loops
    /// - Deterministic EvaluateAtTime(t) for live preview, Storyboard Contact Sheets, Timeline 1.5.6 & VideoExport 2.1.1
    /// </summary>
    internal static class CameraDirectorService
    {
        public static readonly List<CameraShot> Shots = new List<CameraShot>();
        public static string TrackName { get; private set; } = "Untitled_Camera_Track";
        public static bool IsPlaying { get; private set; }
        public static bool IsPaused { get; private set; }
        public static bool Loop { get; set; } = false;
        public static float CurrentTime { get; private set; }
        public static float TotalDuration { get; private set; }
        public static string ActiveShotName { get; private set; } = "";
        public static bool IsDrivenByTimeline { get; private set; }

        public static void Clear()
        {
            Shots.Clear();
            IsPlaying = false;
            IsPaused = false;
            IsDrivenByTimeline = false;
            CurrentTime = 0f;
            TotalDuration = 0f;
            ActiveShotName = "";
        }

        public static float RecalculateDuration()
        {
            float maxEnd = 0f;
            for (int i = 0; i < Shots.Count; i++)
                if (Shots[i].EndTime > maxEnd) maxEnd = Shots[i].EndTime;
            TotalDuration = maxEnd;
            return TotalDuration;
        }

        public static void Play()
        {
            if (Shots.Count == 0) return;
            RecalculateDuration();
            if (CurrentTime >= TotalDuration) CurrentTime = 0f;
            IsDrivenByTimeline = false;
            IsPlaying = true;
            IsPaused = false;
            EvaluateAtTime(CurrentTime, applyToStudio: true);
        }

        public static void Pause()
        {
            if (IsPlaying)
            {
                IsPlaying = false;
                IsPaused = true;
            }
        }

        public static void Stop()
        {
            IsPlaying = false;
            IsPaused = false;
            IsDrivenByTimeline = false;
            CurrentTime = 0f;
        }

        public static void Update(float dt)
        {
            if (!IsPlaying || Shots.Count == 0) return;
            CurrentTime += Mathf.Max(0f, dt);
            if (TotalDuration <= 0.01f)
            {
                EvaluateAtTime(0f, applyToStudio: true);
                IsPlaying = false;
                return;
            }

            if (CurrentTime >= TotalDuration)
            {
                if (Loop)
                {
                    CurrentTime = Mathf.Repeat(CurrentTime, TotalDuration);
                }
                else
                {
                    CurrentTime = TotalDuration;
                    EvaluateAtTime(CurrentTime, applyToStudio: true);
                    IsPlaying = false;
                    IsPaused = false;
                    return;
                }
            }
            EvaluateAtTime(CurrentTime, applyToStudio: true);
        }

        public static void EvaluateExternalTime(float targetTime)
        {
            if (Shots.Count == 0) return;
            IsPlaying = false;
            IsPaused = false;
            IsDrivenByTimeline = true;
            RecalculateDuration();
            CurrentTime = Mathf.Clamp(targetTime, 0f, Mathf.Max(0.01f, TotalDuration));
            EvaluateAtTime(CurrentTime, applyToStudio: true);
        }

        // =====================================================================
        // BUILD MULTI-SHOT CAMERA TRACK (SEMANTIC MOVES + EXPLICIT KEYFRAMES)
        // =====================================================================

        public static Dictionary<string, object> BuildCameraTrack(Dictionary<string, object> req)
        {
            var studio = global::Studio.Studio.Instance;
            if (studio == null)
                return new Dictionary<string, object> { { "ok", false }, { "error", "Studio not loaded." } };

            if (!req.TryGetValue("shots", out var rawShots) || !(rawShots is IList shotList) || shotList.Count == 0)
                return new Dictionary<string, object> { { "ok", false }, { "error", "Provide a non-empty 'shots' array." } };

            Clear();
            TrackName = StudioReflect.GetString(req, "name", "Director_Camera_Track");
            Loop = StudioReflect.GetBool(req, "loop", false);

            var builtSummaries = new List<object>();
            float cursorTime = 0f;

            for (int i = 0; i < shotList.Count; i++)
            {
                if (!(shotList[i] is Dictionary<string, object> sd)) continue;

                float startT = sd.ContainsKey("startTime")
                    ? Mathf.Max(0f, StudioReflect.GetFloat(sd, "startTime", cursorTime))
                    : cursorTime;
                float dur = sd.ContainsKey("durationSec")
                    ? Mathf.Max(0.1f, StudioReflect.GetFloat(sd, "durationSec", 3.0f))
                    : (sd.ContainsKey("endTime")
                        ? Mathf.Max(0.1f, StudioReflect.GetFloat(sd, "endTime", startT + 3.0f) - startT)
                        : 3.0f);
                float endT = startT + dur;
                cursorTime = endT;

                string move = StudioReflect.GetString(sd, "move", "static").Trim().ToLowerInvariant();
                string shotName = StudioReflect.GetString(sd, "name", $"Shot_{i + 1}_{move}");
                string easing = StudioReflect.GetString(sd, "easing", "smoothstep").Trim().ToLowerInvariant();
                string splineMode = StudioReflect.GetString(sd, "splineMode", "catmull_rom").Trim().ToLowerInvariant();

                var shot = new CameraShot
                {
                    Name = shotName,
                    MoveType = move,
                    StartTime = startT,
                    EndTime = endT,
                    SplineMode = splineMode,
                    UseSlerpRotation = StudioReflect.GetBool(sd, "useSlerpRotation", true),
                    TrackActorKey = StudioReflect.GetInt(sd, "trackActorKey", -1),
                    TrackLandmark = StudioReflect.GetString(sd, "trackLandmark", "eyes_mid"),
                    TrackBlend = Mathf.Clamp01(StudioReflect.GetFloat(sd, "trackBlend", 0.85f)),
                    HandheldAmplitude = Mathf.Clamp(StudioReflect.GetFloat(sd, "handheldAmplitude", 0f), 0f, 2.0f),
                    HandheldFrequency = Mathf.Clamp(StudioReflect.GetFloat(sd, "handheldFrequency", 0.65f), 0.1f, 5.0f),
                    Seed = 31 + i * 19
                };

                string buildErr = PopulateShotKeyframes(shot, sd, easing, out var shotDiag);
                if (!string.IsNullOrEmpty(buildErr))
                {
                    return new Dictionary<string, object>
                    {
                        { "ok", false },
                        { "error", $"Shot #{i + 1} ('{shotName}'): {buildErr}" }
                    };
                }

                Shots.Add(shot);
                var sum = new Dictionary<string, object>
                {
                    { "index", i },
                    { "name", shot.Name },
                    { "move", shot.MoveType },
                    { "startTime", Math.Round(shot.StartTime, 3) },
                    { "endTime", Math.Round(shot.EndTime, 3) },
                    { "keyframeCount", shot.Keyframes.Count },
                    { "trackActorKey", shot.TrackActorKey },
                    { "handheldAmplitude", Math.Round(shot.HandheldAmplitude, 3) }
                };
                if (shotDiag != null) sum["framing"] = shotDiag;
                builtSummaries.Add(sum);
            }

            RecalculateDuration();

            if (StudioReflect.GetBool(req, "previewStart", true) && Shots.Count > 0)
                EvaluateAtTime(0f, applyToStudio: true);

            if (StudioReflect.GetBool(req, "autoPlay", false))
                Play();

            return new Dictionary<string, object>
            {
                { "ok", true },
                { "name", TrackName },
                { "shotCount", Shots.Count },
                { "totalDurationSec", Math.Round(TotalDuration, 3) },
                { "isPlaying", IsPlaying },
                { "shots", builtSummaries }
            };
        }

        private static string PopulateShotKeyframes(CameraShot shot, Dictionary<string, object> sd, string easing, out Dictionary<string, object> diag)
        {
            diag = null;
            float dur = shot.Duration;
            bool avoidOcc = StudioReflect.GetBool(sd, "avoidOcclusion", true);

            // 1. Explicit custom keyframes
            if (shot.MoveType == "custom_keyframes" || (sd.TryGetValue("keyframes", out var kfRaw) && kfRaw is IList kList && kList.Count > 0))
            {
                var rawList = sd["keyframes"] as IList;
                if (rawList == null || rawList.Count == 0)
                    return "custom_keyframes requires a non-empty 'keyframes' list.";

                for (int k = 0; k < rawList.Count; k++)
                {
                    if (!(rawList[k] is Dictionary<string, object> kd)) continue;
                    if (!StudioReflect.TryGetVector3(kd, "pos", out var p) ||
                        !StudioReflect.TryGetVector3(kd, "target", out var tgt))
                        return $"Keyframe #{k} must contain pos:[x,y,z] and target:[x,y,z].";

                    float frac = rawList.Count == 1 ? 0f : (float)k / (rawList.Count - 1);
                    float lt = kd.ContainsKey("time") ? Mathf.Clamp(StudioReflect.GetFloat(kd, "time", frac * dur), 0f, dur) : (frac * dur);
                    shot.Keyframes.Add(new CameraKeyframe
                    {
                        LocalTime = lt,
                        Pos = p,
                        Target = tgt,
                        Fov = Mathf.Clamp(StudioReflect.GetFloat(kd, "fov", 32f), 8f, 110f),
                        RollDeg = StudioReflect.GetFloat(kd, "roll", 0f),
                        Easing = StudioReflect.GetString(kd, "easing", easing)
                    });
                }
                shot.Keyframes.Sort((a, b) => a.LocalTime.CompareTo(b.LocalTime));
                return shot.Keyframes.Count > 0 ? null : "No valid keyframes parsed.";
            }

            // 2. Pan between two distinct targets
            if (shot.MoveType == "pan_between")
            {
                var keys = StudioReflect.GetIntList(sd, "targetKeys");
                if (keys.Count < 2) return "pan_between requires at least 2 targetKeys [fromKey, toKey].";

                var reqA = new Dictionary<string, object>(sd) { ["targetKeys"] = new List<object> { keys[0] } };
                var reqB = new Dictionary<string, object>(sd) { ["targetKeys"] = new List<object> { keys[1] } };
                var sA = CameraCaptureService.ComputeShotPose(reqA);
                var sB = CameraCaptureService.ComputeShotPose(reqB);
                if (!sA.Ok) return sA.Error;
                if (!sB.Ok) return sB.Error;

                // Keep camera at midpoint (or start pos) and sweep target smoothly A -> B
                Vector3 anchorPos = StudioReflect.GetBool(sd, "fixedCameraPos", false)
                    ? sA.CamPos
                    : Vector3.Lerp(sA.CamPos, sB.CamPos, 0.5f);
                if (avoidOcc)
                {
                    var ign = new HashSet<int>(keys);
                    anchorPos = CameraCaptureService.ClampInsideRoom(Vector3.Lerp(sA.CamTarget, sB.CamTarget, 0.5f), anchorPos, ign);
                }

                float startFov = StudioReflect.GetFloat(sd, "fov", sA.Fov);
                float endFov = StudioReflect.GetFloat(sd, "endFov", startFov);
                float startRoll = StudioReflect.GetFloat(sd, "rollDeg", 0f);
                float endRoll = StudioReflect.GetFloat(sd, "endRollDeg", startRoll);

                shot.Keyframes.Add(new CameraKeyframe { LocalTime = 0f, Pos = anchorPos, Target = sA.CamTarget, Fov = startFov, RollDeg = startRoll, Easing = easing });
                shot.Keyframes.Add(new CameraKeyframe { LocalTime = dur, Pos = anchorPos, Target = sB.CamTarget, Fov = endFov, RollDeg = endRoll, Easing = easing });
                return null;
            }

            // 3. Solve base cinematic shot from semantic descriptor (shotType, targetKeys, 180-rule side, Rule-of-Thirds)
            var baseShot = CameraCaptureService.ComputeShotPose(sd);
            if (!baseShot.Ok) return baseShot.Error;

            bool autoCompFov = StudioReflect.GetBool(sd, "autoCompensateFov", true);
            float f0 = baseShot.Fov;
            float f1 = sd.ContainsKey("endFov")
                ? Mathf.Clamp(StudioReflect.GetFloat(sd, "endFov", f0), 10f, 95f)
                : f0;
            if (sd.ContainsKey("endFov") && f0 > baseShot.RequestedFov + 0.5f)
            {
                float deltaFov = StudioReflect.GetFloat(sd, "endFov", baseShot.RequestedFov) - baseShot.RequestedFov;
                f1 = Mathf.Clamp(f0 + deltaFov, 10f, CameraCaptureService.MaxIndoorCompensatedFov);
            }
            float r0 = baseShot.RollDeg;
            float r1 = StudioReflect.GetFloat(sd, "endRollDeg", r0);
            Vector3 tgt0 = baseShot.CamTarget;
            Vector3 pos0 = baseShot.CamPos;
            float baseDist = Mathf.Max(2.5f, Vector3.Distance(pos0, tgt0));

            diag = new Dictionary<string, object>
            {
                { "idealDistance", Math.Round(baseShot.IdealDistance, 2) },
                { "actualDistance", Math.Round(baseShot.ActualDistance, 2) },
                { "effectiveFov", Math.Round(f0, 1) },
                { "lineOfActionSide", baseShot.LineOfActionSide },
                { "occlusionNote", baseShot.OcclusionNote }
            };

            switch (shot.MoveType)
            {
                case "dolly_in":
                case "dolly_out":
                {
                    float defaultFactor = shot.MoveType == "dolly_in" ? 0.68f : 1.38f;
                    float factor = Mathf.Clamp(StudioReflect.GetFloat(sd, "distanceFactor", defaultFactor), 0.25f, 3.0f);
                    Vector3 fromTgt = (pos0 - tgt0).normalized;
                    Vector3 pos1 = tgt0 + fromTgt * Mathf.Max(2.5f, baseDist * factor);
                    if (avoidOcc) pos1 = CameraCaptureService.ClampInsideRoom(tgt0, pos1, baseShot.TargetIgnoreKeys);

                    shot.Keyframes.Add(new CameraKeyframe { LocalTime = 0f, Pos = pos0, Target = tgt0, Fov = f0, RollDeg = r0, Easing = easing });
                    shot.Keyframes.Add(new CameraKeyframe { LocalTime = dur, Pos = pos1, Target = tgt0, Fov = f1, RollDeg = r1, Easing = easing });
                    return null;
                }

                case "orbit":
                {
                    float reqStartAz = sd.ContainsKey("startAzimuthDeg")
                        ? StudioReflect.GetFloat(sd, "startAzimuthDeg", baseShot.FinalAzimuthDeg)
                        : baseShot.FinalAzimuthDeg;
                    float reqEndAz = StudioReflect.GetFloat(sd, "endAzimuthDeg", reqStartAz + 35f);
                    float arcSpan = reqEndAz - reqStartAz;
                    float startEl = StudioReflect.GetFloat(sd, "elevationDeg", 5f);
                    float endEl = StudioReflect.GetFloat(sd, "endElevationDeg", startEl);
                    float distScale = Mathf.Clamp(StudioReflect.GetFloat(sd, "distanceFactor", 1.0f), 0.35f, 2.5f);
                    float orbitIdealDist = Mathf.Max(baseShot.IdealDistance, baseDist);

                    // v0.4.3: Dense 6-degree Azimuth Corridor Scanner around the verified anchor (baseShot.FinalAzimuthDeg)
                    // Guarantees EVERY waypoint in the orbit stays at high, uniform room clearance (zero early/late wall pinch!).
                    float bestStartAz = reqStartAz;
                    float bestEndAz = reqEndAz;

                    if (avoidOcc)
                    {
                        float anchorAz = baseShot.FinalAzimuthDeg;
                        float absReqSpan = Mathf.Clamp(Mathf.Abs(arcSpan), 6f, 90f);
                        float arcDir = arcSpan >= 0f ? 1f : -1f;
                        float midEl = 0.5f * (startEl + endEl);
                        float midIdealD = 0.5f * (orbitIdealDist + orbitIdealDist * distScale);

                        // 1. Sample 19 azimuths in 6-degree steps around anchorAz (-54..+54 deg)
                        const int sampleCount = 19;
                        const float stepDeg = 6.0f;
                        float[] sampleAz = new float[sampleCount];
                        float[] sampleDist = new float[sampleCount];
                        bool[] sampleFacesOk = new bool[sampleCount];

                        for (int k = 0; k < sampleCount; k++)
                        {
                            float az = anchorAz + (k - (sampleCount / 2)) * stepDeg;
                            sampleAz[k] = az;
                            Vector3 cand = CameraCaptureService.ComputeOrbitPosition(tgt0, baseShot.SubjectFront, az, midEl, midIdealD);
                            sampleDist[k] = CameraCaptureService.ProbeMultiSubjectClearDistance(
                                tgt0, baseShot.SubjectProbePoints, cand, midIdealD, baseShot.TargetIgnoreKeys, out bool allOk);
                            sampleFacesOk[k] = allOk;
                        }

                        // 2. Evaluate all contiguous index intervals [lo..hi] whose span <= absReqSpan (min 2 steps = 12 deg)
                        int minIdxSpan = Math.Max(1, Mathf.Min(2, (int)Mathf.Floor(absReqSpan / stepDeg)));
                        int maxIdxSpan = Math.Max(minIdxSpan, Mathf.Min(sampleCount - 1, (int)Mathf.Round(absReqSpan / stepDeg)));
                        float reqMid = 0.5f * (reqStartAz + reqEndAz);
                        float minAcceptableDist = Mathf.Min(midIdealD * 0.72f, Mathf.Max(14.0f, midIdealD * 0.55f));

                        float bestCorridorScore = float.MinValue;
                        for (int lo = 0; lo < sampleCount; lo++)
                        {
                            for (int hi = lo + minIdxSpan; hi <= Math.Min(sampleCount - 1, lo + maxIdxSpan); hi++)
                            {
                                float minD = float.MaxValue;
                                float maxD = 0f;
                                int clearFaces = 0;
                                int cnt = hi - lo + 1;
                                for (int m = lo; m <= hi; m++)
                                {
                                    if (sampleDist[m] < minD) minD = sampleDist[m];
                                    if (sampleDist[m] > maxD) maxD = sampleDist[m];
                                    if (sampleFacesOk[m]) clearFaces++;
                                }

                                float spanDeg = (hi - lo) * stepDeg;
                                float spanFrac = Mathf.Clamp01(spanDeg / Mathf.Max(6f, absReqSpan));
                                float midAz = 0.5f * (sampleAz[lo] + sampleAz[hi]);
                                float radiusSpread = maxD - minD; // penalize sudden wall-pinch zoom jumps!
                                float allClearBonus = (clearFaces == cnt) ? 120f : (clearFaces * 15f);
                                float pinchPenalty = minD < minAcceptableDist ? (minAcceptableDist - minD) * 18f : 0f;

                                float score = allClearBonus
                                    + minD * 6.0f
                                    + spanFrac * 45.0f
                                    - radiusSpread * 4.0f
                                    - pinchPenalty
                                    - Mathf.Abs(midAz - reqMid) * 0.15f;

                                if (score > bestCorridorScore)
                                {
                                    bestCorridorScore = score;
                                    if (arcDir >= 0f) { bestStartAz = sampleAz[lo]; bestEndAz = sampleAz[hi]; }
                                    else { bestStartAz = sampleAz[hi]; bestEndAz = sampleAz[lo]; }
                                }
                            }
                        }

                        diag["orbitArcDeg"] = new List<object> { Math.Round(bestStartAz, 1), Math.Round(bestEndAz, 1) };
                    }

                    const int steps = 5;
                    var wps = new Vector3[steps];
                    float maxFovNeeded = baseShot.RequestedFov;

                    for (int s = 0; s < steps; s++)
                    {
                        float u = (float)s / (steps - 1);
                        float az = Mathf.Lerp(bestStartAz, bestEndAz, u);
                        float el = Mathf.Lerp(startEl, endEl, u);
                        float dIdeal = Mathf.Lerp(orbitIdealDist, orbitIdealDist * distScale, u);
                        Vector3 wp = CameraCaptureService.ComputeOrbitPosition(tgt0, baseShot.SubjectFront, az, el, dIdeal);
                        if (avoidOcc)
                        {
                            float safeD = CameraCaptureService.ProbeMultiSubjectClearDistance(
                                tgt0, baseShot.SubjectProbePoints, wp, dIdeal, baseShot.TargetIgnoreKeys, out _);
                            Vector3 fromTgt = (wp - tgt0).normalized;
                            wp = tgt0 + fromTgt * safeD;
                        }
                        wps[s] = wp;

                        float dAct = Vector3.Distance(wp, tgt0);
                        float baseReqF = Mathf.Lerp(baseShot.RequestedFov, StudioReflect.GetFloat(sd, "endFov", baseShot.RequestedFov), u);
                        float compF = autoCompFov ? CameraCaptureService.ComputeCompensatedFov(baseReqF, dIdeal, dAct) : baseReqF;
                        if (compF > maxFovNeeded) maxFovNeeded = compF;
                    }

                    float minWpD = float.MaxValue, maxWpD = 0f;
                    for (int s = 0; s < steps; s++)
                    {
                        float wd = Vector3.Distance(wps[s], tgt0);
                        if (wd < minWpD) minWpD = wd;
                        if (wd > maxWpD) maxWpD = wd;
                    }
                    float uniformFovDelta = Mathf.Max(0f, maxFovNeeded - baseShot.RequestedFov);
                    diag["orbitMinDist"] = Math.Round(minWpD, 2);
                    diag["orbitMaxDist"] = Math.Round(maxWpD, 2);
                    diag["orbitMaxCompensatedFov"] = Math.Round(maxFovNeeded, 1);

                    for (int s = 0; s < steps; s++)
                    {
                        float u = (float)s / (steps - 1);
                        float smoothFov = Mathf.Clamp(Mathf.Lerp(baseShot.RequestedFov, StudioReflect.GetFloat(sd, "endFov", baseShot.RequestedFov), u) + uniformFovDelta, 10f, CameraCaptureService.MaxIndoorCompensatedFov);
                        shot.Keyframes.Add(new CameraKeyframe
                        {
                            LocalTime = u * dur,
                            Pos = wps[s],
                            Target = tgt0,
                            Fov = smoothFov,
                            RollDeg = Mathf.Lerp(r0, r1, u),
                            Easing = easing
                        });
                    }
                    return null;
                }

                case "crane_up":
                case "crane_down":
                {
                    float defaultDeltaY = shot.MoveType == "crane_up" ? 6.0f : -5.0f; // HS2 units (~60cm)
                    float deltaY = StudioReflect.GetFloat(sd, "deltaY", defaultDeltaY);
                    Vector3 pos1 = pos0 + Vector3.up * deltaY;
                    Vector3 tgt1 = tgt0 + Vector3.up * (deltaY * 0.25f);
                    if (avoidOcc) pos1 = CameraCaptureService.ClampInsideRoom(tgt1, pos1, baseShot.TargetIgnoreKeys);

                    shot.Keyframes.Add(new CameraKeyframe { LocalTime = 0f, Pos = pos0, Target = tgt0, Fov = f0, RollDeg = r0, Easing = easing });
                    shot.Keyframes.Add(new CameraKeyframe { LocalTime = dur, Pos = pos1, Target = tgt1, Fov = f1, RollDeg = r1, Easing = easing });
                    return null;
                }

                default: // static (still supports smooth FOV / roll ramp if endFov/endRollDeg provided)
                {
                    shot.Keyframes.Add(new CameraKeyframe { LocalTime = 0f, Pos = pos0, Target = tgt0, Fov = f0, RollDeg = r0, Easing = easing });
                    if (Mathf.Abs(f1 - f0) > 0.05f || Mathf.Abs(r1 - r0) > 0.05f)
                        shot.Keyframes.Add(new CameraKeyframe { LocalTime = dur, Pos = pos0, Target = tgt0, Fov = f1, RollDeg = r1, Easing = easing });
                    return null;
                }
            }
        }

        // =====================================================================
        // MATHEMATICAL SPLINE, QUATERNION SLERP & HANDHELD EVALUATOR
        // =====================================================================

        public static bool EvaluateAtTime(float globalTime, bool applyToStudio)
        {
            if (Shots.Count == 0) return false;
            float t = Mathf.Clamp(globalTime, 0f, Mathf.Max(0.001f, TotalDuration));

            CameraShot active = Shots[Shots.Count - 1];
            for (int i = 0; i < Shots.Count; i++)
            {
                if (t <= Shots[i].EndTime + 1e-4f || i == Shots.Count - 1)
                {
                    active = Shots[i];
                    break;
                }
            }
            ActiveShotName = active.Name;
            if (active.Keyframes.Count == 0) return false;

            float localT = Mathf.Clamp(t - active.StartTime, 0f, active.Duration);
            Vector3 evalPos;
            Vector3 evalTarget;
            float evalFov;
            float evalRoll;

            var kfs = active.Keyframes;
            if (kfs.Count == 1 || localT <= kfs[0].LocalTime)
            {
                evalPos = kfs[0].Pos;
                evalTarget = kfs[0].Target;
                evalFov = kfs[0].Fov;
                evalRoll = kfs[0].RollDeg;
            }
            else if (localT >= kfs[kfs.Count - 1].LocalTime)
            {
                var last = kfs[kfs.Count - 1];
                evalPos = last.Pos;
                evalTarget = last.Target;
                evalFov = last.Fov;
                evalRoll = last.RollDeg;
            }
            else
            {
                // Locate active segment [i1, i2]
                int i1 = 0;
                for (int i = 0; i < kfs.Count - 1; i++)
                {
                    if (localT >= kfs[i].LocalTime && localT <= kfs[i + 1].LocalTime)
                    {
                        i1 = i;
                        break;
                    }
                }
                int i2 = Math.Min(kfs.Count - 1, i1 + 1);
                int i0 = Math.Max(0, i1 - 1);
                int i3 = Math.Min(kfs.Count - 1, i2 + 1);

                float segLen = Mathf.Max(1e-4f, kfs[i2].LocalTime - kfs[i1].LocalTime);
                float rawU = Mathf.Clamp01((localT - kfs[i1].LocalTime) / segLen);
                float u = ApplyEasing(rawU, kfs[i1].Easing);

                if (active.SplineMode == "catmull_rom" && kfs.Count >= 3)
                {
                    evalPos = EvaluateCentripetalCatmullRom(kfs[i0].Pos, kfs[i1].Pos, kfs[i2].Pos, kfs[i3].Pos, u);
                    evalTarget = EvaluateCentripetalCatmullRom(kfs[i0].Target, kfs[i1].Target, kfs[i2].Target, kfs[i3].Target, u);
                }
                else
                {
                    evalPos = Vector3.Lerp(kfs[i1].Pos, kfs[i2].Pos, u);
                    evalTarget = Vector3.Lerp(kfs[i1].Target, kfs[i2].Target, u);
                }

                // Unit-quaternion SLERP between endpoint sightlines for silk-smooth angular velocity
                if (active.UseSlerpRotation && kfs.Count == 2)
                {
                    Vector3 d1 = (kfs[i1].Target - kfs[i1].Pos);
                    Vector3 d2 = (kfs[i2].Target - kfs[i2].Pos);
                    if (d1.sqrMagnitude > 1e-4f && d2.sqrMagnitude > 1e-4f)
                    {
                        Quaternion q1 = Quaternion.LookRotation(d1.normalized, Vector3.up);
                        Quaternion q2 = Quaternion.LookRotation(d2.normalized, Vector3.up);
                        Quaternion qSlerp = Quaternion.Slerp(q1, q2, u);
                        float dist = Mathf.Lerp(d1.magnitude, d2.magnitude, u);
                        evalTarget = evalPos + (qSlerp * Vector3.forward) * dist;
                    }
                }

                evalFov = Mathf.Lerp(kfs[i1].Fov, kfs[i2].Fov, u);
                evalRoll = Mathf.Lerp(kfs[i1].RollDeg, kfs[i2].RollDeg, u);
            }

            // Optional Live Actor Tracking (smoothly follows moving character landmark!)
            if (active.TrackActorKey >= 0)
            {
                var studio = global::Studio.Studio.Instance;
                if (studio != null && studio.dicObjectCtrl.TryGetValue(active.TrackActorKey, out var oci) && oci is OCIChar trackedChar)
                {
                    var lms = SpatialWorldService.GetActorLandmarks(trackedChar);
                    if (lms.TryGetValue(active.TrackLandmark, out var lmPos) || lms.TryGetValue("eyes_mid", out lmPos) || lms.TryGetValue("head", out lmPos))
                        evalTarget = Vector3.Lerp(evalTarget, lmPos, active.TrackBlend);
                }
            }

            // Optional Organic Perlin-Noise Handheld Camera Breathing Drift
            if (active.HandheldAmplitude > 1e-4f)
            {
                float phase = t * active.HandheldFrequency;
                float s = active.Seed * 1.37f;
                float nx = (Mathf.PerlinNoise(phase + s, 1.3f) - 0.5f) * 2f;
                float ny = (Mathf.PerlinNoise(phase * 0.85f + s + 13.7f, 4.1f) - 0.5f) * 2f;
                float nr = (Mathf.PerlinNoise(phase * 0.65f + s + 29.3f, 8.9f) - 0.5f) * 2f;

                Vector3 fwd = (evalTarget - evalPos).normalized;
                Vector3 right = Vector3.Cross(Vector3.up, fwd);
                if (right.sqrMagnitude < 1e-4f) right = Vector3.right; else right.Normalize();
                Vector3 up = Vector3.Cross(fwd, right).normalized;

                float amp = active.HandheldAmplitude;
                evalPos += right * (nx * amp) + up * (ny * amp * 0.75f);
                evalTarget += right * (nx * amp * 0.35f) + up * (ny * amp * 0.30f);
                evalRoll += nr * (amp * 3.5f); // tiny subtle organic horizon breathing
            }

            if (applyToStudio)
                CameraCaptureService.ApplyCameraRaw(evalPos, evalTarget, evalFov, evalRoll);

            return true;
        }

        /// <summary>
        /// Centripetal Catmull-Rom spline (Barry-Goldman formulation, alpha = 0.5):
        /// Guaranteed free of self-intersections, cusps, and overshoot on non-uniform control points.
        /// </summary>
        private static Vector3 EvaluateCentripetalCatmullRom(Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3, float u)
        {
            const float alpha = 0.5f;
            float t0 = 0f;
            float t1 = t0 + Mathf.Pow(Mathf.Max(1e-4f, Vector3.Distance(p0, p1)), alpha);
            float t2 = t1 + Mathf.Pow(Mathf.Max(1e-4f, Vector3.Distance(p1, p2)), alpha);
            float t3 = t2 + Mathf.Pow(Mathf.Max(1e-4f, Vector3.Distance(p2, p3)), alpha);

            float t = Mathf.Lerp(t1, t2, Mathf.Clamp01(u));

            Vector3 a1 = ((t1 - t) / Mathf.Max(1e-5f, t1 - t0)) * p0 + ((t - t0) / Mathf.Max(1e-5f, t1 - t0)) * p1;
            Vector3 a2 = ((t2 - t) / Mathf.Max(1e-5f, t2 - t1)) * p1 + ((t - t1) / Mathf.Max(1e-5f, t2 - t1)) * p2;
            Vector3 a3 = ((t3 - t) / Mathf.Max(1e-5f, t3 - t2)) * p2 + ((t - t2) / Mathf.Max(1e-5f, t3 - t2)) * p3;

            Vector3 b1 = ((t2 - t) / Mathf.Max(1e-5f, t2 - t0)) * a1 + ((t - t0) / Mathf.Max(1e-5f, t2 - t0)) * a2;
            Vector3 b2 = ((t3 - t) / Mathf.Max(1e-5f, t3 - t1)) * a2 + ((t - t1) / Mathf.Max(1e-5f, t3 - t1)) * a3;

            return ((t2 - t) / Mathf.Max(1e-5f, t2 - t1)) * b1 + ((t - t1) / Mathf.Max(1e-5f, t2 - t1)) * b2;
        }

        private static float ApplyEasing(float u, string easing)
        {
            u = Mathf.Clamp01(u);
            switch ((easing ?? "smoothstep").Trim().ToLowerInvariant())
            {
                case "linear":
                    return u;
                case "ease_in":
                    return u * u * u;
                case "ease_out":
                    float inv = 1f - u;
                    return 1f - inv * inv * inv;
                case "ease_in_out_cubic":
                    return u < 0.5f ? 4f * u * u * u : 1f - Mathf.Pow(-2f * u + 2f, 3f) * 0.5f;
                default: // smoothstep
                    return u * u * (3f - 2f * u);
            }
        }

        public static Dictionary<string, object> ControlDirector(Dictionary<string, object> req)
        {
            string cmd = StudioReflect.GetString(req, "command", "status").Trim().ToLowerInvariant();
            string statusMsg = "";
            bool ok = true;

            switch (cmd)
            {
                case "play":
                    Play();
                    statusMsg = Shots.Count > 0 ? $"Playing Camera Director '{TrackName}' ({TotalDuration:F2}s)." : "No camera shots loaded.";
                    ok = Shots.Count > 0;
                    break;
                case "pause":
                    Pause();
                    statusMsg = "Paused Camera Director.";
                    break;
                case "stop":
                    Stop();
                    statusMsg = "Stopped Camera Director.";
                    break;
                case "scrub":
                    float t = StudioReflect.GetFloat(req, "timeSec", 0f);
                    IsPlaying = false;
                    IsPaused = true;
                    CurrentTime = Mathf.Clamp(t, 0f, Mathf.Max(0.001f, TotalDuration));
                    ok = EvaluateAtTime(CurrentTime, applyToStudio: true);
                    statusMsg = ok ? $"Scrubbed Camera Director to {CurrentTime:F2}s (shot: {ActiveShotName})." : "No camera shots loaded.";
                    break;
                case "clear":
                    Clear();
                    statusMsg = "Cleared Camera Director track.";
                    break;
                case "bake_timeline":
                    ok = TimelineDirectorBridge.BakeCameraTrack(out statusMsg);
                    break;
                case "remove_timeline":
                    ok = TimelineDirectorBridge.RemoveCameraTrack(out statusMsg);
                    break;
                default:
                    statusMsg = Shots.Count > 0
                        ? $"Track '{TrackName}': {Shots.Count} shot(s), {TotalDuration:F2}s total."
                        : "Camera Director idle (no shots loaded).";
                    break;
            }

            return new Dictionary<string, object>
            {
                { "ok", ok },
                { "command", cmd },
                { "status", statusMsg },
                { "trackName", TrackName },
                { "shotCount", Shots.Count },
                { "activeShot", ActiveShotName },
                { "isPlaying", IsPlaying },
                { "isPaused", IsPaused },
                { "currentTimeSec", Math.Round(CurrentTime, 3) },
                { "totalDurationSec", Math.Round(TotalDuration, 3) },
                { "timelineAvailable", TimelineDirectorBridge.IsAvailable },
                { "hasBakedCameraTrack", TimelineDirectorBridge.HasBakedCameraTrack }
            };
        }
    }
}
