using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using PoseAliveStudio.Core;
using PoseAliveStudio.Data;
using PoseAliveStudio.Engine;
using UnityEngine;

namespace HS2_Studio_MCP
{
    internal static class PoseAliveAdapter
    {
        private static bool EnsureAvailable(out Dictionary<string, object> err)
        {
            err = null;
            if (Plugin.Ecosystem == null || !Plugin.Ecosystem.HasPoseAliveStudio)
            {
                err = new Dictionary<string, object> { { "ok", false }, { "error", "PoseAliveStudio plugin is not loaded." } };
                return false;
            }
            if (!IsPluginReady())
            {
                err = new Dictionary<string, object> { { "ok", false }, { "error", "PoseAliveStudio is not initialized yet." } };
                return false;
            }
            return true;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool IsPluginReady() =>
            PoseAliveStudio.Plugin.Instance != null && PoseAliveStudio.Plugin.Rig != null;

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static SceneActorEntry ResolveActor(int objectKey, out string err)
        {
            err = null;
            var rig = PoseAliveStudio.Plugin.Rig;
            rig.RefreshScene();
            var actor = rig.FindActor(objectKey);
            if (actor == null)
            {
                err = $"Actor #{objectKey} not found in PoseAliveStudio scene.";
                return null;
            }
            return actor;
        }

        // ---- 1. Status ----
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static Dictionary<string, object> GetStatus()
        {
            if (!EnsureAvailable(out var err)) return err;
            var rig = PoseAliveStudio.Plugin.Rig;
            rig.RefreshScene();
            var life = PoseAliveStudio.Plugin.Life;
            var pins = PoseAliveStudio.Plugin.PinSolver;
            var mounts = PoseAliveStudio.Plugin.MountEngine;
            var motion = PoseAliveStudio.Plugin.Motion;
            var baker = PoseAliveStudio.Plugin.Baker;

            var actorList = new List<object>();
            for (int i = 0; i < rig.Actors.Count; i++)
            {
                var a = rig.Actors[i];
                actorList.Add(new Dictionary<string, object>
                {
                    { "objectKey", a.ObjectKey },
                    { "name", a.Name },
                    { "hasActivePins", pins != null && pins.HasActivePinsForActor(a.ObjectKey) },
                    { "isAlive", life != null && life.IsActorAlive(a.ObjectKey) }
                });
            }

            return new Dictionary<string, object>
            {
                { "ok", true },
                { "actorCount", rig.Actors.Count },
                { "propCount", rig.Props.Count },
                { "actors", actorList },
                { "activePinCount", pins != null ? pins.Pins.Count : 0 },
                { "activeMountCount", mounts != null ? mounts.Mounts.Count : 0 },
                { "activeHeadAimCount", mounts != null ? mounts.HeadAims.Count : 0 },
                { "proceduralLifeEnabled", life != null && life.MasterEnabled },
                { "proceduralLifeMood", life != null ? life.ActiveMoodPreset : "" },
                { "proceduralLifeIntensity", life != null ? Math.Round(life.MasterIntensity, 2) : 0.0 },
                { "keyPoseCount", motion != null ? motion.PoseCount : 0 },
                { "motionIsPlaying", motion != null && motion.IsPlaying },
                { "motionDurationSec", motion != null ? Math.Round(motion.TotalDuration, 3) : 0.0 },
                { "timelineAvailable", baker != null && baker.IsTimelineAvailable() },
                { "isBaking", baker != null && baker.IsBaking }
            };
        }

        // ---- 2. Multi-Actor / Prop Alignment Presets ----
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static Dictionary<string, object> AlignActors(Dictionary<string, object> req)
        {
            if (!EnsureAvailable(out var err)) return err;
            int srcKey = StudioReflect.GetInt(req, "sourceActorKey", -1);
            var src = ResolveActor(srcKey, out string sErr);
            if (src == null) return new Dictionary<string, object> { { "ok", false }, { "error", sErr } };

            string presetStr = StudioReflect.GetString(req, "preset", "FaceToFaceTalk").Trim();
            if (!Enum.TryParse<BodyAlignPreset>(presetStr, true, out var preset))
                return new Dictionary<string, object> { { "ok", false }, { "error", $"Unknown BodyAlignPreset '{presetStr}'. Valid: {string.Join(", ", Enum.GetNames(typeof(BodyAlignPreset)))}" } };

            int tgtKey = StudioReflect.GetInt(req, "targetKey", -1);
            var rig = PoseAliveStudio.Plugin.Rig;
            SceneActorEntry tgtActor = preset != BodyAlignPreset.SnapOntoProp ? rig.FindActor(tgtKey) : null;
            ScenePropEntry tgtProp = preset == BodyAlignPreset.SnapOntoProp ? rig.FindProp(tgtKey) : null;

            float distCm = StudioReflect.GetFloat(req, "distanceOffsetCm", 0f);
            bool allowOverlap = StudioReflect.GetBool(req, "allowOverlap", false);
            // v0.4.4 anti-clipping guard: FaceToFaceClose base distance is intimate; enforce >= 22cm extra buffer unless allowOverlap=true
            if (preset == BodyAlignPreset.FaceToFaceClose && !allowOverlap && distCm < 22f)
                distCm = 22f;
            float heightCm = StudioReflect.GetFloat(req, "heightOffsetCm", 0f);
            float sideCm = StudioReflect.GetFloat(req, "sideOffsetCm", 0f);
            float extraYaw = StudioReflect.GetFloat(req, "extraYawDeg", 0f);
            bool createMount = StudioReflect.GetBool(req, "createFollowMount", false);

            Transform srcRootTr = src.Char?.guideObject?.transformTarget;
            float preAlignWorldY = srcRootTr != null ? srcRootTr.position.y : 0f;
            bool preserveGroundedY = srcRootTr != null
                && Mathf.Abs(heightCm) < 0.01f
                && preset != BodyAlignPreset.SnapOntoProp
                && preset != BodyAlignPreset.LapFacingPartner
                && preset != BodyAlignPreset.LapFacingAway;

            ActorArbitrator.ClaimBodyForPoseAlive(srcKey, claimFace: false, $"align:{preset}");
            bool ok = PoseAliveStudio.Plugin.MountEngine.ApplyAlignmentPreset(
                src, tgtActor, tgtProp, preset, distCm, heightCm, sideCm, extraYaw, createMount, out string status);

            // v0.5.1: Preserve source actor's own grounded Y (prevents high-heeled/flat-shoe mismatch from floating or sinking!)
            if (ok && preserveGroundedY && src.Char?.guideObject?.changeAmount != null)
            {
                Vector3 wp = srcRootTr.position;
                if (Mathf.Abs(wp.y - preAlignWorldY) > 0.005f)
                {
                    wp.y = preAlignWorldY;
                    srcRootTr.position = wp;
                    Transform pTr = srcRootTr.parent;
                    src.Char.guideObject.changeAmount.pos = pTr != null ? pTr.InverseTransformPoint(wp) : wp;
                }
            }

            Vector3 finalPos = srcRootTr != null ? srcRootTr.position : Vector3.zero;
            SpatialWorldService.InvalidateCache();
            return new Dictionary<string, object>
            {
                { "ok", ok },
                { "sourceActorKey", srcKey },
                { "targetKey", tgtKey },
                { "preset", preset.ToString() },
                { "createFollowMount", createMount },
                { "preservedGroundedY", preserveGroundedY },
                { "sourceRootPos", new object[] { Math.Round(finalPos.x, 3), Math.Round(finalPos.y, 3), Math.Round(finalPos.z, 3) } },
                { "status", status }
            };
        }

        // ---- 3. Continuous Parent-Child Body Mounts ----
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static Dictionary<string, object> ManageMount(Dictionary<string, object> req)
        {
            if (!EnsureAvailable(out var err)) return err;
            var mounts = PoseAliveStudio.Plugin.MountEngine;
            string action = StudioReflect.GetString(req, "action", "create").Trim().ToLowerInvariant();

            if (action == "clear")
            {
                mounts.ClearAllMounts();
                return new Dictionary<string, object> { { "ok", true }, { "action", "clear" }, { "activeMountCount", mounts.Mounts.Count } };
            }

            int srcKey = StudioReflect.GetInt(req, "sourceActorKey", -1);
            if (action == "remove")
            {
                var ids = mounts.Mounts.Where(m => m.SourceActorKey == srcKey).Select(m => m.MountId).ToList();
                for (int i = 0; i < ids.Count; i++) mounts.RemoveMount(ids[i]);
                return new Dictionary<string, object> { { "ok", true }, { "action", "remove" }, { "removed", ids.Count }, { "activeMountCount", mounts.Mounts.Count } };
            }

            var src = ResolveActor(srcKey, out string sErr);
            if (src == null) return new Dictionary<string, object> { { "ok", false }, { "error", sErr } };

            string tgtTypeStr = StudioReflect.GetString(req, "targetType", "ActorBone").Trim();
            MountTargetType mType = tgtTypeStr.IndexOf("prop", StringComparison.OrdinalIgnoreCase) >= 0
                ? MountTargetType.Prop
                : MountTargetType.ActorBone;
            int tgtKey = StudioReflect.GetInt(req, "targetKey", -1);
            string boneQuery = StudioReflect.GetString(req, "targetBone", "Kosi02");
            bool keepOffset = StudioReflect.GetBool(req, "keepCurrentOffset", true);
            bool followRot = StudioReflect.GetBool(req, "followRotation", true);
            bool keepUpright = StudioReflect.GetBool(req, "keepUpright", true);

            ActorArbitrator.ClaimBodyForPoseAlive(srcKey, claimFace: false, $"mount:{mType}:{tgtKey}");
            bool ok = mounts.CreateOrUpdateMount(src, mType, tgtKey, boneQuery, boneQuery, keepOffset, followRot, keepUpright, out string status);
            return new Dictionary<string, object>
            {
                { "ok", ok },
                { "action", "create" },
                { "activeMountCount", mounts.Mounts.Count },
                { "status", status }
            };
        }

        // ---- 4. Head & Eye Aim-At / Mutual Eye Contact ----
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static Dictionary<string, object> SetHeadAim(Dictionary<string, object> req)
        {
            if (!EnsureAvailable(out var err)) return err;
            var mounts = PoseAliveStudio.Plugin.MountEngine;
            string mode = StudioReflect.GetString(req, "mode", "aim").Trim().ToLowerInvariant();

            if (mode == "clear_all")
            {
                mounts.ClearAllHeadAims();
                return new Dictionary<string, object> { { "ok", true }, { "mode", "clear_all" }, { "activeHeadAimCount", 0 } };
            }

            if (mode == "mutual")
            {
                int keyA = StudioReflect.GetInt(req, "actorKey", -1);
                int keyB = StudioReflect.GetInt(req, "targetKey", -1);
                var a = ResolveActor(keyA, out string eA);
                var b = ResolveActor(keyB, out string eB);
                if (a == null || b == null) return new Dictionary<string, object> { { "ok", false }, { "error", eA ?? eB } };

                ActorArbitrator.ClaimBodyForPoseAlive(keyA, claimFace: false, "mutual_eye_contact");
                ActorArbitrator.ClaimBodyForPoseAlive(keyB, claimFace: false, "mutual_eye_contact");
                bool ok = mounts.SetMutualEyeContact(a, b, out string status);
                return new Dictionary<string, object>
                {
                    { "ok", ok },
                    { "mode", "mutual" },
                    { "actorA", keyA }, { "actorB", keyB },
                    { "activeHeadAimCount", mounts.HeadAims.Count },
                    { "status", status }
                };
            }

            int srcKey = StudioReflect.GetInt(req, "actorKey", -1);
            if (mode == "clear_actor")
            {
                var ids = mounts.HeadAims.Where(h => h.SourceActorKey == srcKey).Select(h => h.AimId).ToList();
                for (int i = 0; i < ids.Count; i++) mounts.RemoveHeadAim(ids[i]);
                return new Dictionary<string, object> { { "ok", true }, { "mode", "clear_actor" }, { "removed", ids.Count } };
            }

            var src = ResolveActor(srcKey, out string sErr);
            if (src == null) return new Dictionary<string, object> { { "ok", false }, { "error", sErr } };

            string targetTypeStr = StudioReflect.GetString(req, "targetType", "Camera").Trim().ToLowerInvariant();
            HeadAimTargetType hType = HeadAimTargetType.Camera;
            if (targetTypeStr == "actor" || targetTypeStr == "actorbone") hType = HeadAimTargetType.ActorBone;
            else if (targetTypeStr == "prop" || targetTypeStr == "item") hType = HeadAimTargetType.Prop;

            int tgtKey = StudioReflect.GetInt(req, "targetKey", -1);
            string bone = StudioReflect.GetString(req, "targetBone", "Head");
            bool syncEyes = StudioReflect.GetBool(req, "syncEyes", true);

            ActorArbitrator.ClaimBodyForPoseAlive(srcKey, claimFace: false, $"head_aim:{hType}");
            bool aimOk = mounts.SetHeadAim(src, hType, tgtKey, bone, bone, syncEyes, out string aimStatus);
            return new Dictionary<string, object>
            {
                { "ok", aimOk },
                { "actorKey", srcKey },
                { "targetType", hType.ToString() },
                { "targetKey", tgtKey },
                { "syncEyes", syncEyes },
                { "activeHeadAimCount", mounts.HeadAims.Count },
                { "status", aimStatus }
            };
        }

        // ---- 5. Foot Floor Pinning & Pin Management ----
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static Dictionary<string, object> PinFeetOrManagePins(Dictionary<string, object> req)
        {
            if (!EnsureAvailable(out var err)) return err;
            var pins = PoseAliveStudio.Plugin.PinSolver;
            string action = StudioReflect.GetString(req, "action", "pin_feet").Trim().ToLowerInvariant();

            if (action == "clear_all")
            {
                pins.ClearAllPins();
                return new Dictionary<string, object> { { "ok", true }, { "action", "clear_all" }, { "activePinCount", 0 } };
            }

            int actorKey = StudioReflect.GetInt(req, "actorKey", -1);
            if (action == "remove_actor")
            {
                int rem = pins.RemoveAllPinsForActor(actorKey);
                return new Dictionary<string, object> { { "ok", true }, { "action", "remove_actor" }, { "removed", rem }, { "activePinCount", pins.Pins.Count } };
            }

            var actor = ResolveActor(actorKey, out string aErr);
            if (actor == null) return new Dictionary<string, object> { { "ok", false }, { "error", aErr } };

            ActorArbitrator.ClaimBodyForPoseAlive(actorKey, claimFace: false, "pin_feet_to_floor");
            int pinned = pins.PinFeetToFloor(actor, out string status);
            return new Dictionary<string, object>
            {
                { "ok", pinned > 0 },
                { "action", "pin_feet" },
                { "actorKey", actorKey },
                { "pinnedEffectors", pinned },
                { "activePinCount", pins.Pins.Count },
                { "status", status }
            };
        }

        // ---- 6. Limb Contact Pinning (Surface Raycast + Finger Auto-Wrap or Direct Bone Pin) ----
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static Dictionary<string, object> PinLimb(Dictionary<string, object> req)
        {
            if (!EnsureAvailable(out var err)) return err;
            int actorKey = StudioReflect.GetInt(req, "actorKey", -1);
            var actor = ResolveActor(actorKey, out string aErr);
            if (actor == null) return new Dictionary<string, object> { { "ok", false }, { "error", aErr } };

            var rig = PoseAliveStudio.Plugin.Rig;
            var pins = PoseAliveStudio.Plugin.PinSolver;
            var picker = PoseAliveStudio.Plugin.SurfacePicker;

            string limbName = StudioReflect.GetString(req, "limb", "Right Hand").Trim();
            LiveIkEffectorHandle ef = rig.GetIkEffectorByFriendly(actor.Char, limbName);
            if (ef == null)
                return new Dictionary<string, object> { { "ok", false }, { "error", $"IK effector '{limbName}' not found (try 'Left Hand', 'Right Hand', 'Left Foot', 'Right Foot', or 'Pelvis')." } };

            string tgtType = StudioReflect.GetString(req, "targetType", "actor_bone").Trim().ToLowerInvariant();
            int tgtKey = StudioReflect.GetInt(req, "targetKey", -1);
            string tgtBone = StudioReflect.GetString(req, "targetBone", "Shoulder_L");
            bool reach = StudioReflect.GetBool(req, "reachToTarget", true);
            bool autoWrap = StudioReflect.GetBool(req, "autoWrapFingers", true);
            bool useSurfaceRaycast = StudioReflect.GetBool(req, "useSurfaceRaycast", true);

            ActorArbitrator.ClaimBodyForPoseAlive(actorKey, claimFace: false, $"pin_limb:{limbName}");

            // If raycast surface contact is requested and target exists, raycast from effector toward target anchor
            if (useSurfaceRaycast && picker != null && tgtKey >= 0 && (tgtType == "actor_bone" || tgtType == "prop"))
            {
                Vector3 targetAnchor = Vector3.zero;
                bool hasAnchor = false;
                if (tgtType == "actor_bone")
                {
                    var tActor = rig.FindActor(tgtKey);
                    var bTr = tActor != null ? rig.FindCharacterBoneTransform(tActor.Char, tgtBone) : null;
                    if (bTr != null) { targetAnchor = bTr.position; hasAnchor = true; }
                }
                else
                {
                    var tProp = rig.FindProp(tgtKey);
                    if (tProp != null && tProp.Item?.guideObject?.transformTarget != null)
                    {
                        targetAnchor = tProp.Item.guideObject.transformTarget.position;
                        hasAnchor = true;
                    }
                }

                if (hasAnchor)
                {
                    Vector3 startPos = ef.TransformTarget != null ? ef.TransformTarget.position : actor.Char.charInfo.transform.position + Vector3.up * 10f;
                    Vector3 dir = targetAnchor - startPos;
                    if (dir.sqrMagnitude > 1e-4f)
                    {
                        picker.RebuildSceneSurfaceCache(tgtKey);
                        var ray = new Ray(startPos, dir.normalized);
                        var hit = picker.RaycastTargetSurface(ray, dir.magnitude + 8.0f, targetObjectKey: tgtKey, ignoreActorKey: tgtKey == actorKey ? -1 : actorKey);
                        if (hit != null && hit.Valid && hit.DrivingBone != null)
                        {
                            bool surfOk = pins.SnapSurfaceContactPin(actor, ef, hit, autoWrap, out string surfStatus);
                            if (surfOk)
                            {
                                return new Dictionary<string, object>
                                {
                                    { "ok", true },
                                    { "method", "surface_contact_raycast" },
                                    { "actorKey", actorKey },
                                    { "limb", ef.FriendlyName },
                                    { "targetKey", tgtKey },
                                    { "autoWrapFingers", autoWrap },
                                    { "activePinCount", pins.Pins.Count },
                                    { "status", surfStatus }
                                };
                            }
                        }
                    }
                }
            }

            // Fallback / direct bone or prop local pin
            ContactPinType pType = tgtType == "prop" ? ContactPinType.PropLocal
                                 : (tgtType == "world_floor" ? ContactPinType.WorldFloor : ContactPinType.ActorBone);
            bool ok = pins.SnapPinFromCurrentPose(actor, ef, pType, tgtKey, tgtBone, tgtBone, reach, out string status);
            return new Dictionary<string, object>
            {
                { "ok", ok },
                { "method", "direct_pin" },
                { "actorKey", actorKey },
                { "limb", ef.FriendlyName },
                { "pinType", pType.ToString() },
                { "targetKey", tgtKey },
                { "activePinCount", pins.Pins.Count },
                { "status", status }
            };
        }

        // ---- 7. Hand Grip Presets (30-Bone Finger Sculptor) ----
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static Dictionary<string, object> SetHandGrip(Dictionary<string, object> req)
        {
            if (!EnsureAvailable(out var err)) return err;
            int actorKey = StudioReflect.GetInt(req, "actorKey", -1);
            var actor = ResolveActor(actorKey, out string aErr);
            if (actor == null) return new Dictionary<string, object> { { "ok", false }, { "error", aErr } };

            string sideStr = StudioReflect.GetString(req, "side", "Both").Trim();
            string gripStr = StudioReflect.GetString(req, "grip", "Relaxed").Trim();
            if (!Enum.TryParse<HandSide>(sideStr, true, out var side)) side = HandSide.Both;
            if (!Enum.TryParse<HandGripPreset>(gripStr, true, out var grip))
                return new Dictionary<string, object> { { "ok", false }, { "error", $"Unknown HandGripPreset '{gripStr}'. Valid: {string.Join(", ", Enum.GetNames(typeof(HandGripPreset)))}" } };

            ActorArbitrator.ClaimBodyForPoseAlive(actorKey, claimFace: false, $"hand_grip:{grip}");
            PoseAliveStudio.Plugin.Sculptor.ApplyHandGrip(actor, side, grip, out string status);
            return new Dictionary<string, object>
            {
                { "ok", true },
                { "actorKey", actorKey },
                { "side", side.ToString() },
                { "grip", grip.ToString() },
                { "status", status }
            };
        }

        // ---- 8. PoseAlive Face Expression Preset ----
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static Dictionary<string, object> SetFacePreset(Dictionary<string, object> req)
        {
            if (!EnsureAvailable(out var err)) return err;
            int actorKey = StudioReflect.GetInt(req, "actorKey", -1);
            var actor = ResolveActor(actorKey, out string aErr);
            if (actor == null) return new Dictionary<string, object> { { "ok", false }, { "error", aErr } };

            string presetStr = StudioReflect.GetString(req, "preset", "SoftSmile").Trim();
            if (!Enum.TryParse<FaceExpressionPreset>(presetStr, true, out var preset))
                return new Dictionary<string, object> { { "ok", false }, { "error", $"Unknown FaceExpressionPreset '{presetStr}'. Valid: {string.Join(", ", Enum.GetNames(typeof(FaceExpressionPreset)))}" } };

            ActorArbitrator.ClaimBodyForPoseAlive(actorKey, claimFace: true, $"face_preset:{preset}");
            PoseAliveStudio.Plugin.Sculptor.ApplyFacePreset(actor, preset, out string status);
            return new Dictionary<string, object>
            {
                { "ok", true },
                { "actorKey", actorKey },
                { "preset", preset.ToString() },
                { "status", status }
            };
        }

        // ---- 9. Procedural Life & Static Scene Reviver ----
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static Dictionary<string, object> SetProceduralLife(Dictionary<string, object> req)
        {
            if (!EnsureAvailable(out var err)) return err;
            var rig = PoseAliveStudio.Plugin.Rig;
            var life = PoseAliveStudio.Plugin.Life;
            var reviver = PoseAliveStudio.Plugin.Reviver;
            rig.RefreshScene();

            string mood = StudioReflect.GetString(req, "mood", "Calm").Trim();
            float intensity = Mathf.Clamp(StudioReflect.GetFloat(req, "intensity", 0.75f), 0.05f, 2.0f);
            bool reviveStatic = StudioReflect.GetBool(req, "reviveStaticScene", false);
            bool enabled = StudioReflect.GetBool(req, "enabled", true);

            if (reviveStatic && reviver != null)
            {
                ActorArbitrator.ClaimAllForPoseAlive(claimFace: false, $"revive_scene:{mood}");
                bool rOk = reviver.ReviveScene(mood, intensity, out string rStatus);
                return new Dictionary<string, object>
                {
                    { "ok", rOk },
                    { "mode", "revive_static_scene" },
                    { "mood", mood },
                    { "intensity", Math.Round(intensity, 2) },
                    { "enabled", life.MasterEnabled },
                    { "status", rStatus }
                };
            }

            life.MasterIntensity = intensity;
            if (!string.IsNullOrEmpty(mood))
                life.ApplyMoodPresetToAll(mood, out _);

            if (enabled) ActorArbitrator.ClaimAllForPoseAlive(claimFace: false, $"procedural_life:{mood}");
            life.SetMasterEnabled(enabled, out string status);

            return new Dictionary<string, object>
            {
                { "ok", true },
                { "mode", "procedural_life" },
                { "enabled", life.MasterEnabled },
                { "mood", life.ActiveMoodPreset },
                { "intensity", Math.Round(life.MasterIntensity, 2) },
                { "status", status }
            };
        }

        // ---- 10. KeyPose Motion Synthesizer & Timeline Baker ----
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static Dictionary<string, object> ControlKeyPoses(Dictionary<string, object> req)
        {
            if (!EnsureAvailable(out var err)) return err;
            var rig = PoseAliveStudio.Plugin.Rig;
            var motion = PoseAliveStudio.Plugin.Motion;
            var baker = PoseAliveStudio.Plugin.Baker;
            rig.RefreshScene();

            string cmd = StudioReflect.GetString(req, "command", "status").Trim().ToLowerInvariant();
            string statusMsg = "";
            bool ok = true;

            switch (cmd)
            {
                case "capture":
                    string poseName = StudioReflect.GetString(req, "name", "");
                    ok = motion.CaptureNewKeyPose(poseName, out statusMsg);
                    if (ok && motion.ActiveClip != null && motion.ActiveClip.KeyPoses.Count > 0)
                    {
                        var kp = motion.ActiveClip.KeyPoses[motion.ActiveClip.KeyPoses.Count - 1];
                        if (req.ContainsKey("holdSec")) kp.HoldSeconds = Mathf.Max(0f, StudioReflect.GetFloat(req, "holdSec", kp.HoldSeconds));
                        if (req.ContainsKey("transitionSec")) kp.TransitionSeconds = Mathf.Max(0.1f, StudioReflect.GetFloat(req, "transitionSec", kp.TransitionSeconds));
                    }
                    break;
                case "preview":
                    ok = motion.PreviewKeyPose(StudioReflect.GetInt(req, "index", 0), out statusMsg);
                    break;
                case "play":
                    ActorArbitrator.ClaimAllForPoseAlive(claimFace: false, "motion_play");
                    ok = motion.Play(out statusMsg);
                    break;
                case "pause":
                    motion.Pause();
                    statusMsg = "Paused PoseAlive motion.";
                    break;
                case "stop":
                    motion.Stop(restorePrePlay: StudioReflect.GetBool(req, "restorePrePlay", false));
                    statusMsg = "Stopped PoseAlive motion.";
                    break;
                case "scrub":
                    float t = StudioReflect.GetFloat(req, "timeSec", 0f);
                    motion.ScrubToTime(t);
                    statusMsg = $"Scrubbed PoseAlive motion to {t:F2}s.";
                    break;
                case "clear":
                    motion.ClearAllKeyPoses();
                    statusMsg = "Cleared all PoseAlive key poses.";
                    break;
                case "bake_timeline":
                    if (req.ContainsKey("durationSec"))
                        baker.BakeDuration = Mathf.Clamp(StudioReflect.GetFloat(req, "durationSec", baker.ComputeRecommendedDuration()), 0.5f, 300f);
                    else
                        baker.BakeDuration = baker.ComputeRecommendedDuration();
                    if (req.ContainsKey("fps"))
                        baker.SampleRateFps = Math.Max(4, Math.Min(60, StudioReflect.GetInt(req, "fps", 10)));
                    ok = baker.StartBake(null, out statusMsg);
                    break;
                case "clear_timeline":
                    ok = baker != null && baker.ClearActorTracks(out statusMsg);
                    break;
                case "resume_solvers":
                    baker.ResumeLiveSolvers(out statusMsg);
                    break;
                default:
                    statusMsg = $"KeyPoses={motion.PoseCount}, Playing={motion.IsPlaying}, Duration={motion.TotalDuration:F2}s";
                    break;
            }

            return new Dictionary<string, object>
            {
                { "ok", ok },
                { "command", cmd },
                { "status", statusMsg },
                { "poseCount", motion.PoseCount },
                { "isPlaying", motion.IsPlaying },
                { "totalDurationSec", Math.Round(motion.TotalDuration, 3) },
                { "isBaking", baker != null && baker.IsBaking },
                { "lastBakeSummary", baker != null ? baker.LastBakeSummary : "" }
            };
        }

        // ---- 11. Direct FK Body Sculpting & Natural Posture Presets (v0.4.4) ----
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static Dictionary<string, object> SculptPose(Dictionary<string, object> req)
        {
            if (!EnsureAvailable(out var err)) return err;
            int actorKey = StudioReflect.GetInt(req, "actorKey", -1);
            var actor = ResolveActor(actorKey, out string aErr);
            if (actor == null) return new Dictionary<string, object> { { "ok", false }, { "error", aErr } };

            var rig = PoseAliveStudio.Plugin.Rig;
            bool fkOn = StudioReflect.GetMember<bool>(actor.Char.oiCharInfo, "enableFK", false);
            if (!fkOn)
                rig.EnablePureFk(actor, out _, preserveLivePose: true);

            var cachedRig = rig.GetCachedRig(actor.ObjectKey, actor.Char);
            if (cachedRig == null || cachedRig.FkByNorm == null || cachedRig.FkByNorm.Count == 0)
                return new Dictionary<string, object> { { "ok", false }, { "error", "Could not access FK bone rig for actor." } };

            string preset = StudioReflect.GetString(req, "preset", "").Trim();
            bool relative = StudioReflect.GetBool(req, "relative", true);

            var edits = new Dictionary<string, Vector3>(StringComparer.OrdinalIgnoreCase);

            // v0.5.1: Optional reset_anchor preset restores the character cleanly to their PoseSculptor working anchor
            if (string.Equals(preset, "reset_anchor", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(preset, "resetanchor", StringComparison.OrdinalIgnoreCase))
            {
                PoseAliveStudio.Plugin.Sculptor.ResetMacrosToAnchor(actor, out string resetStatus);
                SpatialWorldService.InvalidateCache();
                return new Dictionary<string, object>
                {
                    { "ok", true },
                    { "actorKey", actorKey },
                    { "preset", "reset_anchor" },
                    { "status", resetStatus }
                };
            }

            // Built-in natural organic posture presets (v0.5.1: strictly HS2 local axes — ArmUp00 X=twist kept 0 to prevent elbow/sleeve twist!)
            switch (preset.ToLowerInvariant())
            {
                case "relaxedstand":
                case "relaxed_stand":
                    edits["Kosi01"] = new Vector3(0f, -3f, 2f);
                    edits["Spine01"] = new Vector3(1.5f, 2.5f, -1.5f);
                    edits["Spine02"] = new Vector3(1.5f, 1.5f, -1f);
                    edits["Shoulder_L"] = new Vector3(0f, 0f, -3f);
                    edits["Shoulder_R"] = new Vector3(0f, 0f, 3f);
                    edits["ArmUp00_L"] = new Vector3(0f, 4f, 8f);
                    edits["ArmUp00_R"] = new Vector3(0f, -4f, -8f);
                    edits["ArmLow01_L"] = new Vector3(0f, 12f, 0f);
                    edits["ArmLow01_R"] = new Vector3(0f, -12f, 0f);
                    edits["Neck"] = new Vector3(1.5f, 2f, 1.5f);
                    edits["Head"] = new Vector3(1.5f, 3f, 2f);
                    break;

                case "contrappostoleft":
                case "contrapposto_left":
                    edits["Kosi01"] = new Vector3(2f, -8f, 5f);
                    edits["Spine01"] = new Vector3(-2f, 5f, -4f);
                    edits["Spine02"] = new Vector3(2f, 4f, -3f);
                    edits["Spine03"] = new Vector3(1f, 2f, -2f);
                    edits["Shoulder_L"] = new Vector3(0f, 0f, -5f);
                    edits["Shoulder_R"] = new Vector3(0f, 0f, 3f);
                    edits["ArmUp00_L"] = new Vector3(0f, 8f, 10f);
                    edits["ArmUp00_R"] = new Vector3(0f, -6f, -8f);
                    edits["ArmLow01_L"] = new Vector3(0f, 18f, 0f);
                    edits["ArmLow01_R"] = new Vector3(0f, -14f, 0f);
                    edits["LegUp00_L"] = new Vector3(-5f, -4f, -4f);
                    edits["LegLow01_L"] = new Vector3(10f, 0f, 0f);
                    edits["Head"] = new Vector3(3f, -6f, 4f);
                    break;

                case "contrappostoright":
                case "contrapposto_right":
                    edits["Kosi01"] = new Vector3(2f, 8f, -5f);
                    edits["Spine01"] = new Vector3(-2f, -5f, 4f);
                    edits["Spine02"] = new Vector3(2f, -4f, 3f);
                    edits["Spine03"] = new Vector3(1f, -2f, 2f);
                    edits["Shoulder_L"] = new Vector3(0f, 0f, -3f);
                    edits["Shoulder_R"] = new Vector3(0f, 0f, 5f);
                    edits["ArmUp00_L"] = new Vector3(0f, 6f, 8f);
                    edits["ArmUp00_R"] = new Vector3(0f, -8f, -10f);
                    edits["ArmLow01_L"] = new Vector3(0f, 14f, 0f);
                    edits["ArmLow01_R"] = new Vector3(0f, -18f, 0f);
                    edits["LegUp00_R"] = new Vector3(-5f, 4f, 4f);
                    edits["LegLow01_R"] = new Vector3(10f, 0f, 0f);
                    edits["Head"] = new Vector3(3f, 6f, -4f);
                    break;

                case "gentleleanforward":
                case "gentle_lean_forward":
                    edits["Spine01"] = new Vector3(5f, 0f, 0f);
                    edits["Spine02"] = new Vector3(5f, 0f, 0f);
                    edits["Spine03"] = new Vector3(3f, 0f, 0f);
                    edits["Neck"] = new Vector3(-6f, 0f, 0f);
                    edits["Head"] = new Vector3(-4f, 0f, 3f);
                    break;

                case "shyposture":
                case "shy_posture":
                    edits["Spine01"] = new Vector3(4f, -4f, 2f);
                    edits["Spine02"] = new Vector3(4f, -3f, 2f);
                    edits["Shoulder_L"] = new Vector3(0f, 6f, -4f);
                    edits["Shoulder_R"] = new Vector3(0f, -6f, 4f);
                    edits["ArmUp00_L"] = new Vector3(0f, 22f, 12f);
                    edits["ArmUp00_R"] = new Vector3(0f, -22f, -12f);
                    edits["ArmLow01_L"] = new Vector3(0f, 38f, 0f);
                    edits["ArmLow01_R"] = new Vector3(0f, -38f, 0f);
                    edits["Neck"] = new Vector3(6f, -5f, 3f);
                    edits["Head"] = new Vector3(8f, -8f, 5f);
                    break;

                case "warmopenwelcome":
                case "warm_open_welcome":
                    edits["Spine01"] = new Vector3(-2f, 3f, -2f);
                    edits["Spine02"] = new Vector3(-2f, 2f, -1f);
                    edits["Shoulder_L"] = new Vector3(0f, -4f, -4f);
                    edits["Shoulder_R"] = new Vector3(0f, 4f, 4f);
                    edits["ArmUp00_L"] = new Vector3(0f, 12f, -16f);
                    edits["ArmUp00_R"] = new Vector3(0f, -12f, 16f);
                    edits["ArmLow01_L"] = new Vector3(0f, 28f, 0f);
                    edits["ArmLow01_R"] = new Vector3(0f, -28f, 0f);
                    edits["Head"] = new Vector3(-2f, 2f, -4f);
                    break;
            }

            if (req.TryGetValue("bones", out var rawBones) && rawBones is Dictionary<string, object> boneDict)
            {
                foreach (var kv in boneDict)
                {
                    if (kv.Value is System.Collections.IList lst && lst.Count >= 3)
                    {
                        try
                        {
                            edits[kv.Key] = new Vector3(
                                Convert.ToSingle(lst[0], System.Globalization.CultureInfo.InvariantCulture),
                                Convert.ToSingle(lst[1], System.Globalization.CultureInfo.InvariantCulture),
                                Convert.ToSingle(lst[2], System.Globalization.CultureInfo.InvariantCulture));
                        }
                        catch { }
                    }
                }
            }

            bool isHybrid = actor.IkEnabled && !actor.BodyFkEnabled;
            PinnedLimbMask pinnedMask = isHybrid ? rig.GetActorPinnedMask(actor.ObjectKey) : PinnedLimbMask.None;

            var applied = new List<object>();
            var missed = new List<object>();
            var editedQuats = new Dictionary<string, Quaternion>(StringComparer.OrdinalIgnoreCase);

            foreach (var kv in edits)
            {
                if (cachedRig.FkByNorm.TryGetValue(kv.Key, out var boneHandle) && boneHandle?.GuideObject?.changeAmount != null)
                {
                    Quaternion nextQ;
                    if (relative)
                    {
                        // D-09 Fix: in Hybrid IK, read live Transform.localRotation for body bones (changeAmount may be stale while BodyFK is off)
                        bool readLiveTransform = isHybrid && boneHandle.Transform != null &&
                            (RigController.IsHybridPostIkBodyBone(boneHandle.NormalizedName) || RigController.IsPelvisRootBone(boneHandle.NormalizedName));
                        Quaternion curQ = readLiveTransform
                            ? boneHandle.Transform.localRotation
                            : Quaternion.Euler(boneHandle.GuideObject.changeAmount.rot);
                        nextQ = curQ * Quaternion.Euler(kv.Value);
                    }
                    else
                    {
                        nextQ = Quaternion.Euler(kv.Value);
                    }
                    boneHandle.GuideObject.changeAmount.rot = nextQ.eulerAngles;
                    if (boneHandle.Transform != null)
                        boneHandle.Transform.localRotation = nextQ;
                    editedQuats[boneHandle.NormalizedName] = nextQ;
                    applied.Add(kv.Key);
                }
                else
                {
                    missed.Add(kv.Key);
                }
            }

            // D-09 Fix: when actor is in Hybrid FK+IK (e.g. feet pinned), register spine/pelvis/unpinned-limb
            // rotations via SetHybridBoneOverrides so FinalIK does NOT overwrite sculpted torso leans!
            if (isHybrid && applied.Count > 0)
            {
                bool spineMustBePreIk = rig.IsRigidShoulderDriveEnabled(actor.ObjectKey) ||
                    (pinnedMask & (PinnedLimbMask.LeftArm | PinnedLimbMask.RightArm | PinnedLimbMask.UpperBody)) != 0;
                var preIkMap = new Dictionary<string, Quaternion>(StringComparer.OrdinalIgnoreCase);
                var postIkMap = new Dictionary<string, Quaternion>(StringComparer.OrdinalIgnoreCase);

                for (int i = 0; i < cachedRig.FkBones.Count; i++)
                {
                    var b = cachedRig.FkBones[i];
                    if (RigController.IsBoneInPinnedLimb(b.NormalizedName, pinnedMask))
                        continue;

                    Quaternion q;
                    if (editedQuats.TryGetValue(b.NormalizedName, out Quaternion eq))
                        q = eq;
                    else if (b.Transform != null)
                        q = b.Transform.localRotation;
                    else if (b.GuideObject?.changeAmount != null)
                        q = Quaternion.Euler(b.GuideObject.changeAmount.rot);
                    else
                        continue;

                    if (RigController.IsPelvisRootBone(b.NormalizedName))
                        preIkMap[b.NormalizedName] = q;
                    else if (RigController.IsHybridPostIkBodyBone(b.NormalizedName))
                    {
                        if (spineMustBePreIk && b.NormalizedName.StartsWith("Spine", StringComparison.OrdinalIgnoreCase))
                            preIkMap[b.NormalizedName] = q;
                        else
                            postIkMap[b.NormalizedName] = q;
                    }
                }

                rig.SetHybridBoneOverrides(actor, preIkMap, postIkMap);
            }

            // Keep Procedural Life idle anchor synced when sculpting while Life is ON
            if (PoseAliveStudio.Plugin.Life != null && PoseAliveStudio.Plugin.Life.MasterEnabled &&
                !(PoseAliveStudio.Plugin.Motion != null && PoseAliveStudio.Plugin.Motion.IsPlaying))
            {
                PoseAliveStudio.Plugin.Life.RefreshAnchorForActor(actor);
            }

            ActorArbitrator.ClaimBodyForPoseAlive(actorKey, claimFace: false, $"sculpt_pose:{(string.IsNullOrEmpty(preset) ? "custom" : preset)}");
            SpatialWorldService.InvalidateCache();

            return new Dictionary<string, object>
            {
                { "ok", applied.Count > 0 },
                { "actorKey", actorKey },
                { "preset", preset },
                { "relative", relative },
                { "appliedCount", applied.Count },
                { "appliedBones", applied },
                { "missedBones", missed },
                { "axisGuide", "ArmUp00_L:[X=twist,Y=+fwd,Z=-raise] ArmUp00_R:[X=twist,Y=-fwd,Z=+raise] ArmLow01_L/R:[X=+/-roll,Y=+/-bend,Z=0] Spine/Neck/Head:[X=pitch,Y=yaw,Z=roll]" }
            };
        }


        // ---- 12. Natural Relaxed Base Pose Initializer (v0.4.5 — Kills T-Pose Forever!) ----
        public static System.Collections.IEnumerator InitNaturalPoseCoroutine(
            Dictionary<string, object> req,
            Action<Dictionary<string, object>> onDone)
        {
            if (!EnsureAvailable(out var err))
            {
                onDone?.Invoke(err);
                yield break;
            }

            int actorKey = StudioReflect.GetInt(req, "actorKey", -1);
            var actor = ResolveActor(actorKey, out string aErr);
            if (actor == null)
            {
                onDone?.Invoke(new Dictionary<string, object> { { "ok", false }, { "error", aErr } });
                yield break;
            }

            string requestedAnim = StudioReflect.GetString(req, "baseAnimation", "b:69:661:6611").Trim();
            int settleFrames = Math.Max(2, Math.Min(15, StudioReflect.GetInt(req, "settleFrames", 5)));
            bool convertToFk = StudioReflect.GetBool(req, "convertToFk", true);
            string sculptPreset = StudioReflect.GetString(req, "sculptPreset", "").Trim();

            // Step 1: Load a clean standing idle mocap clip via AutomaticStudio so arms drop naturally to the sides!
            bool loadedBase = false;
            string usedAnimName = "";
            string usedStableKey = "";

            if (Plugin.Ecosystem != null && Plugin.Ecosystem.HasAutomaticStudio)
            {
                loadedBase = TryLoadBaseIdleClip(actorKey, requestedAnim, out usedAnimName, out usedStableKey);
            }

            // Step 2: Let Unity's Animator evaluate the standing pose across several frames
            for (int f = 0; f < settleFrames; f++)
                yield return null;

            // Step 3: Freeze that natural live pose into a clean Pure FK rig inside PoseAliveStudio!
            bool fkOk = true;
            string fkStatus = "Kept live animation pose.";
            if (convertToFk)
            {
                fkOk = ConvertLivePoseToPureFk(actorKey, out fkStatus);
                yield return null;
            }

            // Step 4: Optional gentle sculpt overlay on top of the natural relaxed base
            Dictionary<string, object> sculptRes = null;
            if (!string.IsNullOrEmpty(sculptPreset))
            {
                sculptRes = SculptPose(new Dictionary<string, object>
                {
                    { "actorKey", actorKey },
                    { "preset", sculptPreset },
                    { "relative", true }
                });
            }

            SpatialWorldService.InvalidateCache();
            onDone?.Invoke(new Dictionary<string, object>
            {
                { "ok", loadedBase && fkOk },
                { "actorKey", actorKey },
                { "baseAnimationLoaded", loadedBase },
                { "usedAnimation", usedAnimName },
                { "usedStableKey", usedStableKey },
                { "convertedToPureFk", convertToFk && fkOk },
                { "fkStatus", fkStatus },
                { "sculptApplied", sculptRes != null }
            });
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool TryLoadBaseIdleClip(int actorKey, string preferredKey, out string animName, out string stableKey)
        {
            animName = "";
            stableKey = "";
            try
            {
                var studio = global::Studio.Studio.Instance;
                if (studio == null || !studio.dicObjectCtrl.TryGetValue(actorKey, out var oci) || !(oci is global::Studio.OCIChar chara))
                    return false;

                var scanner = AutomaticStudio.Plugin.Scanner;
                if (scanner.Animations.Count == 0) scanner.ScanAnimations();

                AutomaticStudio.Scanners.AnimationEntry entry = null;
                if (!string.IsNullOrEmpty(preferredKey))
                {
                    entry = scanner.Animations.FirstOrDefault(a => string.Equals(a.StableKey, preferredKey, StringComparison.OrdinalIgnoreCase))
                         ?? scanner.Animations.FirstOrDefault(a => a.Name != null && a.Name.IndexOf(preferredKey, StringComparison.OrdinalIgnoreCase) >= 0);
                }

                // Reliable fallbacks: Neutral / Idle 1 standing clips
                string[] fallbackKeys = { "b:69:661:6616", "b:69:661:6611" };
                for (int i = 0; i < fallbackKeys.Length && entry == null; i++)
                    entry = scanner.Animations.FirstOrDefault(a => string.Equals(a.StableKey, fallbackKeys[i], StringComparison.OrdinalIgnoreCase));

                if (entry == null)
                    entry = scanner.Animations.FirstOrDefault(a => a.Name != null &&
                        (a.Name.IndexOf("Neutral", StringComparison.OrdinalIgnoreCase) >= 0 ||
                         a.Name.IndexOf("Idle", StringComparison.OrdinalIgnoreCase) >= 0));

                if (entry == null) return false;

                // Ensure Animator is unfrozen before settling the base standing idle clip
                SetCharacterAnimatorSpeed(chara, 1.0f);
                ActorArbitrator.ClaimBodyForAutomaticStudio(actorKey, isAnimClip: true, $"init_natural_pose:{entry.Name}");
                bool ok = AutomaticStudio.Plugin.Animations.PlayAnimation(chara, entry, 1.0f, true, out _, out _);
                if (ok)
                {
                    animName = entry.Name;
                    stableKey = entry.StableKey;
                }
                return ok;
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning("TryLoadBaseIdleClip failed: " + ex.Message);
                return false;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool ConvertLivePoseToPureFk(int actorKey, out string status)
        {
            status = "";
            var actor = ResolveActor(actorKey, out string err);
            if (actor == null) { status = err; return false; }

            ActorArbitrator.ClaimBodyForPoseAlive(actorKey, claimFace: false, "init_natural_pose_fk");
            PoseAliveStudio.Plugin.Rig.EnablePureFk(actor, out status, preserveLivePose: true);
            // D-02 Fix: freeze underlying Neutral idle Animator speed to 0 so background idle root-sway
            // never drifts character coordinates after Pure FK conversion!
            SetCharacterAnimatorSpeed(actor.Char, 0f);
            PoseAliveStudio.Plugin.Sculptor?.CaptureOrRefreshAnchor(actor, out _);
            return true;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SetCharacterAnimatorSpeed(global::Studio.OCIChar chara, float speed)
        {
            if (chara == null) return;
            try
            {
                PoseAliveStudio.Core.StudioReflect.SetMember(chara, "animeSpeed", speed);
                if (chara.oiCharInfo != null)
                    PoseAliveStudio.Core.StudioReflect.SetMember(chara.oiCharInfo, "animeSpeed", speed);
                if (chara.charInfo != null)
                {
                    var animBody = PoseAliveStudio.Core.StudioReflect.GetMember<Animator>(chara.charInfo, "animBody", null);
                    if (animBody != null) animBody.speed = speed;
                }
            }
            catch { }
        }


        // ---- 13. PoseBridge v3 Native Integration (v0.5.0: Biomechanical Motion JSON -> KeyPoses -> Timeline!) ----

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static Dictionary<string, object> ListPoseBridgeFiles()
        {
            if (!EnsureAvailable(out var err)) return err;
            var bridge = PoseAliveStudio.Plugin.Bridge;
            if (bridge == null)
                return new Dictionary<string, object> { { "ok", false }, { "error", "PoseAliveStudio PoseBridge importer is not initialized." } };

            int scanned = bridge.RefreshFileList();
            string dir = PoseBridgeStorage.BridgeDir;
            var files = new List<object>();

            try
            {
                if (!string.IsNullOrEmpty(dir) && System.IO.Directory.Exists(dir))
                {
                    var paths = System.IO.Directory.GetFiles(dir, "*.json", System.IO.SearchOption.AllDirectories)
                        .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                        .Take(100)
                        .ToList();
                    for (int i = 0; i < paths.Count; i++)
                    {
                        string fp = paths[i];
                        files.Add(new Dictionary<string, object>
                        {
                            { "fileName", System.IO.Path.GetFileName(fp) },
                            { "fullPath", fp }
                        });
                    }
                }
            }
            catch { }

            var activeClip = bridge.ActiveClip;
            return new Dictionary<string, object>
            {
                { "ok", true },
                { "bridgeDir", dir },
                { "scannedCount", scanned },
                { "files", files },
                { "hasActivePreview", bridge.HasActivePreview },
                { "isPreviewPlaying", bridge.IsPreviewPlaying },
                { "isMultiActorActive", bridge.IsMultiActorActive },
                { "activeActorKey", bridge.ActiveActorKey },
                { "activeClipName", activeClip != null ? activeClip.Name : "" },
                { "activeFilePath", bridge.ActiveFilePath ?? "" }
            };
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static Dictionary<string, object> ImportPoseBridge(Dictionary<string, object> req)
        {
            if (!EnsureAvailable(out var err)) return err;
            var bridge = PoseAliveStudio.Plugin.Bridge;
            var motion = PoseAliveStudio.Plugin.Motion;
            var baker = PoseAliveStudio.Plugin.Baker;
            if (bridge == null)
                return new Dictionary<string, object> { { "ok", false }, { "error", "PoseAliveStudio PoseBridge importer is not initialized." } };

            int actorKey = StudioReflect.GetInt(req, "actorKey", -1);
            var leadActor = ResolveActor(actorKey, out string aErr);
            if (leadActor == null)
                return new Dictionary<string, object> { { "ok", false }, { "error", aErr } };

            string filePath = StudioReflect.GetString(req, "filePath", "").Trim();
            string rawJson = StudioReflect.GetString(req, "posebridgeJson", "").Trim();
            string saveName = StudioReflect.GetString(req, "saveName", "").Trim();
            string importMode = StudioReflect.GetString(req, "importMode", "keyposes").Trim().ToLowerInvariant();
            bool replaceExisting = StudioReflect.GetBool(req, "replaceExistingPoses", true);
            int frameIndex = Math.Max(0, StudioReflect.GetInt(req, "frameIndex", 0));

            // Configure PoseBridge v3 solver flags cleanly
            bridge.TemporalSmooth = StudioReflect.GetBool(req, "temporalSmooth", true);
            bridge.ApplyJsonAnchors = StudioReflect.GetBool(req, "applyJsonAnchors", true);
            bridge.EnableCrossActorInteractions = StudioReflect.GetBool(req, "enableCrossActorInteractions", true);
            bridge.AutoAlignContactPalms = StudioReflect.GetBool(req, "autoAlignContactPalms", true);
            bridge.AutoBendFloorToes = StudioReflect.GetBool(req, "autoBendFloorToes", true);
            bridge.MirrorPose = StudioReflect.GetBool(req, "mirrorPose", false);
            bridge.MaxImportKeyPoses = Math.Max(2, Math.Min(240, StudioReflect.GetInt(req, "maxImportKeyPoses", 60)));

            PoseBridgeClip clip = null;
            string sourceId = "";
            string savedPath = "";

            if (!string.IsNullOrEmpty(rawJson))
            {
                string fallbackName = string.IsNullOrEmpty(saveName) ? "MCP_PoseBridge_Clip" : saveName;
                clip = PoseBridgeStorage.FromJson(rawJson, fallbackName);
                if (clip == null)
                    return new Dictionary<string, object> { { "ok", false }, { "error", "Failed to parse posebridgeJson into a valid PoseBridge v3 clip." } };

                if (!string.IsNullOrEmpty(saveName))
                {
                    PoseBridgeStorage.SaveClipToFile(clip, saveName, out savedPath, out _);
                }
                sourceId = string.IsNullOrEmpty(savedPath) ? ("mcp://" + clip.Name) : savedPath;
            }
            else if (!string.IsNullOrEmpty(filePath))
            {
                if (!System.IO.File.Exists(filePath))
                {
                    string candidate = System.IO.Path.Combine(PoseBridgeStorage.BridgeDir, filePath);
                    if (System.IO.File.Exists(candidate)) filePath = candidate;
                }
                clip = PoseBridgeStorage.LoadFile(filePath, out string loadErr);
                if (clip == null)
                    return new Dictionary<string, object> { { "ok", false }, { "error", string.IsNullOrEmpty(loadErr) ? $"Could not load PoseBridge file '{filePath}'." : loadErr } };
                sourceId = filePath;
            }
            else
            {
                return new Dictionary<string, object> { { "ok", false }, { "error", "Provide either 'filePath' or 'posebridgeJson'." } };
            }

            // Read frameCount & fps cleanly
            var framesList = StudioReflect.GetMemberRaw(clip, "Frames") as System.Collections.IList;
            int frameCount = framesList != null ? framesList.Count : 0;
            float clipFps = StudioReflect.GetMember<float>(clip, "Fps", 15f);
            if (frameCount <= 0)
                return new Dictionary<string, object> { { "ok", false }, { "error", "PoseBridge clip contains 0 frames." } };

            // Claim actor(s) for PoseAlive so AutomaticStudio never fights PoseBridge bones!
            if (clip.IsMultiActorScene)
                ActorArbitrator.ClaimAllForPoseAlive(claimFace: false, $"posebridge:{clip.Name}");
            else
                ActorArbitrator.ClaimBodyForPoseAlive(actorKey, claimFace: false, $"posebridge:{clip.Name}");

            bool loadedOk = bridge.LoadAndPreviewClip(leadActor, clip, sourceId, out string loadStatus);
            if (!loadedOk)
                return new Dictionary<string, object> { { "ok", false }, { "error", loadStatus } };

            // Multi-actor role assignment (explicit roleMap overrides auto-assignment)
            var assignedRoles = new Dictionary<string, object>();
            if (clip.IsMultiActorScene)
            {
                if (req.TryGetValue("roleMap", out var rmRaw) && rmRaw is Dictionary<string, object> rmDict && rmDict.Count > 0)
                {
                    foreach (var kv in rmDict)
                    {
                        try
                        {
                            int mappedKey = Convert.ToInt32(kv.Value);
                            if (bridge.AssignRoleActor(kv.Key, mappedKey, out string rStat))
                                assignedRoles[kv.Key] = mappedKey;
                        }
                        catch { }
                    }
                    bridge.ApplyPreviewFrame(leadActor, Math.Min(frameIndex, frameCount - 1), out _);
                }
                else
                {
                    bridge.AutoAssignRolesFromScene(leadActor, out _);
                    bridge.ApplyPreviewFrame(leadActor, Math.Min(frameIndex, frameCount - 1), out _);
                }
            }
            else if (frameIndex > 0)
            {
                bridge.ApplyPreviewFrame(leadActor, Math.Min(frameIndex, frameCount - 1), out _);
            }

            string modeStatus = loadStatus;
            bool modeOk = true;
            bool timelineBakeStarted = false;
            string timelineBakeStatus = "";

            if (importMode == "bake_pose" || (importMode == "keyposes" && frameCount == 1))
            {
                modeOk = bridge.BakePreview(leadActor, out modeStatus);
            }
            else if (importMode == "keyposes")
            {
                modeOk = bridge.ImportVideoAsKeyPoses(leadActor, replaceExisting, out modeStatus);

                if (modeOk && StudioReflect.GetBool(req, "bakeToTimeline", false) && baker != null)
                {
                    float reqDur = StudioReflect.GetFloat(req, "bakeDurationSec", 0f);
                    baker.BakeDuration = reqDur > 0.1f
                        ? Mathf.Clamp(reqDur, 0.5f, 300f)
                        : baker.ComputeRecommendedDuration();
                    baker.SampleRateFps = Math.Max(4, Math.Min(60, StudioReflect.GetInt(req, "bakeFps", 12)));
                    baker.IncludeFaceAndEyes = true;
                    timelineBakeStarted = baker.StartBake(null, out timelineBakeStatus);
                }
            }

            SpatialWorldService.InvalidateCache();

            return new Dictionary<string, object>
            {
                { "ok", loadedOk && modeOk },
                { "clipName", clip.Name },
                { "schemaVersion", clip.SchemaVersion },
                { "sourceType", clip.SourceType },
                { "isMultiActor", clip.IsMultiActorScene },
                { "actorCount", clip.ActorCount },
                { "hasV3FullRig", clip.HasV3FullRigData() },
                { "frameCount", frameCount },
                { "fps", Math.Round(clipFps, 2) },
                { "savedPath", savedPath },
                { "importMode", importMode },
                { "assignedRoles", assignedRoles },
                { "bodyProfiles", CollectBodyProfiles(bridge) },
                { "keyPoseCount", motion != null ? motion.PoseCount : 0 },
                { "motionDurationSec", motion != null ? Math.Round(motion.TotalDuration, 3) : 0.0 },
                { "timelineBakeStarted", timelineBakeStarted },
                { "timelineBakeStatus", timelineBakeStatus },
                { "status", modeStatus }
            };
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static Dictionary<string, object> ControlPoseBridge(Dictionary<string, object> req)
        {
            if (!EnsureAvailable(out var err)) return err;
            var bridge = PoseAliveStudio.Plugin.Bridge;
            if (bridge == null)
                return new Dictionary<string, object> { { "ok", false }, { "error", "PoseAliveStudio PoseBridge importer is not initialized." } };

            string cmd = StudioReflect.GetString(req, "command", "status").Trim().ToLowerInvariant();
            int actorKey = StudioReflect.GetInt(req, "actorKey", bridge.ActiveActorKey);
            var actor = actorKey >= 0 ? ResolveActor(actorKey, out _) : null;

            bool ok = true;
            string statusMsg = "";

            switch (cmd)
            {
                case "preview_frame":
                    if (actor == null) { ok = false; statusMsg = "Valid actorKey required for preview_frame."; break; }
                    ok = bridge.ApplyPreviewFrame(actor, Math.Max(0, StudioReflect.GetInt(req, "frameIndex", 0)), out statusMsg);
                    SpatialWorldService.InvalidateCache();
                    break;
                case "play_preview":
                    if (actor == null) { ok = false; statusMsg = "Valid actorKey required for play_preview."; break; }
                    bridge.PreviewLoop = StudioReflect.GetBool(req, "loop", true);
                    ok = bridge.StartPreviewPlayback(actor, out statusMsg);
                    break;
                case "stop_preview":
                    bridge.StopPreviewPlayback();
                    statusMsg = "Stopped PoseBridge preview playback.";
                    break;
                case "bake_pose":
                    if (actor == null) { ok = false; statusMsg = "Valid actorKey required for bake_pose."; break; }
                    ok = bridge.BakePreview(actor, out statusMsg);
                    SpatialWorldService.InvalidateCache();
                    break;
                case "revert":
                    if (actor == null) { ok = false; statusMsg = "Valid actorKey required for revert."; break; }
                    ok = bridge.RevertPreview(actor, out statusMsg);
                    SpatialWorldService.InvalidateCache();
                    break;
                case "import_keyposes":
                    if (actor == null) { ok = false; statusMsg = "Valid actorKey required for import_keyposes."; break; }
                    ok = bridge.ImportVideoAsKeyPoses(actor, StudioReflect.GetBool(req, "replaceExistingPoses", true), out statusMsg);
                    break;
                case "assign_role":
                    string roleId = StudioReflect.GetString(req, "roleId", "actor_a").Trim();
                    int targetKey = StudioReflect.GetInt(req, "targetActorKey", -1);
                    ok = bridge.AssignRoleActor(roleId, targetKey, out statusMsg);
                    break;
                default:
                    statusMsg = bridge.HasActivePreview
                        ? $"Active PoseBridge clip '{bridge.ActiveClip?.Name}' (frame {bridge.PreviewFrameIndex}, multiActor={bridge.IsMultiActorActive})."
                        : "PoseBridge idle (no active preview).";
                    break;
            }

            return new Dictionary<string, object>
            {
                { "ok", ok },
                { "command", cmd },
                { "status", statusMsg },
                { "hasActivePreview", bridge.HasActivePreview },
                { "isPreviewPlaying", bridge.IsPreviewPlaying },
                { "isMultiActorActive", bridge.IsMultiActorActive },
                { "activeActorKey", bridge.ActiveActorKey },
                { "previewFrameIndex", bridge.PreviewFrameIndex },
                { "activeClipName", bridge.ActiveClip != null ? bridge.ActiveClip.Name : "" },
                { "bodyProfiles", CollectBodyProfiles(bridge) }
            };
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static Dictionary<string, object> CollectBodyProfiles(PoseBridgeImporter bridge)
        {
            var map = new Dictionary<string, object>();
            if (bridge == null) return map;
            var rig = PoseAliveStudio.Plugin.Rig;
            if (rig == null) return map;
            for (int i = 0; i < rig.Actors.Count; i++)
            {
                var a = rig.Actors[i];
                if (a == null) continue;
                string summary = bridge.GetBodyProfileSummary(a.ObjectKey);
                if (!string.IsNullOrEmpty(summary))
                    map[$"{a.ObjectKey}:{a.Name}"] = summary;
            }
            return map;
        }

    }
}
