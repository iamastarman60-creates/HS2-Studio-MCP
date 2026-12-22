using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Xml;
using HarmonyLib;
using Studio;
using UnityEngine;

namespace HS2_Studio_MCP
{
    /// <summary>
    /// Phase 3 & 4 Master Timeline 1.5.6 Bridge:
    /// - Registers a dedicated global 'HS2_Studio_MCP -> Camera Director' track via AddInterpolableModelStatic
    /// - Drives CameraDirectorService deterministically during Timeline playback, scrubbing, and VideoExport 2.1.1 rendering
    /// - Coordinates unified Timeline baking & duration sync across AutomaticStudio + PoseAliveStudio + Camera Director
    /// </summary>
    internal static class TimelineDirectorBridge
    {
        private const string OwnerId = "HS2_Studio_MCP";
        private const string TrackId = "cameraDirectorTime";
        private const string TrackDisplayName = "Camera Director";

        private static Type _timelineType;
        private static bool _registered;
        private static float? _bakeValueOverride;

        public static bool IsAvailable => ResolveTimelineType() != null;
        public static bool HasBakedCameraTrack { get; private set; }
        public static float LastBakedDuration { get; private set; }

        private static Type ResolveTimelineType()
        {
            if (_timelineType == null)
                _timelineType = AccessTools.TypeByName("Timeline.Timeline");
            return _timelineType;
        }

        private static object GetTimelineInstance()
        {
            var t = ResolveTimelineType();
            if (t == null) return null;

            var selfField = AccessTools.Field(t, "_self") ?? AccessTools.Field(t, "instance") ?? AccessTools.Field(t, "_instance");
            if (selfField != null)
            {
                var val = selfField.GetValue(null);
                if (val != null) return val;
            }
            if (typeof(UnityEngine.Object).IsAssignableFrom(t))
                return UnityEngine.Object.FindObjectOfType(t);
            return null;
        }

        public static bool TryRegister()
        {
            if (_registered) return true;
            var tlType = ResolveTimelineType();
            if (tlType == null) return false;

            try
            {
                var addStatic = AccessTools.Method(tlType, "AddInterpolableModelStatic");
                if (addStatic == null) return false;
                var ps = addStatic.GetParameters();
                if (ps.Length < 14) return false;

                Type interpDelType = ps[4].ParameterType;
                var interpMethod = typeof(TimelineDirectorBridge).GetMethod(nameof(OnTimelineInterpolate), BindingFlags.NonPublic | BindingFlags.Static);
                Delegate onInterpolate = Delegate.CreateDelegate(interpDelType, interpMethod);

                Func<ObjectCtrlInfo, bool> isCompatible = _ => true;
                Func<ObjectCtrlInfo, object, object> getValue = (_, __) => _bakeValueOverride ?? CameraDirectorService.CurrentTime;
                Func<object, XmlNode, object> readXml = (_, node) =>
                {
                    try
                    {
                        var attr = node?.Attributes?["value"];
                        return attr != null ? XmlConvert.ToSingle(attr.Value) : 0f;
                    }
                    catch { return 0f; }
                };
                Action<object, XmlTextWriter, object> writeXml = (_, writer, val) =>
                {
                    float f = val != null ? Convert.ToSingle(val, CultureInfo.InvariantCulture) : 0f;
                    writer.WriteAttributeString("value", XmlConvert.ToString(f));
                };
                Func<ObjectCtrlInfo, object, object, object, bool> checkIntegrity = (_, __, left, right) => left is float && right is float;

                object[] invokeArgs = new object[ps.Length];
                invokeArgs[0] = OwnerId;
                invokeArgs[1] = TrackId;
                invokeArgs[2] = null;
                invokeArgs[3] = TrackDisplayName;
                invokeArgs[4] = onInterpolate; // interpolateBefore (matches AutomaticStudio; guaranteed to execute on every Timeline frame!)
                invokeArgs[5] = null;          // interpolateAfter
                invokeArgs[6] = isCompatible;
                invokeArgs[7] = getValue;
                invokeArgs[8] = readXml;
                invokeArgs[9] = writeXml;
                invokeArgs[10] = null;
                invokeArgs[11] = null;
                invokeArgs[12] = checkIntegrity;
                invokeArgs[13] = false;        // single global master camera track
                if (ps.Length > 14) invokeArgs[14] = null;
                if (ps.Length > 15) invokeArgs[15] = null;

                addStatic.Invoke(null, invokeArgs);
                _registered = true;
                Plugin.Log?.LogInfo("TimelineDirectorBridge: Registered 'HS2_Studio_MCP -> Camera Director' track with Timeline 1.5.6.");
                return true;
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning("TimelineDirectorBridge.TryRegister failed: " + ex.Message);
                return false;
            }
        }

