using System;
using System.Collections;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using UnityEngine;

namespace HS2_Studio_MCP
{
    /// <summary>
    /// Phase 4 Master Storyboard Compiler & Unified Multi-Plugin Scrubber:
    /// - Executes a complete scene storyboard (environment, lighting rig, PoseAlive directives,
    ///   AutomaticStudio character lanes, multi-shot Camera Director splines, and Timeline 1.5.6 sync)
    ///   in a single deterministic call.
    /// - Deterministically scrubs ALL active subsystems to timestamp t for Storyboard Contact Sheets.
    /// </summary>
    internal static class StoryboardCompilerService
    {
        public static Dictionary<string, object> CompileStoryboard(Dictionary<string, object> req)
        {
            var studio = global::Studio.Studio.Instance;
            if (studio == null)
                return new Dictionary<string, object> { { "ok", false }, { "error", "Studio not loaded." } };

            string name = StudioReflect.GetString(req, "name", "MCP_Storyboard");
            var steps = new List<object>();

            // 1. Optional Environment setup
            if (req.TryGetValue("environment", out var envRaw) && envRaw is Dictionary<string, object> envDict)
            {
                var r = AutomaticStudioAdapter.SetEnvironment(envDict);
                steps.Add(new Dictionary<string, object> { { "step", "environment" }, { "ok", r["ok"] } });
            }

            // 2. Optional Lighting Rig setup
            if (req.TryGetValue("lightingRig", out var lrRaw) && lrRaw is Dictionary<string, object> lrDict)
            {
                var r = AutomaticStudioAdapter.ApplyLightingRig(lrDict);
                steps.Add(new Dictionary<string, object> { { "step", "lightingRig" }, { "ok", r["ok"] }, { "result", r } });
            }

            // 3. Optional PoseAlive Directives (align -> pinFeet -> headAim -> proceduralLife)
            if (req.TryGetValue("poseAlive", out var paRaw) && paRaw is Dictionary<string, object> paDict)
            {
                if (paDict.TryGetValue("alignments", out var alRaw) && alRaw is IList alList)
                {
                    for (int i = 0; i < alList.Count; i++)
                        if (alList[i] is Dictionary<string, object> ad)
                            steps.Add(new Dictionary<string, object> { { "step", $"align_{i}" }, { "result", PoseAliveAdapter.AlignActors(ad) } });
                }
                if (paDict.TryGetValue("pinFeetKeys", out var pfRaw) && pfRaw is IList pfList)
                {
                    for (int i = 0; i < pfList.Count; i++)
                    {
                        try
                        {
                            int k = Convert.ToInt32(pfList[i]);
                            steps.Add(new Dictionary<string, object> { { "step", $"pinFeet_{k}" }, { "result", PoseAliveAdapter.PinFeetOrManagePins(new Dictionary<string, object> { { "actorKey", k }, { "action", "pin_feet" } }) } });
                        }
                        catch { }
                    }
                }
                if (paDict.TryGetValue("headAims", out var haRaw) && haRaw is IList haList)
                {
                    for (int i = 0; i < haList.Count; i++)
                        if (haList[i] is Dictionary<string, object> hd)
                            steps.Add(new Dictionary<string, object> { { "step", $"headAim_{i}" }, { "result", PoseAliveAdapter.SetHeadAim(hd) } });
                }
                if (paDict.TryGetValue("proceduralLife", out var lifeRaw) && lifeRaw is Dictionary<string, object> lifeDict)
                {
                    steps.Add(new Dictionary<string, object> { { "step", "proceduralLife" }, { "result", PoseAliveAdapter.SetProceduralLife(lifeDict) } });
                }
            }

            // 4. Optional AutomaticStudio Multi-Lane Sequence
            bool hasAutoSeq = false;
            if (req.TryGetValue("characterLanes", out var lanesRaw) && lanesRaw is IList laneList && laneList.Count > 0)
            {
                var seqReq = new Dictionary<string, object>
                {
                    { "name", name },
                    { "characterLanes", laneList },
                    { "playbackSpeed", StudioReflect.GetFloat(req, "playbackSpeed", 1.0f) },
                    { "loop", StudioReflect.GetBool(req, "loop", false) },
                    { "autoPlay", false }
                };
                var seqRes = AutomaticStudioAdapter.BuildSequence(seqReq);
                hasAutoSeq = StudioReflect.GetBool(seqRes, "ok", false);
                steps.Add(new Dictionary<string, object> { { "step", "automaticStudioSequence" }, { "result", seqRes } });
                if (hasAutoSeq)
                {
                    // v0.4.1: Apply t=0.05s animation pose BEFORE solving camera shots so skeletal bounds reflect real posture!
                    TryScrubAutomaticStudio(0.05f);
                    SpatialWorldService.InvalidateCache();
                }
            }

            // 5. Optional Multi-Shot Camera Director Track (solves shots AFTER actor placement/alignment & initial anim pose!)
            bool hasCamTrack = false;
            if (req.TryGetValue("cameraShots", out var shotsRaw) && shotsRaw is IList shotList && shotList.Count > 0)
            {
                var camReq = new Dictionary<string, object>
                {
                    { "name", name + "_Cam" },
                    { "shots", shotList },
                    { "loop", StudioReflect.GetBool(req, "loop", false) },
                    { "previewStart", true },
                    { "autoPlay", false }
                };
                var camRes = CameraDirectorService.BuildCameraTrack(camReq);
                hasCamTrack = StudioReflect.GetBool(camRes, "ok", false);
                steps.Add(new Dictionary<string, object> { { "step", "cameraDirectorTrack" }, { "result", camRes } });
            }

            // 6. Optional Unified Master Timeline 1.5.6 Bake & Sync
            Dictionary<string, object> syncRes = null;
            if (StudioReflect.GetBool(req, "bakeToTimeline", false))
            {
                syncRes = TimelineDirectorBridge.SyncMasterTimeline(new Dictionary<string, object>
                {
                    { "bakeAutomaticStudio", hasAutoSeq },
                    { "bakePoseAlive", StudioReflect.GetBool(req, "bakePoseAlive", false) },
                    { "bakeCamera", hasCamTrack },
                    { "poseAliveFps", StudioReflect.GetInt(req, "poseAliveFps", 10) }
                });
                steps.Add(new Dictionary<string, object> { { "step", "masterTimelineSync" }, { "result", syncRes } });
            }

            if (StudioReflect.GetBool(req, "autoPlay", false))
            {
                if (syncRes != null && StudioReflect.GetBool(syncRes, "ok", false))
                    TimelineDirectorBridge.ControlTimeline(new Dictionary<string, object> { { "command", "play" } });
                else
                {
                    if (hasAutoSeq) AutomaticStudioAdapter.ControlSequence(new Dictionary<string, object> { { "command", "play" } });
                    if (hasCamTrack) CameraDirectorService.Play();
                }
            }

            return new Dictionary<string, object>
            {
                { "ok", true },
                { "name", name },
                { "hasAutomaticStudioSequence", hasAutoSeq },
                { "hasCameraTrack", hasCamTrack },
                { "cameraDurationSec", Math.Round(CameraDirectorService.TotalDuration, 3) },
                { "stepCount", steps.Count },
                { "steps", steps }
            };
        }

