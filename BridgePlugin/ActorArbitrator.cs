using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace HS2_Studio_MCP
{
    internal enum ActorDriverMode
    {
        None,
        AutomaticStudioAnim,
        AutomaticStudioPose,
        PoseAlive
    }

    internal enum FaceAuthorityMode
    {
        None,
        AutomaticStudio,
        PoseAlive
    }

    internal sealed class ActorOwnershipRecord
    {
        public int ObjectKey;
        public ActorDriverMode BodyDriver = ActorDriverMode.None;
        public FaceAuthorityMode FaceAuthority = FaceAuthorityMode.None;
        public string LastAction = "";
    }

    /// <summary>
    /// Enforces single-writer bone & expression ownership between AutomaticStudio and PoseAliveStudio
    /// so Update()/LateUpdate() solvers never fight over the same character.
    /// </summary>
    internal static class ActorArbitrator
    {
        private static readonly Dictionary<int, ActorOwnershipRecord> Records = new Dictionary<int, ActorOwnershipRecord>();

        private static ActorOwnershipRecord GetOrCreate(int objectKey)
        {
            if (!Records.TryGetValue(objectKey, out var rec))
            {
                rec = new ActorOwnershipRecord { ObjectKey = objectKey };
                Records[objectKey] = rec;
            }
            return rec;
        }

        public static void ClaimBodyForAutomaticStudio(int objectKey, bool isAnimClip, string actionNote)
        {
            var rec = GetOrCreate(objectKey);
            if (Plugin.Ecosystem != null && Plugin.Ecosystem.HasPoseAliveStudio)
            {
                TrySuspendPoseAliveForActor(objectKey, pauseLifeIfActive: isAnimClip);
            }
            rec.BodyDriver = isAnimClip ? ActorDriverMode.AutomaticStudioAnim : ActorDriverMode.AutomaticStudioPose;
            rec.LastAction = actionNote ?? "";
        }

        public static void ClaimFaceForAutomaticStudio(int objectKey, string actionNote)
        {
            var rec = GetOrCreate(objectKey);
            rec.FaceAuthority = FaceAuthorityMode.AutomaticStudio;
            rec.LastAction = actionNote ?? "";
        }

        public static void ClaimBodyForPoseAlive(int objectKey, bool claimFace, string actionNote)
        {
            var rec = GetOrCreate(objectKey);
            if (Plugin.Ecosystem != null && Plugin.Ecosystem.HasAutomaticStudio)
            {
                TrySuspendAutomaticStudioForActor(objectKey, clearFaceOverrides: claimFace);
            }
            rec.BodyDriver = ActorDriverMode.PoseAlive;
            if (claimFace) rec.FaceAuthority = FaceAuthorityMode.PoseAlive;
            rec.LastAction = actionNote ?? "";
        }

        public static void ClaimAllForPoseAlive(bool claimFace, string actionNote)
        {
            if (Plugin.Ecosystem != null && Plugin.Ecosystem.HasAutomaticStudio)
            {
                TryStopAutomaticStudioPlayback();
            }
            var studio = global::Studio.Studio.Instance;
            if (studio?.dicObjectCtrl != null)
            {
                foreach (var kv in studio.dicObjectCtrl)
                {
                    if (kv.Value is global::Studio.OCIChar)
                    {
                        var rec = GetOrCreate(kv.Key);
                        rec.BodyDriver = ActorDriverMode.PoseAlive;
                        if (claimFace) rec.FaceAuthority = FaceAuthorityMode.PoseAlive;
                        rec.LastAction = actionNote ?? "";
                    }
                }
            }
        }

        public static Dictionary<string, object> GetState()
        {
            var actors = new List<object>();
            var studio = global::Studio.Studio.Instance;
            if (studio?.dicObjectCtrl != null)
            {
                foreach (var kv in studio.dicObjectCtrl)
                {
                    if (!(kv.Value is global::Studio.OCIChar c) || !StudioReflect.IsValidObject(kv.Key, kv.Value))
                        continue;
                    Records.TryGetValue(kv.Key, out var rec);
                    actors.Add(new Dictionary<string, object>
                    {
                        { "objectKey", kv.Key },
                        { "name", StudioReflect.GetDisplayName(c, kv.Key) },
                        { "bodyDriver", rec != null ? rec.BodyDriver.ToString() : ActorDriverMode.None.ToString() },
                        { "faceAuthority", rec != null ? rec.FaceAuthority.ToString() : FaceAuthorityMode.None.ToString() },
                        { "lastAction", rec != null ? rec.LastAction : "" },
                        { "fkEnabled", StudioReflect.GetMember<bool>(c.oiCharInfo, "enableFK", false) },
                        { "ikEnabled", StudioReflect.GetMember<bool>(c.oiCharInfo, "enableIK", false) }
                    });
                }
            }

            return new Dictionary<string, object>
            {
                { "ok", true },
                { "ecosystem", (Plugin.Ecosystem ?? StudioReflect.DetectEcosystem()).ToDict() },
                { "actors", actors }
            };
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void TrySuspendPoseAliveForActor(int objectKey, bool pauseLifeIfActive)
        {
            try
            {
                if (PoseAliveStudio.Plugin.Instance == null) return;
                PoseAliveStudio.Plugin.PinSolver?.SetPinsEnabledForActor(objectKey, false);
                PoseAliveStudio.Plugin.MountEngine?.SetHeadAimsEnabledForActor(objectKey, false);
                if (pauseLifeIfActive && PoseAliveStudio.Plugin.Life != null)
                {
                    var settings = PoseAliveStudio.Plugin.Life.GetSettings(objectKey);
                    if (settings != null) settings.Enabled = false;
                }
                if (PoseAliveStudio.Plugin.Motion != null && PoseAliveStudio.Plugin.Motion.IsPlaying)
                {
                    PoseAliveStudio.Plugin.Motion.Pause();
                }
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogDebug("ActorArbitrator.TrySuspendPoseAliveForActor: " + ex.Message);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void TrySuspendAutomaticStudioForActor(int objectKey, bool clearFaceOverrides)
        {
            try
            {
                if (AutomaticStudio.Plugin.Instance == null) return;
                if (AutomaticStudio.Plugin.Player != null && AutomaticStudio.Plugin.Player.IsPlaying)
                {
                    AutomaticStudio.Plugin.Player.Pause();
                }
                if (clearFaceOverrides && AutomaticStudio.Plugin.Expressions != null)
                {
                    var studio = global::Studio.Studio.Instance;
                    if (studio != null && studio.dicObjectCtrl.TryGetValue(objectKey, out var oci) && oci is global::Studio.OCIChar c)
                    {
                        var st = AutomaticStudio.Plugin.Expressions.GetOrCreateState(objectKey, c);
                        AutomaticStudio.Plugin.Expressions.ClearOverrides(st);
                    }
                }
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogDebug("ActorArbitrator.TrySuspendAutomaticStudioForActor: " + ex.Message);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void TryStopAutomaticStudioPlayback()
        {
            try
            {
                if (AutomaticStudio.Plugin.Player != null && AutomaticStudio.Plugin.Player.IsPlaying)
                    AutomaticStudio.Plugin.Player.Pause();
            }
            catch { }
        }
    }
}