        private static void OnTimelineInterpolate(ObjectCtrlInfo oci, object parameter, object leftValue, object rightValue, float factor)
        {
            if (CameraDirectorService.Shots.Count == 0 || leftValue == null || rightValue == null) return;
            try
            {
                float left = Convert.ToSingle(leftValue, CultureInfo.InvariantCulture);
                float right = Convert.ToSingle(rightValue, CultureInfo.InvariantCulture);
                float camTime = Mathf.Lerp(left, right, factor);
                CameraDirectorService.EvaluateExternalTime(camTime);
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogDebug("TimelineDirectorBridge.OnTimelineInterpolate: " + ex.Message);
            }
        }

        /// <summary>
        /// v0.4.4: Called from Plugin.LateUpdate() so CameraControl.LateUpdate() can NEVER overwrite
        /// CameraDirector cuts/splines while Timeline 1.5.6 is actively playing. Yields immediately when paused.
        /// </summary>
        public static void TickLateUpdate()
        {
            if (!HasBakedCameraTrack || CameraDirectorService.Shots.Count == 0) return;
            var tl = GetTimelineInstance();
            if (tl == null) return;
            if (!StudioReflect.GetMember<bool>(tl, "isPlaying", false)) return;

            float pt = StudioReflect.GetMember<float>(tl, "playbackTime", -1f);
            if (pt >= 0f)
                CameraDirectorService.EvaluateExternalTime(pt);
        }

        public static bool BakeCameraTrack(out string status, float? overrideDuration = null)
        {
            if (!TryRegister())
            {
                status = "Timeline 1.5.6 plugin not found or failed to register.";
                return false;
            }

            if (CameraDirectorService.Shots.Count == 0)
            {
                status = "Build a camera track with studio_camera_build_track before baking to Timeline.";
                return false;
            }

            float camDur = CameraDirectorService.RecalculateDuration();
            float targetDur = Mathf.Max(0.1f, overrideDuration ?? camDur);

            var tl = GetTimelineInstance();
            if (tl == null)
            {
                status = "Timeline instance not active yet (open Timeline with Ctrl+T once if needed).";
                return false;
            }

            try
            {
                CameraDirectorService.Stop();

                var existing = FindOurInterpolable(tl);
                if (existing != null)
                    AccessTools.Method(_timelineType, "RemoveInterpolable")?.Invoke(tl, new[] { existing });

                var model = FindOurModel(tl);
                if (model == null)
                {
                    status = "Could not locate registered HS2_Studio_MCP Camera Director model inside Timeline.";
                    return false;
                }

                var addInterpMi = AccessTools.Method(_timelineType, "AddInterpolable");
                var addKfMi = AccessTools.Method(_timelineType, "AddKeyframe");
                if (addInterpMi == null || addKfMi == null)
                {
                    status = "Timeline AddInterpolable/AddKeyframe methods unavailable.";
                    return false;
                }

                addInterpMi.Invoke(tl, new[] { model });
                var interp = FindOurInterpolable(tl);
                if (interp == null)
                {
                    status = "Timeline created Camera Director track, but handle lookup failed.";
                    return false;
                }

                SetTimelineDuration(tl, targetDur);

                _bakeValueOverride = 0f;
                addKfMi.Invoke(tl, new object[] { interp, 0f });

                _bakeValueOverride = camDur;
                addKfMi.Invoke(tl, new object[] { interp, camDur });
                _bakeValueOverride = null;

                ForceLinearCurves(interp);

                AccessTools.Method(_timelineType, "UpdateInterpolablesView")?.Invoke(tl, null);
                AccessTools.Method(_timelineType, "UpdateGrid")?.Invoke(tl, null);
                SeekTimelineRaw(tl, 0f);

                HasBakedCameraTrack = true;
                LastBakedDuration = camDur;
                status = $"Baked Camera Director track to Timeline 1.5.6 (0.0s -> {camDur:F2}s, {CameraDirectorService.Shots.Count} shot(s)).";
                return true;
            }
            catch (Exception ex)
            {
                _bakeValueOverride = null;
                status = "Camera Timeline bake failed: " + ex.Message;
                return false;
            }
        }