        /// <summary>
        /// Deterministically evaluates AutomaticStudio + PoseAliveStudio + CameraDirector at timestamp t
        /// so Storyboard Contact Sheet captures show the exact synchronized frame at every cut.
        /// </summary>
        public static Dictionary<string, object> EvaluateUnifiedSceneAtTime(float t)
        {
            if (Plugin.Ecosystem != null && Plugin.Ecosystem.HasAutomaticStudio)
                TryScrubAutomaticStudio(t);

            if (Plugin.Ecosystem != null && Plugin.Ecosystem.HasPoseAliveStudio)
                TryScrubPoseAlive(t);

            if (CameraDirectorService.Shots.Count > 0)
                CameraDirectorService.EvaluateAtTime(t, applyToStudio: true);

            return new Dictionary<string, object>
            {
                { "timeSec", Math.Round(t, 3) },
                { "activeShot", CameraDirectorService.ActiveShotName }
            };
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void TryScrubAutomaticStudio(float t)
        {
            try
            {
                var proj = AutomaticStudio.Plugin.CurrentProject;
                var player = AutomaticStudio.Plugin.Player;
                if (proj != null && !proj.IsEmpty() && player != null)
                    player.EvaluateExternalTime(t);
            }
            catch { }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void TryScrubPoseAlive(float t)
        {
            try
            {
                var motion = PoseAliveStudio.Plugin.Motion;
                if (motion != null && motion.PoseCount >= 2)
                    motion.EvaluateAtTime(t);
                var life = PoseAliveStudio.Plugin.Life;
                if (life != null && life.MasterEnabled)
                    life.EvaluateForBake(t, motion != null && motion.PoseCount >= 2);
                PoseAliveStudio.Plugin.MountEngine?.SolveAllMounts();
                PoseAliveStudio.Plugin.PinSolver?.SolveAll();
                PoseAliveStudio.Plugin.MountEngine?.SolveAllHeadAims();
            }
            catch { }
        }
    }
}