        public static bool RemoveCameraTrack(out string status)
        {
            var tl = GetTimelineInstance();
            if (tl == null) { status = "Timeline not active."; return false; }
            try
            {
                var existing = FindOurInterpolable(tl);
                if (existing == null)
                {
                    HasBakedCameraTrack = false;
                    status = "No Camera Director track present in Timeline.";
                    return false;
                }
                AccessTools.Method(_timelineType, "RemoveInterpolable")?.Invoke(tl, new[] { existing });
                AccessTools.Method(_timelineType, "UpdateInterpolablesView")?.Invoke(tl, null);
                HasBakedCameraTrack = false;
                status = "Removed HS2_Studio_MCP Camera Director track from Timeline.";
                return true;
            }
            catch (Exception ex)
            {
                status = "Remove Camera track failed: " + ex.Message;
                return false;
            }
        }

        /// <summary>
        /// Phase 4 Master Unified Timeline Sync:
        /// Coordinates AutomaticStudio (Sequence Time track) + PoseAliveStudio (optional FK/IK/Face baker)
        /// + HS2_Studio_MCP (Camera Director track) onto a single synchronized Timeline 1.5.6 duration!
        /// </summary>
        public static Dictionary<string, object> SyncMasterTimeline(Dictionary<string, object> req)
        {
            bool bakeAuto = StudioReflect.GetBool(req, "bakeAutomaticStudio", true);
            bool bakePoseAlive = StudioReflect.GetBool(req, "bakePoseAlive", false);
            bool bakeCamera = StudioReflect.GetBool(req, "bakeCamera", true);
            int poseAliveFps = Math.Max(4, Math.Min(60, StudioReflect.GetInt(req, "poseAliveFps", 10)));
            float explicitDur = StudioReflect.GetFloat(req, "durationSec", 0f);

            var notes = new List<object>();
            float autoDur = 0f, poseDur = 0f, camDur = 0f;
            bool autoOk = false, poseOk = false, camOk = false;

            if (bakeAuto && Plugin.Ecosystem != null && Plugin.Ecosystem.HasAutomaticStudio)
            {
                autoOk = TryBakeAutomaticStudio(out autoDur, out string autoMsg);
                notes.Add($"AutomaticStudio: {autoMsg}");
            }

            if (bakeCamera && CameraDirectorService.Shots.Count > 0)
            {
                camDur = CameraDirectorService.RecalculateDuration();
            }

            float masterDur = Mathf.Max(explicitDur, Mathf.Max(autoDur, camDur));

            if (bakePoseAlive && Plugin.Ecosystem != null && Plugin.Ecosystem.HasPoseAliveStudio)
            {
                poseOk = TryStartPoseAliveBake(masterDur > 0.1f ? masterDur : 4.0f, poseAliveFps, out poseDur, out string paMsg);
                notes.Add($"PoseAliveStudio: {paMsg}");
                if (poseDur > masterDur) masterDur = poseDur;
            }

            if (bakeCamera && CameraDirectorService.Shots.Count > 0)
            {
                camOk = BakeCameraTrack(out string camMsg, masterDur > 0.1f ? masterDur : (float?)null);
                notes.Add($"CameraDirector: {camMsg}");
            }

            var tl = GetTimelineInstance();
            if (tl != null && masterDur > 0.1f)
            {
                SetTimelineDuration(tl, masterDur);
                SeekTimelineRaw(tl, 0f);
            }

            return new Dictionary<string, object>
            {
                { "ok", autoOk || camOk || poseOk },
                { "masterDurationSec", Math.Round(masterDur, 3) },
                { "automaticStudioBaked", autoOk },
                { "poseAliveBakeStarted", poseOk },
                { "cameraDirectorBaked", camOk },
                { "timelineAvailable", IsAvailable },
                { "notes", notes }
            };
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool TryBakeAutomaticStudio(out float duration, out string msg)
        {
            duration = 0f;
            msg = "Skipped (empty project).";
            try
            {
                var proj = AutomaticStudio.Plugin.CurrentProject;
                var player = AutomaticStudio.Plugin.Player;
                if (proj == null || proj.IsEmpty() || player == null) return false;
                AutomaticStudio.Core.TimelineBridge.TryRegister();
                bool ok = AutomaticStudio.Core.TimelineBridge.BakeToTimeline(proj, player, out msg);
                if (ok) duration = AutomaticStudio.Core.TimelineBridge.LastBakedDuration;
                return ok;
            }
            catch (Exception ex) { msg = ex.Message; return false; }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool TryStartPoseAliveBake(float duration, int fps, out float bakedDur, out string msg)
        {
            bakedDur = duration;
            msg = "Skipped.";
            try
            {
                var baker = PoseAliveStudio.Plugin.Baker;
                if (baker == null) { msg = "PoseAlive Baker unavailable."; return false; }
                baker.BakeDuration = Mathf.Clamp(duration, 0.5f, 300f);
                baker.SampleRateFps = fps;
                bool ok = baker.StartBake(null, out msg);
                return ok;
            }
            catch (Exception ex) { msg = ex.Message; return false; }
        }

        public static Dictionary<string, object> ControlTimeline(Dictionary<string, object> req)
        {
            string cmd = StudioReflect.GetString(req, "command", "status").Trim().ToLowerInvariant();
            var tl = GetTimelineInstance();
            if (tl == null)
                return new Dictionary<string, object> { { "ok", false }, { "error", "Timeline 1.5.6 instance not active." } };

            string msg = "";
            bool ok = true;
            try
            {
                switch (cmd)
                {
                    case "play":
                        if (StudioReflect.GetBool(req, "hideGuides", false))
                            CameraCaptureService.SetViewportGuidesVisible(false);
                        AccessTools.Method(_timelineType, "Play")?.Invoke(tl, null);
                        msg = "Started Timeline 1.5.6 playback.";
                        break;
                    case "pause":
                        AccessTools.Method(_timelineType, "Pause")?.Invoke(tl, null);
                        msg = "Paused Timeline 1.5.6 playback.";
                        break;
                    case "stop":
                        var stopMi = AccessTools.Method(_timelineType, "Stop") ?? AccessTools.Method(_timelineType, "Pause");
                        stopMi?.Invoke(tl, null);
                        SeekTimelineRaw(tl, 0f);
                        msg = "Stopped Timeline 1.5.6 and rewound to 0.00s.";
                        break;
                    case "seek":
                        float t = Mathf.Max(0f, StudioReflect.GetFloat(req, "timeSec", 0f));
                        SeekTimelineRaw(tl, t);
                        msg = $"Seeked Timeline 1.5.6 to {t:F2}s.";
                        break;
                    case "toggle_ui":
                        AccessTools.Method(_timelineType, "ToggleUiVisible")?.Invoke(tl, null);
                        msg = "Toggled Timeline 1.5.6 UI window.";
                        break;
                    default:
                        msg = "Timeline 1.5.6 status retrieved.";
                        break;
                }
            }
            catch (Exception ex) { ok = false; msg = ex.Message; }

            bool isPlaying = StudioReflect.GetMember<bool>(tl, "isPlaying", false);
            float dur = StudioReflect.GetMember<float>(tl, "duration", 0f);
            float curT = StudioReflect.GetMember<float>(tl, "playbackTime", 0f);

            return new Dictionary<string, object>
            {
                { "ok", ok },
                { "command", cmd },
                { "status", msg },
                { "isPlaying", isPlaying },
                { "playbackTimeSec", Math.Round(curT, 3) },
                { "durationSec", Math.Round(dur, 3) },
                { "hasBakedCameraTrack", HasBakedCameraTrack }
            };
        }

        private static void SeekTimelineRaw(object tl, float t)
        {
            var mi = AccessTools.Method(_timelineType, "SeekPlaybackTime") ?? AccessTools.Method(_timelineType, "Seek");
            mi?.Invoke(tl, new object[] { t });
        }

        private static object FindOurInterpolable(object tl)
        {
            var getAll = AccessTools.Method(_timelineType, "GetAllInterpolables");
            if (getAll == null) return null;
            var all = getAll.Invoke(tl, new object[] { false }) as IEnumerable;
            if (all == null) return null;
            foreach (var item in all)
            {
                if (item == null) continue;
                string owner = StudioReflect.GetMember<string>(item, "owner", null);
                string id = StudioReflect.GetMember<string>(item, "id", null);
                if (string.Equals(owner, OwnerId, StringComparison.Ordinal) &&
                    string.Equals(id, TrackId, StringComparison.Ordinal))
                    return item;
            }
            return null;
        }

        private static object FindOurModel(object tl)
        {
            var flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
            foreach (var fi in _timelineType.GetFields(flags))
            {
                object container = null;
                try { container = fi.IsStatic ? fi.GetValue(null) : fi.GetValue(tl); } catch { continue; }
                var found = SearchModelContainer(container);
                if (found != null) return found;
            }
            return null;
        }

        private static object SearchModelContainer(object container)
        {
            if (container == null || container is string) return null;
            if (container is IDictionary dict)
            {
                foreach (DictionaryEntry e in dict)
                {
                    if (IsOurModel(e.Value)) return e.Value;
                    if (e.Value is IEnumerable sub && !(e.Value is string))
                        foreach (var item in sub) if (IsOurModel(item)) return item;
                }
                return null;
            }
            if (container is IEnumerable seq)
                foreach (var item in seq) if (IsOurModel(item)) return item;
            return null;
        }

        private static bool IsOurModel(object obj)
        {
            if (obj == null || obj.GetType().Name != "InterpolableModel") return false;
            return string.Equals(StudioReflect.GetMember<string>(obj, "owner", null), OwnerId, StringComparison.Ordinal) &&
                   string.Equals(StudioReflect.GetMember<string>(obj, "id", null), TrackId, StringComparison.Ordinal);
        }

        private static void SetTimelineDuration(object tl, float seconds)
        {
            int mins = Mathf.FloorToInt(seconds / 60f);
            float remSec = seconds - mins * 60f;
            string mmss = $"{mins:00}:{remSec.ToString("00.00", CultureInfo.InvariantCulture)}";

            var updateDur = AccessTools.Method(_timelineType, "UpdateDuration");
            var getDur = AccessTools.Method(_timelineType, "get_duration");
            if (updateDur != null)
            {
                updateDur.Invoke(tl, new object[] { mmss });
                if (getDur != null)
                {
                    float cur = Convert.ToSingle(getDur.Invoke(tl, null), CultureInfo.InvariantCulture);
                    if (Mathf.Abs(cur - seconds) <= 0.15f) return;
                }
                updateDur.Invoke(tl, new object[] { seconds.ToString("0.00", CultureInfo.InvariantCulture) });
                if (getDur != null)
                {
                    float cur = Convert.ToSingle(getDur.Invoke(tl, null), CultureInfo.InvariantCulture);
                    if (Mathf.Abs(cur - seconds) <= 0.15f) return;
                }
            }
            StudioReflect.SetMember(tl, "_duration", seconds);
        }

        private static void ForceLinearCurves(object interp)
        {
            try
            {
                var kfs = StudioReflect.GetMemberRaw(interp, "keyframes") as IDictionary;
                if (kfs == null) return;
                foreach (DictionaryEntry e in kfs)
                    if (e.Value != null)
                        StudioReflect.SetMember(e.Value, "curve", AnimationCurve.Linear(0f, 0f, 1f, 1f));
            }
            catch { }
        }
    }
}
