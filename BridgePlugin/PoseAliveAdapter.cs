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
                    { "fkEnabled", a.FkEnabled },
                    { "ikEnabled", a.IkEnabled },
                    { "bodyFkEnabled", a.BodyFkEnabled },
                    { "modeLabel", a.ModeLabel },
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

            if (loadedBase && fkOk)
            {
                NotifyLiveUi(0, -1, "scene_rig", actorKey, $"Initialized natural standing pose ({usedAnimName}) -> Pure FK");
                FocusLiveCamera(actorKey, LiveCamFocusMode.FullBody, -1, "", null, 0.36f);
                yield return WaitForLiveShowcaseGlide(0.38f);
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


        // ===================================================================== LIVE UI SHOWCASE, SMOOTH SLIDER GLIDE & AUTO-ZOOM COROUTINES (v0.5.3)

        private static float GetLiveGlideSec() => CameraCaptureService.IsLiveSlowDemoPace() ? 0.85f : 0.34f;
        private static float GetLivePostHoldSec() => CameraCaptureService.IsLiveSlowDemoPace() ? 0.65f : 0.14f;

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void NotifyLiveUi(
            int tab,
            int subTab,
            string sectionId,
            int actorKey,
            string statusMsg,
            string openDrawer = null,
            string expandItemId = null,
            HandSide? limbSide = null,
            HandSide? gripSide = null,
            HandSide? softSide = null,
            int? ikSteerLimbIdx = null,
            string mood = null)
        {
            try
            {
                if (Plugin.Ecosystem == null || !Plugin.Ecosystem.HasPoseAliveStudio) return;
                var win = PoseAliveStudio.Plugin.Window;
                if (win == null || !win.LiveMcpFollow) return;
                win.FocusLiveSection(tab, subTab, sectionId, actorKey, statusMsg, openDrawer, expandItemId, limbSide, gripSide, softSide, ikSteerLimbIdx, mood);
            }
            catch { }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncAlignUi(float distCm, float heightCm, float sideCm, float yawDeg, bool autoMount, BodyAlignPreset? preset, int actorKey)
        {
            try
            {
                if (Plugin.Ecosystem == null || !Plugin.Ecosystem.HasPoseAliveStudio) return;
                var win = PoseAliveStudio.Plugin.Window;
                if (win == null || !win.LiveMcpFollow) return;
                win.SyncAlignSlidersUi(distCm, heightCm, sideCm, yawDeg, autoMount, preset, actorKey);
            }
            catch { }
        }

        private static void FocusLiveCamera(
            int actorKey,
            LiveCamFocusMode mode,
            int secondaryKey = -1,
            string detailHint = "",
            Vector3? explicitWorldPoint = null,
            float glideDuration = 0.36f)
        {
            try
            {
                CameraCaptureService.FocusLiveCameraOnActor(actorKey, mode, secondaryKey, detailHint, explicitWorldPoint, glideDuration);
            }
            catch { }
        }

        private static System.Collections.IEnumerator WaitForLiveShowcaseGlide(float maxSec)
        {
            if (!CameraCaptureService.IsLiveUiFollowEnabled() && !CameraCaptureService.IsLiveAutoZoomEnabled())
                yield break;

            bool slow = CameraCaptureService.IsLiveSlowDemoPace();
            float minHold = slow ? 0.65f : 0.14f;
            float cap = slow ? Mathf.Clamp(Mathf.Max(maxSec, 0.85f), 0.35f, 1.40f) : Mathf.Clamp(maxSec, 0.08f, 0.85f);
            float elapsed = 0f;
            while (elapsed < cap)
            {
                yield return null;
                elapsed += Mathf.Min(Time.unscaledDeltaTime, 0.05f);
                if (!CameraCaptureService.IsLiveCameraGliding && elapsed >= minHold)
                    break;
            }
        }

        // ---- Live Coroutine 1: SculptPose (with smooth live slider & bone glide + hidden drawers + full PoseAlive UI presets!) ----
        public static System.Collections.IEnumerator SculptPoseCoroutine(
            Dictionary<string, object> req,
            Action<Dictionary<string, object>> onDone)
        {
            if (!EnsureAvailable(out var err)) { onDone?.Invoke(err); yield break; }

            int actorKey = StudioReflect.GetInt(req, "actorKey", -1);
            var actor = ResolveActor(actorKey, out string aErr);
            if (actor == null)
            {
                onDone?.Invoke(new Dictionary<string, object> { { "ok", false }, { "error", aErr } });
                yield break;
            }

            string preset = StudioReflect.GetString(req, "preset", "").Trim();
            string presetLow = preset.ToLowerInvariant();
            bool liveOn = CameraCaptureService.IsLiveUiFollowEnabled();
            bool zoomOn = CameraCaptureService.IsLiveAutoZoomEnabled();

            // 0) Universal Live UI Driver (`preset="ui:slider:<id>:<val>"` or `preset="ui:<group>:<action>..."`)
            if (presetLow.StartsWith("ui:", StringComparison.Ordinal))
            {
                var uiRes = new Dictionary<string, object>();
                yield return ExecuteUniversalUiCommandCoroutine(actor, preset.Substring(3), liveOn, zoomOn, r => uiRes = r);
                onDone?.Invoke(uiRes);
                yield break;
            }

            // 1) Special PoseAlive Studio UI-level presets (Full Reset, 3D Orient, Assist Modes, Extreme ROM, Symmetry)
            if (TryHandleExtendedUiSculptPreset(actor, presetLow, liveOn, zoomOn, out var extRes, out float extGlideSec))
            {
                if (extGlideSec > 0.01f)
                    yield return WaitForLiveShowcaseGlide(extGlideSec);
                SpatialWorldService.InvalidateCache();
                onDone?.Invoke(extRes);
                yield break;
            }

            // 2) Check for special PoseAlive macro keys inside bones (__hip_shift, __split_spine, __ribcage, __ik_steer_*, __foot_roll_*, __soft_*)
            if (req.TryGetValue("bones", out var rawBonesObj) && rawBonesObj is Dictionary<string, object> rawBoneDict &&
                HasExtendedMacroKeys(rawBoneDict))
            {
                var macroRes = new Dictionary<string, object>();
                yield return ExecuteExtendedMacroGlideCoroutine(actor, rawBoneDict, liveOn, zoomOn, r => macroRes = r);
                onDone?.Invoke(macroRes);
                yield break;
            }

            // 3) Reset Anchor
            if (presetLow == "reset_anchor" || presetLow == "resetanchor")
            {
                NotifyLiveUi(1, 0, "sculpt_spine", actorKey, $"Resetting {actor.Name} to working sculpt anchor...");
                FocusLiveCamera(actorKey, LiveCamFocusMode.FullBody, -1, "", null, 0.34f);
                var resetRes = SculptPose(req);
                if (liveOn || zoomOn)
                    yield return WaitForLiveShowcaseGlide(0.32f);
                onDone?.Invoke(resetRes);
                yield break;
            }

            // 4) Standard FK Presets & Custom bone edits — glide BOTH bones AND PoseSculptor UI sliders smoothly!
            var rig = PoseAliveStudio.Plugin.Rig;
            bool fkOn = StudioReflect.GetMember<bool>(actor.Char.oiCharInfo, "enableFK", false);
            if (!fkOn)
                rig.EnablePureFk(actor, out _, preserveLivePose: true);

            var cachedRig = rig.GetCachedRig(actor.ObjectKey, actor.Char);
            if (cachedRig == null || cachedRig.FkByNorm == null || cachedRig.FkByNorm.Count == 0)
            {
                onDone?.Invoke(new Dictionary<string, object> { { "ok", false }, { "error", "Could not access FK bone rig for actor." } });
                yield break;
            }

            bool relative = StudioReflect.GetBool(req, "relative", true);
            var edits = BuildStandardSculptEdits(presetLow, req);

            if (edits.Count == 0)
            {
                onDone?.Invoke(SculptPose(req));
                yield break;
            }

            // Determine best PoseAlive Studio tab/sub-tab/drawer/side + auto-zoom camera focus from edited bones
            ClassifySculptFocus(presetLow, edits, out int uiSubTab, out string uiSection, out string uiDrawer, out HandSide? uiSide, out LiveCamFocusMode camMode, out string camHint);
            NotifyLiveUi(1, uiSubTab, uiSection, actorKey,
                $"Sculpting {actor.Name}: {(string.IsNullOrEmpty(preset) ? string.Join(", ", edits.Keys.Take(3)) : preset)}",
                openDrawer: uiDrawer,
                limbSide: uiSubTab == 1 ? uiSide : null,
                gripSide: uiSubTab == 2 ? uiSide : null,
                softSide: uiSubTab == 4 ? uiSide : null);
            FocusLiveCamera(actorKey, camMode, -1, camHint, null, 0.36f);

            bool isHybrid = actor.IkEnabled && !actor.BodyFkEnabled;
            PinnedLimbMask pinnedMask = isHybrid ? rig.GetActorPinnedMask(actor.ObjectKey) : PinnedLimbMask.None;

            var startQuats = new Dictionary<string, Quaternion>(StringComparer.OrdinalIgnoreCase);
            var targetQuats = new Dictionary<string, Quaternion>(StringComparer.OrdinalIgnoreCase);
            var boneHandles = new Dictionary<string, LiveFkBoneHandle>(StringComparer.OrdinalIgnoreCase);
            var applied = new List<object>();
            var missed = new List<object>();

            foreach (var kv in edits)
            {
                if (cachedRig.FkByNorm.TryGetValue(kv.Key, out var bh) && bh?.GuideObject?.changeAmount != null)
                {
                    bool readLive = isHybrid && bh.Transform != null &&
                        (RigController.IsHybridPostIkBodyBone(bh.NormalizedName) || RigController.IsPelvisRootBone(bh.NormalizedName));
                    Quaternion curQ = readLive
                        ? bh.Transform.localRotation
                        : Quaternion.Euler(bh.GuideObject.changeAmount.rot);
                    Quaternion nextQ = relative ? (curQ * Quaternion.Euler(kv.Value)) : Quaternion.Euler(kv.Value);

                    startQuats[bh.NormalizedName] = curQ;
                    targetQuats[bh.NormalizedName] = nextQ;
                    boneHandles[bh.NormalizedName] = bh;
                    applied.Add(kv.Key);
                }
                else
                {
                    missed.Add(kv.Key);
                }
            }

            // Snapshot & compute target UI macro sliders so you watch the real PoseAlive sliders glide in sync!
            var macros = PoseAliveStudio.Plugin.Sculptor.GetMacros(actor.ObjectKey);
            var startMacros = CaptureMacroUiSnapshot(macros);
            var targetMacros = CaptureMacroUiSnapshot(macros);
            ProjectBoneEditsIntoMacroSnapshot(targetMacros, edits, relative);

            float glideDur = (liveOn || zoomOn) ? GetLiveGlideSec() : 0f;
            float elapsed = 0f;
            int stepGuard = 0;

            while (true)
            {
                float rawT = glideDur > 0.001f ? Mathf.Clamp01(elapsed / glideDur) : 1f;
                float u = rawT * rawT * (3f - 2f * rawT);

                var stepQuats = new Dictionary<string, Quaternion>(StringComparer.OrdinalIgnoreCase);
                foreach (var kv in boneHandles)
                {
                    Quaternion q = Quaternion.Slerp(startQuats[kv.Key], targetQuats[kv.Key], u);
                    kv.Value.GuideObject.changeAmount.rot = q.eulerAngles;
                    if (kv.Value.Transform != null)
                        kv.Value.Transform.localRotation = q;
                    stepQuats[kv.Key] = q;
                }

                ApplyInterpolatedMacroUiSnapshot(macros, startMacros, targetMacros, u);

                if (isHybrid && applied.Count > 0)
                    CommitHybridOverridesFromEdited(rig, actor, cachedRig, pinnedMask, stepQuats);

                if (rawT >= 1f || ++stepGuard > 150)
                    break;

                yield return null;
                elapsed += Mathf.Min(Time.unscaledDeltaTime, 0.05f);
            }

            if (PoseAliveStudio.Plugin.Life != null && PoseAliveStudio.Plugin.Life.MasterEnabled &&
                !(PoseAliveStudio.Plugin.Motion != null && PoseAliveStudio.Plugin.Motion.IsPlaying))
            {
                PoseAliveStudio.Plugin.Life.RefreshAnchorForActor(actor);
            }

            ActorArbitrator.ClaimBodyForPoseAlive(actorKey, claimFace: false, $"sculpt_pose:{(string.IsNullOrEmpty(preset) ? "custom" : preset)}");
            SpatialWorldService.InvalidateCache();

            onDone?.Invoke(new Dictionary<string, object>
            {
                { "ok", applied.Count > 0 },
                { "actorKey", actorKey },
                { "preset", preset },
                { "relative", relative },
                { "appliedCount", applied.Count },
                { "appliedBones", applied },
                { "missedBones", missed },
                { "liveUiSection", uiSection },
                { "cameraFocus", camMode.ToString() },
                { "axisGuide", "ArmUp00_L:[X=twist,Y=+fwd,Z=-raise] ArmUp00_R:[X=twist,Y=-fwd,Z=+raise] ArmLow01_L/R:[X=+/-roll,Y=+/-bend,Z=0] Spine/Neck/Head:[X=pitch,Y=yaw,Z=roll]" }
            });
        }

        // ---- Live Coroutine 2: Hand Grips (smooth 8-slider finger curl glide + tight hand auto-zoom!) ----
        public static System.Collections.IEnumerator SetHandGripCoroutine(
            Dictionary<string, object> req,
            Action<Dictionary<string, object>> onDone)
        {
            if (!EnsureAvailable(out var err)) { onDone?.Invoke(err); yield break; }

            int actorKey = StudioReflect.GetInt(req, "actorKey", -1);
            var actor = ResolveActor(actorKey, out string aErr);
            if (actor == null) { onDone?.Invoke(new Dictionary<string, object> { { "ok", false }, { "error", aErr } }); yield break; }

            string sideStr = StudioReflect.GetString(req, "side", "Both").Trim();
            string gripStr = StudioReflect.GetString(req, "grip", "Relaxed").Trim();
            if (!Enum.TryParse<HandSide>(sideStr, true, out var side)) side = HandSide.Both;
            if (!Enum.TryParse<HandGripPreset>(gripStr, true, out var grip))
            {
                onDone?.Invoke(new Dictionary<string, object> { { "ok", false }, { "error", $"Unknown HandGripPreset '{gripStr}'. Valid: {string.Join(", ", Enum.GetNames(typeof(HandGripPreset)))}" } });
                yield break;
            }

            bool liveOn = CameraCaptureService.IsLiveUiFollowEnabled();
            bool zoomOn = CameraCaptureService.IsLiveAutoZoomEnabled();

            NotifyLiveUi(1, 2, "sculpt_fingers", actorKey, $"Hand Grip ({side}): {grip}", gripSide: side);
            FocusLiveCamera(actorKey, LiveCamFocusMode.HandDetail, -1, side.ToString().ToLowerInvariant(), null, 0.36f);

            var sculptor = PoseAliveStudio.Plugin.Sculptor;
            var m = sculptor.GetMacros(actor.ObjectKey);
            var startL = new HandFingerState(); startL.CopyFrom(m.LeftHand);
            var startR = new HandFingerState(); startR.CopyFrom(m.RightHand);

            // Compute exact target hand state using PoseSculptor's native preset builder
            ActorArbitrator.ClaimBodyForPoseAlive(actorKey, claimFace: false, $"hand_grip:{grip}");
            sculptor.ApplyHandGrip(actor, side, grip, out string finalStatus);
            var targetL = new HandFingerState(); targetL.CopyFrom(m.LeftHand);
            var targetR = new HandFingerState(); targetR.CopyFrom(m.RightHand);

            if (liveOn || zoomOn)
            {
                float dur = GetLiveGlideSec();
                float elapsed = 0f;
                int guard = 0;
                while (elapsed < dur && ++guard <= 140)
                {
                    float t = Mathf.Clamp01(elapsed / dur);
                    float u = t * t * (3f - 2f * t);
                    if (side == HandSide.Both || side == HandSide.Left) LerpHandState(m.LeftHand, startL, targetL, u);
                    if (side == HandSide.Both || side == HandSide.Right) LerpHandState(m.RightHand, startR, targetR, u);
                    sculptor.ApplyFingerState(actor, side, out _);
                    yield return null;
                    elapsed += Mathf.Min(Time.unscaledDeltaTime, 0.05f);
                }
                if (side == HandSide.Both || side == HandSide.Left) m.LeftHand.CopyFrom(targetL);
                if (side == HandSide.Both || side == HandSide.Right) m.RightHand.CopyFrom(targetR);
                sculptor.ApplyFingerState(actor, side, out _);
                yield return WaitForLiveShowcaseGlide(GetLivePostHoldSec());
            }

            onDone?.Invoke(new Dictionary<string, object>
            {
                { "ok", true },
                { "actorKey", actorKey },
                { "side", side.ToString() },
                { "grip", grip.ToString() },
                { "status", finalStatus }
            });
        }

        // ---- Live Coroutine 3: Face Presets (smooth expression & eye-gaze slider glide + tight face auto-zoom!) ----
        public static System.Collections.IEnumerator SetFacePresetCoroutine(
            Dictionary<string, object> req,
            Action<Dictionary<string, object>> onDone)
        {
            if (!EnsureAvailable(out var err)) { onDone?.Invoke(err); yield break; }

            int actorKey = StudioReflect.GetInt(req, "actorKey", -1);
            var actor = ResolveActor(actorKey, out string aErr);
            if (actor == null) { onDone?.Invoke(new Dictionary<string, object> { { "ok", false }, { "error", aErr } }); yield break; }

            string presetStr = StudioReflect.GetString(req, "preset", "SoftSmile").Trim();
            if (!Enum.TryParse<FaceExpressionPreset>(presetStr, true, out var preset))
            {
                onDone?.Invoke(new Dictionary<string, object> { { "ok", false }, { "error", $"Unknown FaceExpressionPreset '{presetStr}'. Valid: {string.Join(", ", Enum.GetNames(typeof(FaceExpressionPreset)))}" } });
                yield break;
            }

            bool liveOn = CameraCaptureService.IsLiveUiFollowEnabled();
            bool zoomOn = CameraCaptureService.IsLiveAutoZoomEnabled();
            string faceSection = (preset == FaceExpressionPreset.GlanceUp || preset == FaceExpressionPreset.ShyBlush)
                ? "sculpt_eye_gaze"
                : "sculpt_face_sliders";

            NotifyLiveUi(1, 3, faceSection, actorKey, $"Face Expression: {preset}");
            FocusLiveCamera(actorKey, LiveCamFocusMode.FaceDetail, -1, "", null, 0.36f);

            var sculptor = PoseAliveStudio.Plugin.Sculptor;
            var startFace = sculptor.GetFaceState(actor, refreshFromStudio: false).Clone();

            ActorArbitrator.ClaimBodyForPoseAlive(actorKey, claimFace: true, $"face_preset:{preset}");
            sculptor.ApplyFacePreset(actor, preset, out string finalStatus);
            var targetFace = sculptor.GetFaceState(actor, refreshFromStudio: false).Clone();

            if (liveOn || zoomOn)
            {
                var liveFace = sculptor.GetFaceState(actor, refreshFromStudio: false);
                float dur = GetLiveGlideSec();
                float elapsed = 0f;
                int guard = 0;
                while (elapsed < dur && ++guard <= 140)
                {
                    float t = Mathf.Clamp01(elapsed / dur);
                    float u = t * t * (3f - 2f * t);
                    liveFace.EyesOpen = Mathf.Lerp(startFace.EyesOpen, targetFace.EyesOpen, u);
                    liveFace.MouthOpen = Mathf.Lerp(startFace.MouthOpen, targetFace.MouthOpen, u);
                    liveFace.Blush = Mathf.Lerp(startFace.Blush, targetFace.Blush, u);
                    liveFace.Tears = Mathf.Lerp(startFace.Tears, targetFace.Tears, u);
                    if (targetFace.ManualEyeAngles)
                    {
                        liveFace.EyeLookYaw = Mathf.Lerp(startFace.EyeLookYaw, targetFace.EyeLookYaw, u);
                        liveFace.EyeLookPitch = Mathf.Lerp(startFace.EyeLookPitch, targetFace.EyeLookPitch, u);
                    }
                    sculptor.ApplyFaceLive(actor, applyDiscretePatterns: false);
                    yield return null;
                    elapsed += Mathf.Min(Time.unscaledDeltaTime, 0.05f);
                }
                sculptor.ApplyFacePreset(actor, preset, out finalStatus);
                yield return WaitForLiveShowcaseGlide(GetLivePostHoldSec());
            }

            onDone?.Invoke(new Dictionary<string, object>
            {
                { "ok", true },
                { "actorKey", actorKey },
                { "preset", preset.ToString() },
                { "status", finalStatus }
            });
        }

        // ---- Live Coroutine 4: AlignActors ----
        public static System.Collections.IEnumerator AlignActorsCoroutine(
            Dictionary<string, object> req,
            Action<Dictionary<string, object>> onDone)
        {
            int srcKey = StudioReflect.GetInt(req, "sourceActorKey", -1);
            int tgtKey = StudioReflect.GetInt(req, "targetKey", -1);
            string presetStr = StudioReflect.GetString(req, "preset", "FaceToFaceTalk").Trim();
            float distCm = StudioReflect.GetFloat(req, "distanceOffsetCm", 0f);
            float heightCm = StudioReflect.GetFloat(req, "heightOffsetCm", 0f);
            float sideCm = StudioReflect.GetFloat(req, "sideOffsetCm", 0f);
            float extraYaw = StudioReflect.GetFloat(req, "extraYawDeg", 0f);
            bool createMount = StudioReflect.GetBool(req, "createFollowMount", false);

            BodyAlignPreset parsedPreset;
            bool hasPreset = Enum.TryParse<BodyAlignPreset>(presetStr, true, out parsedPreset);

            SyncAlignUi(distCm, heightCm, sideCm, extraYaw, createMount, hasPreset ? (BodyAlignPreset?)parsedPreset : null, srcKey);
            NotifyLiveUi(2, 1, "pins_align", srcKey, $"Aligning Actor #{srcKey} ({presetStr})");

            var res = AlignActors(req);
            if (StudioReflect.GetBool(res, "ok", false))
            {
                var mounts = PoseAliveStudio.Plugin.MountEngine;
                string mId = (createMount && mounts != null && mounts.Mounts.Count > 0) ? mounts.Mounts[mounts.Mounts.Count - 1].MountId : null;
                if (!string.IsNullOrEmpty(mId))
                    NotifyLiveUi(2, 1, "pins_align", srcKey, StudioReflect.GetString(res, "status", ""), expandItemId: mId);

                LiveCamFocusMode camMode = (hasPreset && parsedPreset == BodyAlignPreset.SnapOntoProp)
                    ? LiveCamFocusMode.PropFull
                    : LiveCamFocusMode.FullBody;
                FocusLiveCamera(srcKey, camMode, tgtKey, "", null, 0.38f);
                yield return WaitForLiveShowcaseGlide(0.38f);
            }

            onDone?.Invoke(res);
        }

        // ---- Live Coroutine 5: ManageMount ----
        public static System.Collections.IEnumerator ManageMountCoroutine(
            Dictionary<string, object> req,
            Action<Dictionary<string, object>> onDone)
        {
            int srcKey = StudioReflect.GetInt(req, "sourceActorKey", -1);
            int tgtKey = StudioReflect.GetInt(req, "targetKey", -1);
            string tgtType = StudioReflect.GetString(req, "targetType", "ActorBone").Trim();

            var res = ManageMount(req);
            var mounts = PoseAliveStudio.Plugin.MountEngine;
            string mId = (mounts != null && mounts.Mounts.Count > 0) ? mounts.Mounts[mounts.Mounts.Count - 1].MountId : null;
            NotifyLiveUi(2, 1, "pins_mount_list", srcKey, StudioReflect.GetString(res, "status", "Updated body mount"), expandItemId: mId);

            if (StudioReflect.GetBool(res, "ok", false) && srcKey >= 0)
            {
                LiveCamFocusMode camMode = tgtType.IndexOf("prop", StringComparison.OrdinalIgnoreCase) >= 0
                    ? LiveCamFocusMode.PropFull
                    : LiveCamFocusMode.FullBody;
                FocusLiveCamera(srcKey, camMode, tgtKey, "", null, 0.36f);
                yield return WaitForLiveShowcaseGlide(0.36f);
            }

            onDone?.Invoke(res);
        }

        // ---- Live Coroutine 6: SetHeadAim ----
        public static System.Collections.IEnumerator SetHeadAimCoroutine(
            Dictionary<string, object> req,
            Action<Dictionary<string, object>> onDone)
        {
            int actorKey = StudioReflect.GetInt(req, "actorKey", -1);
            int tgtKey = StudioReflect.GetInt(req, "targetKey", -1);
            string mode = StudioReflect.GetString(req, "mode", "aim").Trim().ToLowerInvariant();

            var res = SetHeadAim(req);
            var mounts = PoseAliveStudio.Plugin.MountEngine;
            string aId = (mounts != null && mounts.HeadAims.Count > 0) ? mounts.HeadAims[mounts.HeadAims.Count - 1].AimId : null;
            NotifyLiveUi(2, 2, "pins_aim_list", actorKey, StudioReflect.GetString(res, "status", "Updated Head Aim-At"), expandItemId: aId);

            if (StudioReflect.GetBool(res, "ok", false))
            {
                if (mode == "mutual")
                    FocusLiveCamera(actorKey, LiveCamFocusMode.FullBody, tgtKey, "", null, 0.36f);
                else if (mode != "clear_all" && mode != "clear_actor" && actorKey >= 0)
                    FocusLiveCamera(actorKey, LiveCamFocusMode.FaceDetail, -1, "", null, 0.36f);
                yield return WaitForLiveShowcaseGlide(0.36f);
            }

            onDone?.Invoke(res);
        }

        // ---- Live Coroutine 7: PinFeetOrManagePins ----
        public static System.Collections.IEnumerator PinFeetOrManagePinsCoroutine(
            Dictionary<string, object> req,
            Action<Dictionary<string, object>> onDone)
        {
            int actorKey = StudioReflect.GetInt(req, "actorKey", -1);
            string action = StudioReflect.GetString(req, "action", "pin_feet").Trim().ToLowerInvariant();

            var res = PinFeetOrManagePins(req);
            var pins = PoseAliveStudio.Plugin.PinSolver;
            string pId = (pins != null && pins.Pins.Count > 0) ? pins.Pins[pins.Pins.Count - 1].PinId : null;
            NotifyLiveUi(2, 0, "pins_active_list", actorKey, StudioReflect.GetString(res, "status", "Updated foot pins"), expandItemId: pId);

            if (StudioReflect.GetBool(res, "ok", false) && actorKey >= 0)
            {
                LiveCamFocusMode camMode = action == "pin_feet" ? LiveCamFocusMode.FeetDetail : LiveCamFocusMode.FullBody;
                FocusLiveCamera(actorKey, camMode, -1, "both", null, 0.36f);
                yield return WaitForLiveShowcaseGlide(0.36f);
            }

            onDone?.Invoke(res);
        }

        // ---- Live Coroutine 8: PinLimb (zooms tightly onto the exact surface contact & finger auto-wrap!) ----
        public static System.Collections.IEnumerator PinLimbCoroutine(
            Dictionary<string, object> req,
            Action<Dictionary<string, object>> onDone)
        {
            int actorKey = StudioReflect.GetInt(req, "actorKey", -1);
            int tgtKey = StudioReflect.GetInt(req, "targetKey", -1);
            string limb = StudioReflect.GetString(req, "limb", "Right Hand").Trim();

            var res = PinLimb(req);
            var pins = PoseAliveStudio.Plugin.PinSolver;
            string pId = (pins != null && pins.Pins.Count > 0) ? pins.Pins[pins.Pins.Count - 1].PinId : null;
            NotifyLiveUi(2, 0, "pins_active_list", actorKey, StudioReflect.GetString(res, "status", $"Pinned {limb}"), expandItemId: pId);

            if (StudioReflect.GetBool(res, "ok", false) && actorKey >= 0)
            {
                // Let FinalIK + FingerAutoWrap settle 2 frames before aiming close-up camera at the exact contact point
                yield return null;
                yield return null;

                Vector3? contactPt = null;
                var actor = ResolveActor(actorKey, out _);
                if (actor != null)
                {
                    var ef = PoseAliveStudio.Plugin.Rig.GetIkEffectorByFriendly(actor.Char, limb);
                    if (ef != null && ef.TransformTarget != null)
                        contactPt = ef.TransformTarget.position;
                }
                FocusLiveCamera(actorKey, LiveCamFocusMode.ContactPoint, tgtKey, limb.ToLowerInvariant(), contactPt, 0.38f);
                yield return WaitForLiveShowcaseGlide(0.38f);
            }

            onDone?.Invoke(res);
        }

        // ---- Live Coroutine 9: SetProceduralLife ----
        public static System.Collections.IEnumerator SetProceduralLifeCoroutine(
            Dictionary<string, object> req,
            Action<Dictionary<string, object>> onDone)
        {
            string mood = StudioReflect.GetString(req, "mood", "Calm").Trim();
            bool revive = StudioReflect.GetBool(req, "reviveStaticScene", false);

            var res = SetProceduralLife(req);
            int tab = revive ? 0 : 3;
            string sec = revive ? "scene_revival" : "anim_life";
            NotifyLiveUi(tab, -1, sec, -1, StudioReflect.GetString(res, "status", $"Procedural Life ({mood})"), mood: mood);

            if (StudioReflect.GetBool(res, "ok", false))
            {
                FocusLiveCamera(-1, LiveCamFocusMode.FullBody, -1, "", null, 0.36f);
                yield return WaitForLiveShowcaseGlide(0.34f);
            }

            onDone?.Invoke(res);
        }

        // ---- Live Coroutine 10: ControlKeyPoses ----
        public static System.Collections.IEnumerator ControlKeyPosesCoroutine(
            Dictionary<string, object> req,
            Action<Dictionary<string, object>> onDone)
        {
            string cmd = StudioReflect.GetString(req, "command", "status").Trim().ToLowerInvariant();
            var res = ControlKeyPoses(req);

            string sec = (cmd == "bake_timeline" || cmd == "clear_timeline" || cmd == "resume_solvers")
                ? "anim_timeline"
                : "anim_keyposes";
            NotifyLiveUi(3, -1, sec, -1, StudioReflect.GetString(res, "status", $"KeyPoses: {cmd}"));

            if (cmd == "capture" || cmd == "preview" || cmd == "scrub" || cmd == "play")
            {
                FocusLiveCamera(-1, LiveCamFocusMode.FullBody, -1, "", null, 0.30f);
                yield return WaitForLiveShowcaseGlide(0.22f);
            }

            onDone?.Invoke(res);
        }

        // ---- Live Coroutine 11 & 12: PoseBridge Import & Control ----
        public static System.Collections.IEnumerator ImportPoseBridgeCoroutine(
            Dictionary<string, object> req,
            Action<Dictionary<string, object>> onDone)
        {
            int actorKey = StudioReflect.GetInt(req, "actorKey", -1);
            var res = ImportPoseBridge(req);

            bool isMulti = StudioReflect.GetBool(res, "isMultiActor", false);
            string sec = isMulti ? "lib_posebridge_roles" : "lib_posebridge_controls";
            NotifyLiveUi(4, 2, sec, actorKey, StudioReflect.GetString(res, "status", "Imported PoseBridge clip"));

            if (StudioReflect.GetBool(res, "ok", false))
            {
                FocusLiveCamera(actorKey, LiveCamFocusMode.FullBody, -1, "", null, 0.36f);
                yield return WaitForLiveShowcaseGlide(0.34f);
            }

            onDone?.Invoke(res);
        }

        public static System.Collections.IEnumerator ControlPoseBridgeCoroutine(
            Dictionary<string, object> req,
            Action<Dictionary<string, object>> onDone)
        {
            int actorKey = StudioReflect.GetInt(req, "actorKey", -1);
            var res = ControlPoseBridge(req);
            NotifyLiveUi(4, 2, "lib_posebridge_controls", actorKey, StudioReflect.GetString(res, "status", "PoseBridge control"));

            if (StudioReflect.GetBool(res, "ok", false))
                yield return WaitForLiveShowcaseGlide(0.18f);

            onDone?.Invoke(res);
        }

        // ===================================================================== LIVE SCULPT MACRO & EXTENDED UI PRESET HELPERS

        private sealed class MacroUiSnapshot
        {
            public float SpineArch, SpineSide, TorsoTwist, LowerBackArch, UpperChestArch, UpperChestSide, UpperChestTwist;
            public float PelvisTilt, PelvisSway, PelvisTwist, NeckPitch, NeckYaw, NeckRoll, HeadPitch, HeadYaw, HeadRoll;
            public float HipShiftX, HipShiftY, HipShiftZ, RibcageShiftX, RibcageShiftZ;
            public LimbSideState Left = new LimbSideState();
            public LimbSideState Right = new LimbSideState();
            public SoftBodySideState SoftLeft = new SoftBodySideState();
            public SoftBodySideState SoftRight = new SoftBodySideState();
        }

        private static MacroUiSnapshot CaptureMacroUiSnapshot(SculptMacroState m)
        {
            var s = new MacroUiSnapshot
            {
                SpineArch = m.SpineArch, SpineSide = m.SpineSide, TorsoTwist = m.TorsoTwist,
                LowerBackArch = m.LowerBackArch, UpperChestArch = m.UpperChestArch,
                UpperChestSide = m.UpperChestSide, UpperChestTwist = m.UpperChestTwist,
                PelvisTilt = m.PelvisTilt, PelvisSway = m.PelvisSway, PelvisTwist = m.PelvisTwist,
                NeckPitch = m.NeckPitch, NeckYaw = m.NeckYaw, NeckRoll = m.NeckRoll,
                HeadPitch = m.HeadPitch, HeadYaw = m.HeadYaw, HeadRoll = m.HeadRoll,
                HipShiftX = m.HipShiftX, HipShiftY = m.HipShiftY, HipShiftZ = m.HipShiftZ,
                RibcageShiftX = m.RibcageShiftX, RibcageShiftZ = m.RibcageShiftZ
            };
            s.Left.CopyFrom(m.Left);
            s.Right.CopyFrom(m.Right);
            s.SoftLeft.ChestLift = m.SoftLeft.ChestLift; s.SoftLeft.ChestSquish = m.SoftLeft.ChestSquish;
            s.SoftLeft.ChestRoll = m.SoftLeft.ChestRoll; s.SoftLeft.GluteShift = m.SoftLeft.GluteShift;
            s.SoftRight.ChestLift = m.SoftRight.ChestLift; s.SoftRight.ChestSquish = m.SoftRight.ChestSquish;
            s.SoftRight.ChestRoll = m.SoftRight.ChestRoll; s.SoftRight.GluteShift = m.SoftRight.GluteShift;
            return s;
        }

        private static void ApplyInterpolatedMacroUiSnapshot(SculptMacroState m, MacroUiSnapshot a, MacroUiSnapshot b, float u)
        {
            m.SpineArch = Mathf.Lerp(a.SpineArch, b.SpineArch, u);
            m.SpineSide = Mathf.Lerp(a.SpineSide, b.SpineSide, u);
            m.TorsoTwist = Mathf.Lerp(a.TorsoTwist, b.TorsoTwist, u);
            m.LowerBackArch = Mathf.Lerp(a.LowerBackArch, b.LowerBackArch, u);
            m.UpperChestArch = Mathf.Lerp(a.UpperChestArch, b.UpperChestArch, u);
            m.UpperChestSide = Mathf.Lerp(a.UpperChestSide, b.UpperChestSide, u);
            m.UpperChestTwist = Mathf.Lerp(a.UpperChestTwist, b.UpperChestTwist, u);
            m.PelvisTilt = Mathf.Lerp(a.PelvisTilt, b.PelvisTilt, u);
            m.PelvisSway = Mathf.Lerp(a.PelvisSway, b.PelvisSway, u);
            m.PelvisTwist = Mathf.Lerp(a.PelvisTwist, b.PelvisTwist, u);
            m.NeckPitch = Mathf.Lerp(a.NeckPitch, b.NeckPitch, u);
            m.NeckYaw = Mathf.Lerp(a.NeckYaw, b.NeckYaw, u);
            m.NeckRoll = Mathf.Lerp(a.NeckRoll, b.NeckRoll, u);
            m.HeadPitch = Mathf.Lerp(a.HeadPitch, b.HeadPitch, u);
            m.HeadYaw = Mathf.Lerp(a.HeadYaw, b.HeadYaw, u);
            m.HeadRoll = Mathf.Lerp(a.HeadRoll, b.HeadRoll, u);
            m.HipShiftX = Mathf.Lerp(a.HipShiftX, b.HipShiftX, u);
            m.HipShiftY = Mathf.Lerp(a.HipShiftY, b.HipShiftY, u);
            m.HipShiftZ = Mathf.Lerp(a.HipShiftZ, b.HipShiftZ, u);
            m.RibcageShiftX = Mathf.Lerp(a.RibcageShiftX, b.RibcageShiftX, u);
            m.RibcageShiftZ = Mathf.Lerp(a.RibcageShiftZ, b.RibcageShiftZ, u);

            LerpLimbState(m.Left, a.Left, b.Left, u);
            LerpLimbState(m.Right, a.Right, b.Right, u);

            m.SoftLeft.ChestLift = Mathf.Lerp(a.SoftLeft.ChestLift, b.SoftLeft.ChestLift, u);
            m.SoftLeft.ChestSquish = Mathf.Lerp(a.SoftLeft.ChestSquish, b.SoftLeft.ChestSquish, u);
            m.SoftLeft.ChestRoll = Mathf.Lerp(a.SoftLeft.ChestRoll, b.SoftLeft.ChestRoll, u);
            m.SoftLeft.GluteShift = Mathf.Lerp(a.SoftLeft.GluteShift, b.SoftLeft.GluteShift, u);
            m.SoftRight.ChestLift = Mathf.Lerp(a.SoftRight.ChestLift, b.SoftRight.ChestLift, u);
            m.SoftRight.ChestSquish = Mathf.Lerp(a.SoftRight.ChestSquish, b.SoftRight.ChestSquish, u);
            m.SoftRight.ChestRoll = Mathf.Lerp(a.SoftRight.ChestRoll, b.SoftRight.ChestRoll, u);
            m.SoftRight.GluteShift = Mathf.Lerp(a.SoftRight.GluteShift, b.SoftRight.GluteShift, u);
        }

        private static void LerpLimbState(LimbSideState dst, LimbSideState a, LimbSideState b, float u)
        {
            dst.ShoulderShrug = Mathf.Lerp(a.ShoulderShrug, b.ShoulderShrug, u);
            dst.ShoulderForward = Mathf.Lerp(a.ShoulderForward, b.ShoulderForward, u);
            dst.ArmRaise = Mathf.Lerp(a.ArmRaise, b.ArmRaise, u);
            dst.ArmForward = Mathf.Lerp(a.ArmForward, b.ArmForward, u);
            dst.ArmTwist = Mathf.Lerp(a.ArmTwist, b.ArmTwist, u);
            dst.ElbowBend = Mathf.Lerp(a.ElbowBend, b.ElbowBend, u);
            dst.ForearmTwist = Mathf.Lerp(a.ForearmTwist, b.ForearmTwist, u);
            dst.WristPitch = Mathf.Lerp(a.WristPitch, b.WristPitch, u);
            dst.WristYaw = Mathf.Lerp(a.WristYaw, b.WristYaw, u);
            dst.WristRoll = Mathf.Lerp(a.WristRoll, b.WristRoll, u);
            dst.ThighRaise = Mathf.Lerp(a.ThighRaise, b.ThighRaise, u);
            dst.LegSpread = Mathf.Lerp(a.LegSpread, b.LegSpread, u);
            dst.ThighTwist = Mathf.Lerp(a.ThighTwist, b.ThighTwist, u);
            dst.KneeBend = Mathf.Lerp(a.KneeBend, b.KneeBend, u);
            dst.AnklePitch = Mathf.Lerp(a.AnklePitch, b.AnklePitch, u);
            dst.AnkleRoll = Mathf.Lerp(a.AnkleRoll, b.AnkleRoll, u);
            dst.ToeCurl = Mathf.Lerp(a.ToeCurl, b.ToeCurl, u);
        }

        private static void LerpHandState(HandFingerState dst, HandFingerState a, HandFingerState b, float u)
        {
            dst.ThumbCurl = Mathf.Lerp(a.ThumbCurl, b.ThumbCurl, u);
            dst.IndexCurl = Mathf.Lerp(a.IndexCurl, b.IndexCurl, u);
            dst.MiddleCurl = Mathf.Lerp(a.MiddleCurl, b.MiddleCurl, u);
            dst.RingCurl = Mathf.Lerp(a.RingCurl, b.RingCurl, u);
            dst.LittleCurl = Mathf.Lerp(a.LittleCurl, b.LittleCurl, u);
            dst.FingerSpread = Mathf.Lerp(a.FingerSpread, b.FingerSpread, u);
            dst.ThumbOpposed = Mathf.Lerp(a.ThumbOpposed, b.ThumbOpposed, u);
            dst.NaturalCascade = Mathf.Lerp(a.NaturalCascade, b.NaturalCascade, u);
        }

        private static void ProjectBoneEditsIntoMacroSnapshot(MacroUiSnapshot m, Dictionary<string, Vector3> edits, bool relative)
        {
            float add(float cur, float d) => relative ? (cur + d) : d;
            foreach (var kv in edits)
            {
                string n = kv.Key;
                Vector3 v = kv.Value;
                if (n.Equals("Spine01", StringComparison.OrdinalIgnoreCase) ||
                    n.Equals("Spine02", StringComparison.OrdinalIgnoreCase) ||
                    n.Equals("Spine03", StringComparison.OrdinalIgnoreCase))
                {
                    m.SpineArch = Mathf.Clamp(add(m.SpineArch, v.x), -95f, 95f);
                    m.TorsoTwist = Mathf.Clamp(add(m.TorsoTwist, v.y), -95f, 95f);
                    m.SpineSide = Mathf.Clamp(add(m.SpineSide, v.z), -65f, 65f);
                }
                else if (n.Equals("Kosi01", StringComparison.OrdinalIgnoreCase) || n.Equals("Kosi02", StringComparison.OrdinalIgnoreCase))
                {
                    m.PelvisTilt = Mathf.Clamp(add(m.PelvisTilt, v.x), -85f, 85f);
                    m.PelvisTwist = Mathf.Clamp(add(m.PelvisTwist, v.y), -85f, 85f);
                    m.PelvisSway = Mathf.Clamp(add(m.PelvisSway, v.z), -65f, 65f);
                }
                else if (n.Equals("Neck", StringComparison.OrdinalIgnoreCase))
                {
                    m.NeckPitch = Mathf.Clamp(add(m.NeckPitch, v.x), -70f, 70f);
                    m.NeckYaw = Mathf.Clamp(add(m.NeckYaw, v.y), -70f, 70f);
                    m.NeckRoll = Mathf.Clamp(add(m.NeckRoll, v.z), -70f, 70f);
                }
                else if (n.Equals("Head", StringComparison.OrdinalIgnoreCase))
                {
                    m.HeadPitch = Mathf.Clamp(add(m.HeadPitch, v.x), -75f, 75f);
                    m.HeadYaw = Mathf.Clamp(add(m.HeadYaw, v.y), -95f, 95f);
                    m.HeadRoll = Mathf.Clamp(add(m.HeadRoll, v.z), -65f, 65f);
                }
                else if (n.Equals("Shoulder_L", StringComparison.OrdinalIgnoreCase))
                {
                    m.Left.ShoulderForward = Mathf.Clamp(add(m.Left.ShoulderForward, -v.y), -55f, 70f);
                    m.Left.ShoulderShrug = Mathf.Clamp(add(m.Left.ShoulderShrug, v.z), -40f, 65f);
                }
                else if (n.Equals("Shoulder_R", StringComparison.OrdinalIgnoreCase))
                {
                    m.Right.ShoulderForward = Mathf.Clamp(add(m.Right.ShoulderForward, v.y), -55f, 70f);
                    m.Right.ShoulderShrug = Mathf.Clamp(add(m.Right.ShoulderShrug, -v.z), -40f, 65f);
                }
                else if (n.Equals("ArmUp00_L", StringComparison.OrdinalIgnoreCase))
                {
                    m.Left.ArmTwist = Mathf.Clamp(add(m.Left.ArmTwist, v.x), -145f, 145f);
                    m.Left.ArmForward = Mathf.Clamp(add(m.Left.ArmForward, v.y), -120f, 175f);
                    m.Left.ArmRaise = Mathf.Clamp(add(m.Left.ArmRaise, -v.z), -120f, 175f);
                }
                else if (n.Equals("ArmUp00_R", StringComparison.OrdinalIgnoreCase))
                {
                    m.Right.ArmTwist = Mathf.Clamp(add(m.Right.ArmTwist, v.x), -145f, 145f);
                    m.Right.ArmForward = Mathf.Clamp(add(m.Right.ArmForward, -v.y), -120f, 175f);
                    m.Right.ArmRaise = Mathf.Clamp(add(m.Right.ArmRaise, v.z), -120f, 175f);
                }
                else if (n.Equals("ArmLow01_L", StringComparison.OrdinalIgnoreCase))
                {
                    m.Left.ForearmTwist = Mathf.Clamp(add(m.Left.ForearmTwist, v.x), -145f, 145f);
                    m.Left.ElbowBend = Mathf.Clamp(add(m.Left.ElbowBend, v.y), -20f, 165f);
                }
                else if (n.Equals("ArmLow01_R", StringComparison.OrdinalIgnoreCase))
                {
                    m.Right.ForearmTwist = Mathf.Clamp(add(m.Right.ForearmTwist, -v.x), -145f, 145f);
                    m.Right.ElbowBend = Mathf.Clamp(add(m.Right.ElbowBend, -v.y), -20f, 165f);
                }
                else if (n.Equals("Hand_L", StringComparison.OrdinalIgnoreCase))
                {
                    m.Left.WristRoll = Mathf.Clamp(add(m.Left.WristRoll, v.x), -110f, 110f);
                    m.Left.WristYaw = Mathf.Clamp(add(m.Left.WristYaw, v.y), -70f, 70f);
                    m.Left.WristPitch = Mathf.Clamp(add(m.Left.WristPitch, -v.z), -105f, 105f);
                }
                else if (n.Equals("Hand_R", StringComparison.OrdinalIgnoreCase))
                {
                    m.Right.WristRoll = Mathf.Clamp(add(m.Right.WristRoll, -v.x), -110f, 110f);
                    m.Right.WristYaw = Mathf.Clamp(add(m.Right.WristYaw, -v.y), -70f, 70f);
                    m.Right.WristPitch = Mathf.Clamp(add(m.Right.WristPitch, v.z), -105f, 105f);
                }
                else if (n.Equals("LegUp00_L", StringComparison.OrdinalIgnoreCase))
                {
                    m.Left.ThighRaise = Mathf.Clamp(add(m.Left.ThighRaise, -v.x), -110f, 175f);
                    m.Left.ThighTwist = Mathf.Clamp(add(m.Left.ThighTwist, -v.y), -130f, 130f);
                    m.Left.LegSpread = Mathf.Clamp(add(m.Left.LegSpread, -v.z), -65f, 180f);
                }
                else if (n.Equals("LegUp00_R", StringComparison.OrdinalIgnoreCase))
                {
                    m.Right.ThighRaise = Mathf.Clamp(add(m.Right.ThighRaise, -v.x), -110f, 175f);
                    m.Right.ThighTwist = Mathf.Clamp(add(m.Right.ThighTwist, v.y), -130f, 130f);
                    m.Right.LegSpread = Mathf.Clamp(add(m.Right.LegSpread, v.z), -65f, 180f);
                }
                else if (n.Equals("LegLow01_L", StringComparison.OrdinalIgnoreCase))
                    m.Left.KneeBend = Mathf.Clamp(add(m.Left.KneeBend, v.x), -15f, 165f);
                else if (n.Equals("LegLow01_R", StringComparison.OrdinalIgnoreCase))
                    m.Right.KneeBend = Mathf.Clamp(add(m.Right.KneeBend, v.x), -15f, 165f);
                else if (n.Equals("Foot01_L", StringComparison.OrdinalIgnoreCase))
                {
                    m.Left.AnklePitch = Mathf.Clamp(add(m.Left.AnklePitch, v.x), -75f, 110f);
                    m.Left.AnkleRoll = Mathf.Clamp(add(m.Left.AnkleRoll, v.z), -65f, 65f);
                }
                else if (n.Equals("Foot01_R", StringComparison.OrdinalIgnoreCase))
                {
                    m.Right.AnklePitch = Mathf.Clamp(add(m.Right.AnklePitch, v.x), -75f, 110f);
                    m.Right.AnkleRoll = Mathf.Clamp(add(m.Right.AnkleRoll, -v.z), -65f, 65f);
                }
                else if (n.Equals("Toes01_L", StringComparison.OrdinalIgnoreCase))
                    m.Left.ToeCurl = Mathf.Clamp(add(m.Left.ToeCurl, v.x), -65f, 85f);
                else if (n.Equals("Toes01_R", StringComparison.OrdinalIgnoreCase))
                    m.Right.ToeCurl = Mathf.Clamp(add(m.Right.ToeCurl, v.x), -65f, 85f);
                else if (n.StartsWith("Mune", StringComparison.OrdinalIgnoreCase))
                {
                    if (n.EndsWith("_L", StringComparison.OrdinalIgnoreCase))
                        m.SoftLeft.ChestLift = Mathf.Clamp(add(m.SoftLeft.ChestLift, -v.x), -65f, 75f);
                    else if (n.EndsWith("_R", StringComparison.OrdinalIgnoreCase))
                        m.SoftRight.ChestLift = Mathf.Clamp(add(m.SoftRight.ChestLift, -v.x), -65f, 75f);
                }
            }
        }

        private static Dictionary<string, Vector3> BuildStandardSculptEdits(string presetLow, Dictionary<string, object> req)
        {
            var edits = new Dictionary<string, Vector3>(StringComparer.OrdinalIgnoreCase);
            switch (presetLow)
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
                    if (kv.Key.StartsWith("__", StringComparison.Ordinal)) continue;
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
            return edits;
        }

        private static void ClassifySculptFocus(
            string presetLow,
            Dictionary<string, Vector3> edits,
            out int subTab,
            out string section,
            out string drawer,
            out HandSide? side,
            out LiveCamFocusMode camMode,
            out string camHint)
        {
            subTab = 0; section = "sculpt_spine"; drawer = null; side = null;
            camMode = LiveCamFocusMode.FullBody; camHint = "";

            if (!string.IsNullOrEmpty(presetLow))
            {
                if (presetLow.Contains("lean")) { subTab = 0; section = "sculpt_spine"; camMode = LiveCamFocusMode.FullBody; return; }
                subTab = 1; section = "sculpt_arms"; side = HandSide.Both; camMode = LiveCamFocusMode.FullBody; return;
            }

            bool hasHead = false, hasSpine = false, hasArmL = false, hasArmR = false, hasLegL = false, hasLegR = false;
            bool hasHandL = false, hasHandR = false, hasFootL = false, hasFootR = false, hasSoft = false;

            foreach (var k in edits.Keys)
            {
                if (k.Equals("Head", StringComparison.OrdinalIgnoreCase) || k.Equals("Neck", StringComparison.OrdinalIgnoreCase)) hasHead = true;
                else if (k.StartsWith("Spine", StringComparison.OrdinalIgnoreCase) || k.StartsWith("Kosi", StringComparison.OrdinalIgnoreCase)) hasSpine = true;
                else if (k.Equals("Hand_L", StringComparison.OrdinalIgnoreCase)) hasHandL = true;
                else if (k.Equals("Hand_R", StringComparison.OrdinalIgnoreCase)) hasHandR = true;
                else if (k.StartsWith("Foot01_L", StringComparison.OrdinalIgnoreCase) || k.StartsWith("Toes01_L", StringComparison.OrdinalIgnoreCase)) hasFootL = true;
                else if (k.StartsWith("Foot01_R", StringComparison.OrdinalIgnoreCase) || k.StartsWith("Toes01_R", StringComparison.OrdinalIgnoreCase)) hasFootR = true;
                else if (k.EndsWith("_L", StringComparison.OrdinalIgnoreCase) && (k.StartsWith("Arm", StringComparison.OrdinalIgnoreCase) || k.StartsWith("Shoulder", StringComparison.OrdinalIgnoreCase))) hasArmL = true;
                else if (k.EndsWith("_R", StringComparison.OrdinalIgnoreCase) && (k.StartsWith("Arm", StringComparison.OrdinalIgnoreCase) || k.StartsWith("Shoulder", StringComparison.OrdinalIgnoreCase))) hasArmR = true;
                else if (k.EndsWith("_L", StringComparison.OrdinalIgnoreCase) && k.StartsWith("Leg", StringComparison.OrdinalIgnoreCase)) hasLegL = true;
                else if (k.EndsWith("_R", StringComparison.OrdinalIgnoreCase) && k.StartsWith("Leg", StringComparison.OrdinalIgnoreCase)) hasLegR = true;
                else if (k.StartsWith("Mune", StringComparison.OrdinalIgnoreCase) || k.StartsWith("Siri", StringComparison.OrdinalIgnoreCase)) hasSoft = true;
            }

            if (hasSoft && !hasSpine && !hasArmL && !hasArmR && !hasLegL && !hasLegR)
            {
                subTab = 4; section = "sculpt_soft_quick"; drawer = "soft_bones"; side = HandSide.Both;
                camMode = LiveCamFocusMode.TorsoDetail; return;
            }
            if ((hasHandL || hasHandR) && !hasSpine && !hasArmL && !hasArmR && !hasLegL && !hasLegR)
            {
                subTab = 2; section = "sculpt_wrists_ankles";
                side = (hasHandL && hasHandR) ? HandSide.Both : (hasHandL ? HandSide.Left : HandSide.Right);
                camMode = LiveCamFocusMode.HandDetail;
                camHint = side.Value.ToString().ToLowerInvariant();
                return;
            }
            if ((hasFootL || hasFootR) && !hasSpine && !hasArmL && !hasArmR && !hasLegL && !hasLegR)
            {
                subTab = 2; section = "sculpt_wrists_ankles";
                side = (hasFootL && hasFootR) ? HandSide.Both : (hasFootL ? HandSide.Left : HandSide.Right);
                camMode = LiveCamFocusMode.FeetDetail;
                camHint = side.Value.ToString().ToLowerInvariant();
                return;
            }
            if (hasHead && !hasSpine && !hasArmL && !hasArmR && !hasLegL && !hasLegR)
            {
                subTab = 0; section = "sculpt_head_neck";
                camMode = LiveCamFocusMode.FaceDetail;
                return;
            }
            if ((hasArmL || hasArmR) && !hasSpine && !hasLegL && !hasLegR)
            {
                subTab = 1; section = "sculpt_arms";
                side = (hasArmL && hasArmR) ? HandSide.Both : (hasArmL ? HandSide.Left : HandSide.Right);
                camMode = LiveCamFocusMode.FullBody;
                return;
            }
            if ((hasLegL || hasLegR) && !hasSpine && !hasArmL && !hasArmR)
            {
                subTab = 1; section = "sculpt_legs";
                side = (hasLegL && hasLegR) ? HandSide.Both : (hasLegL ? HandSide.Left : HandSide.Right);
                camMode = LiveCamFocusMode.FullBody;
                return;
            }
            if (hasSpine)
            {
                subTab = 0; section = "sculpt_spine";
                camMode = LiveCamFocusMode.FullBody;
            }
        }

        private static void CommitHybridOverridesFromEdited(
            RigController rig,
            SceneActorEntry actor,
            CachedActorRig cachedRig,
            PinnedLimbMask pinnedMask,
            Dictionary<string, Quaternion> editedQuats)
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
                if (editedQuats.TryGetValue(b.NormalizedName, out Quaternion eq)) q = eq;
                else if (b.Transform != null) q = b.Transform.localRotation;
                else if (b.GuideObject?.changeAmount != null) q = Quaternion.Euler(b.GuideObject.changeAmount.rot);
                else continue;

                if (RigController.IsPelvisRootBone(b.NormalizedName)) preIkMap[b.NormalizedName] = q;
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

        private static bool TryHandleExtendedUiSculptPreset(
            SceneActorEntry actor,
            string presetLow,
            bool liveOn,
            bool zoomOn,
            out Dictionary<string, object> result,
            out float waitSec)
        {
            result = null;
            waitSec = 0f;
            if (string.IsNullOrEmpty(presetLow)) return false;

            var sculptor = PoseAliveStudio.Plugin.Sculptor;
            var pins = PoseAliveStudio.Plugin.PinSolver;
            var mounts = PoseAliveStudio.Plugin.MountEngine;
            int key = actor.ObjectKey;
            string msg = "";
            bool ok = false;

            if (presetLow == "full_reset" || presetLow == "fullreset")
            {
                PoseAliveStudio.Plugin.Window?.TriggerFullResetFromMcp(actor);
                if (PoseAliveStudio.Plugin.Window == null)
                    sculptor.FullResetActorToSessionStart(actor, pins, mounts, out msg);
                else
                    msg = $"Full Reset complete for {actor.Name}.";
                FocusLiveCamera(key, LiveCamFocusMode.FullBody, -1, "", null, 0.36f);
                waitSec = (liveOn || zoomOn) ? 0.36f : 0f;
                result = new Dictionary<string, object> { { "ok", true }, { "actorKey", key }, { "preset", "full_reset" }, { "status", msg } };
                return true;
            }

            if (presetLow == "snap_to_floor" || presetLow == "snaptofloor")
            {
                NotifyLiveUi(1, 0, "sculpt_orient", key, $"Snapping {actor.Name} to floor Y=0", openDrawer: "body_orient");
                ok = sculptor.SnapActorToFloor(actor, pins, out msg, 0f);
                FocusLiveCamera(key, LiveCamFocusMode.FullBody, -1, "", null, 0.36f);
                waitSec = (liveOn || zoomOn) ? 0.36f : 0f;
                result = new Dictionary<string, object> { { "ok", ok }, { "actorKey", key }, { "preset", "snap_to_floor" }, { "status", msg } };
                return true;
            }

            BodyOrientationPreset? orientPreset = null;
            if (presetLow == "orient_upright") orientPreset = BodyOrientationPreset.Upright;
            else if (presetLow == "orient_lie_back") orientPreset = BodyOrientationPreset.LieBack;
            else if (presetLow == "orient_lie_front") orientPreset = BodyOrientationPreset.LieFront;
            else if (presetLow == "orient_side_left") orientPreset = BodyOrientationPreset.LieSideLeft;
            else if (presetLow == "orient_side_right") orientPreset = BodyOrientationPreset.LieSideRight;
            else if (presetLow == "orient_handstand") orientPreset = BodyOrientationPreset.Handstand;

            if (orientPreset.HasValue)
            {
                NotifyLiveUi(1, 0, "sculpt_orient", key, $"3D Orientation -> {orientPreset.Value}", openDrawer: "body_orient");
                ok = sculptor.ApplyBodyOrientationPreset(actor, orientPreset.Value, pins, snapToFloor: true, out msg);
                FocusLiveCamera(key, LiveCamFocusMode.FullBody, -1, "", null, 0.38f);
                waitSec = (liveOn || zoomOn) ? 0.38f : 0f;
                result = new Dictionary<string, object> { { "ok", ok }, { "actorKey", key }, { "preset", presetLow }, { "status", msg } };
                return true;
            }

            BodyAssistMode? assistMode = null;
            if (presetLow == "assist_squat" || presetLow == "assist_squat_plie") assistMode = BodyAssistMode.SquatPlie;
            else if (presetLow == "assist_dance_iso") assistMode = BodyAssistMode.DanceIsolation;
            else if (presetLow == "assist_yoga_4pt") assistMode = BodyAssistMode.YogaFourPoint;
            else if (presetLow == "assist_single_leg_l") assistMode = BodyAssistMode.SingleLegLeft;
            else if (presetLow == "assist_single_leg_r") assistMode = BodyAssistMode.SingleLegRight;
            else if (presetLow == "assist_free_fk") assistMode = BodyAssistMode.None;

            if (assistMode.HasValue)
            {
                NotifyLiveUi(1, 0, "sculpt_locks", key, $"Body Assist Mode -> {assistMode.Value}");
                ok = sculptor.ApplyBodyAssistPreset(actor, assistMode.Value, pins, out msg);
                FocusLiveCamera(key, LiveCamFocusMode.FullBody, -1, "", null, 0.36f);
                waitSec = (liveOn || zoomOn) ? 0.36f : 0f;
                result = new Dictionary<string, object> { { "ok", ok }, { "actorKey", key }, { "preset", presetLow }, { "status", msg } };
                return true;
            }

            if (presetLow == "extreme_rom_on" || presetLow == "extreme_rom_off")
            {
                sculptor.ExtremeRom = presetLow == "extreme_rom_on";
                NotifyLiveUi(1, 0, "sculpt_locks", key, $"Extreme Flexibility ROM -> {(sculptor.ExtremeRom ? "ON" : "OFF")}");
                waitSec = liveOn ? 0.22f : 0f;
                result = new Dictionary<string, object> { { "ok", true }, { "actorKey", key }, { "extremeRom", sculptor.ExtremeRom } };
                return true;
            }

            if (presetLow == "mirror_l_to_r" || presetLow == "mirror_r_to_l" || presetLow == "flip_full_pose")
            {
                NotifyLiveUi(1, 0, "sculpt_symmetry", key, $"Symmetry -> {presetLow}");
                if (presetLow == "flip_full_pose") sculptor.FlipFullPose(actor, out msg);
                else sculptor.MirrorPose(actor, presetLow == "mirror_l_to_r", out msg);
                FocusLiveCamera(key, LiveCamFocusMode.FullBody, -1, "", null, 0.34f);
                waitSec = (liveOn || zoomOn) ? 0.34f : 0f;
                result = new Dictionary<string, object> { { "ok", true }, { "actorKey", key }, { "preset", presetLow }, { "status", msg } };
                return true;
            }

            return false;
        }

        private static bool HasExtendedMacroKeys(Dictionary<string, object> d)
        {
            foreach (var k in d.Keys)
                if (k.StartsWith("__", StringComparison.Ordinal)) return true;
            return false;
        }

        private static System.Collections.IEnumerator ExecuteExtendedMacroGlideCoroutine(
            SceneActorEntry actor,
            Dictionary<string, object> d,
            bool liveOn,
            bool zoomOn,
            Action<Dictionary<string, object>> onDone)
        {
            var sculptor = PoseAliveStudio.Plugin.Sculptor;
            var pins = PoseAliveStudio.Plugin.PinSolver;
            var m = sculptor.GetMacros(actor.ObjectKey);
            int key = actor.ObjectKey;

            var startM = CaptureMacroUiSnapshot(m);
            var targetM = CaptureMacroUiSnapshot(m);
            var applied = new List<object>();

            int uiSubTab = 0;
            string uiSec = "sculpt_hips";
            string uiDrawer = null;
            int? steerIdx = null;
            LiveCamFocusMode camMode = LiveCamFocusMode.FullBody;
            string camHint = "";

            Vector3? ikSteerTarget = null;
            PinnedLimbMask ikSteerLimb = PinnedLimbMask.None;
            float? footRollTarget = null;
            PinnedLimbMask footRollLimb = PinnedLimbMask.None;

            foreach (var kv in d)
            {
                if (!(kv.Value is System.Collections.IList lst) || lst.Count < 1) continue;
                float x = Convert.ToSingle(lst[0], System.Globalization.CultureInfo.InvariantCulture);
                float y = lst.Count >= 2 ? Convert.ToSingle(lst[1], System.Globalization.CultureInfo.InvariantCulture) : 0f;
                float z = lst.Count >= 3 ? Convert.ToSingle(lst[2], System.Globalization.CultureInfo.InvariantCulture) : 0f;
                string k = kv.Key.ToLowerInvariant();

                if (k == "__hip_shift")
                {
                    targetM.HipShiftX = x; targetM.HipShiftY = y; targetM.HipShiftZ = z;
                    uiSubTab = 0; uiSec = "sculpt_hips"; camMode = LiveCamFocusMode.FullBody;
                    applied.Add(kv.Key);
                }
                else if (k == "__split_spine")
                {
                    targetM.LowerBackArch = x; targetM.UpperChestArch = y; targetM.UpperChestSide = z;
                    uiSubTab = 0; uiSec = "sculpt_split_spine"; uiDrawer = "split_spine"; camMode = LiveCamFocusMode.TorsoDetail;
                    applied.Add(kv.Key);
                }
                else if (k == "__ribcage")
                {
                    targetM.RibcageShiftX = x; targetM.RibcageShiftZ = y; targetM.UpperChestTwist = z;
                    uiSubTab = 0; uiSec = "sculpt_split_spine"; uiDrawer = "split_spine"; camMode = LiveCamFocusMode.TorsoDetail;
                    applied.Add(kv.Key);
                }
                else if (k == "__soft_chest")
                {
                    targetM.SoftLeft.ChestLift = targetM.SoftRight.ChestLift = x;
                    targetM.SoftLeft.ChestSquish = targetM.SoftRight.ChestSquish = y;
                    targetM.SoftLeft.ChestRoll = targetM.SoftRight.ChestRoll = z;
                    uiSubTab = 4; uiSec = "sculpt_soft_quick"; camMode = LiveCamFocusMode.TorsoDetail;
                    applied.Add(kv.Key);
                }
                else if (k == "__soft_glutes")
                {
                    targetM.SoftLeft.GluteShift = x; targetM.SoftRight.GluteShift = lst.Count >= 2 ? y : x;
                    uiSubTab = 4; uiSec = "sculpt_soft_quick"; camMode = LiveCamFocusMode.TorsoDetail; camHint = "glute";
                    applied.Add(kv.Key);
                }
                else if (k == "__ik_steer_lfoot" || k == "__ik_steer_rfoot" || k == "__ik_steer_lhand" || k == "__ik_steer_rhand")
                {
                    ikSteerTarget = new Vector3(x, y, z);
                    ikSteerLimb = k.EndsWith("lfoot") ? PinnedLimbMask.LeftLeg
                                : (k.EndsWith("rfoot") ? PinnedLimbMask.RightLeg
                                : (k.EndsWith("lhand") ? PinnedLimbMask.LeftArm : PinnedLimbMask.RightArm));
                    steerIdx = k.EndsWith("lfoot") ? 0 : (k.EndsWith("rfoot") ? 1 : (k.EndsWith("lhand") ? 2 : 3));
                    uiSubTab = 1; uiSec = "sculpt_ik_steer"; uiDrawer = "ik_steer";
                    bool isFt = (steerIdx.Value == 0 || steerIdx.Value == 1);
                    camMode = isFt ? LiveCamFocusMode.FeetDetail : LiveCamFocusMode.HandDetail;
                    camHint = (steerIdx.Value == 0 || steerIdx.Value == 2) ? "left" : "right";
                    applied.Add(kv.Key);
                }
                else if (k == "__foot_roll_l" || k == "__foot_roll_r")
                {
                    footRollTarget = x;
                    footRollLimb = k.EndsWith("_l") ? PinnedLimbMask.LeftLeg : PinnedLimbMask.RightLeg;
                    steerIdx = k.EndsWith("_l") ? 0 : 1;
                    uiSubTab = 1; uiSec = "sculpt_ik_steer"; uiDrawer = "ik_steer";
                    camMode = LiveCamFocusMode.FeetDetail;
                    camHint = k.EndsWith("_l") ? "left" : "right";
                    applied.Add(kv.Key);
                }
            }

            NotifyLiveUi(1, uiSubTab, uiSec, key, $"Live Macro Sculpt: {string.Join(", ", applied)}", openDrawer: uiDrawer, ikSteerLimbIdx: steerIdx);
            FocusLiveCamera(key, camMode, -1, camHint, null, 0.36f);

            Vector3 startSteer = ikSteerTarget.HasValue ? pins.GetLimbSteerOffsetCm(actor, ikSteerLimb) : Vector3.zero;
            float startRoll = footRollTarget.HasValue ? pins.GetFootRollDeg(key, footRollLimb) : 0f;

            float dur = (liveOn || zoomOn) ? GetLiveGlideSec() : 0f;
            float elapsed = 0f;
            int guard = 0;

            while (true)
            {
                float rawT = dur > 0.001f ? Mathf.Clamp01(elapsed / dur) : 1f;
                float u = rawT * rawT * (3f - 2f * rawT);

                ApplyInterpolatedMacroUiSnapshot(m, startM, targetM, u);
                if (!ikSteerTarget.HasValue && !footRollTarget.HasValue)
                    sculptor.ApplyMacros(actor, pins.HasActivePinsForActor(key), out _);

                if (ikSteerTarget.HasValue)
                    pins.SteerLimbWorldOffsetCm(actor, ikSteerLimb, Vector3.Lerp(startSteer, ikSteerTarget.Value, u), out _);
                if (footRollTarget.HasValue)
                    pins.SetFootRollDeg(actor, footRollLimb, Mathf.Lerp(startRoll, footRollTarget.Value, u), out _);

                if (rawT >= 1f || ++guard > 150) break;
                yield return null;
                elapsed += Mathf.Min(Time.unscaledDeltaTime, 0.05f);
            }

            if (PoseAliveStudio.Plugin.Life != null && PoseAliveStudio.Plugin.Life.MasterEnabled &&
                !(PoseAliveStudio.Plugin.Motion != null && PoseAliveStudio.Plugin.Motion.IsPlaying))
            {
                PoseAliveStudio.Plugin.Life.RefreshAnchorForActor(actor);
            }

            SpatialWorldService.InvalidateCache();
            onDone?.Invoke(new Dictionary<string, object>
            {
                { "ok", applied.Count > 0 },
                { "actorKey", key },
                { "appliedMacros", applied },
                { "liveUiSection", uiSec },
                { "cameraFocus", camMode.ToString() }
            });
        }

        // ---- Universal Live UI Driver Coroutine (drives EVERY button, toggle, drawer & 98 sliders slowly!) ----
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static System.Collections.IEnumerator ExecuteUniversalUiCommandCoroutine(
            SceneActorEntry actor,
            string rawCmd,
            bool liveOn,
            bool zoomOn,
            Action<Dictionary<string, object>> onDone)
        {
            var win = PoseAliveStudio.Plugin.Window;
            if (win == null)
            {
                onDone?.Invoke(new Dictionary<string, object> { { "ok", false }, { "error", "PoseAlive MainWindow not initialized." } });
                yield break;
            }

            string trimmed = (rawCmd ?? string.Empty).Trim();
            int actorKey = actor != null ? actor.ObjectKey : -1;

            // Smooth slider glide syntax: ui:slider:<sliderId>:<targetValue>
            if (trimmed.StartsWith("slider:", StringComparison.OrdinalIgnoreCase))
            {
                string[] sp = trimmed.Split(':');
                if (sp.Length < 3 || !float.TryParse(sp[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float targetVal))
                {
                    onDone?.Invoke(new Dictionary<string, object> { { "ok", false }, { "error", "Usage: preset='ui:slider:<sliderId>:<floatValue>'" } });
                    yield break;
                }
                string sliderId = sp[1].Trim();
                if (!win.TryGetLiveSliderMeta(sliderId, actor, out float startVal, out string camModeStr, out string camHint))
                {
                    onDone?.Invoke(new Dictionary<string, object> { { "ok", false }, { "error", $"Slider '{sliderId}' not found or has no active target." } });
                    yield break;
                }

                // Focus UI section & auto-zoom camera BEFORE gliding the slider
                win.SetLiveSliderValue(sliderId, actor, startVal, focusUi: true);
                if (zoomOn && Enum.TryParse<LiveCamFocusMode>(camModeStr, true, out var cm))
                    FocusLiveCamera(actorKey, cm, -1, camHint, null, 0.55f);

                float dur = (liveOn || zoomOn) ? GetLiveGlideSec() : 0f;
                float elapsed = 0f;
                int guard = 0;
                while (true)
                {
                    float rawT = dur > 0.001f ? Mathf.Clamp01(elapsed / dur) : 1f;
                    float u = rawT * rawT * (3f - 2f * rawT);
                    float v = Mathf.Lerp(startVal, targetVal, u);
                    win.SetLiveSliderValue(sliderId, actor, v, focusUi: false);
                    if (rawT >= 1f || ++guard > 150) break;
                    yield return null;
                    elapsed += Mathf.Min(Time.unscaledDeltaTime, 0.05f);
                }
                bool setOk = win.SetLiveSliderValue(sliderId, actor, targetVal, focusUi: true);
                float finalVal = win.TryGetLiveSliderMeta(sliderId, actor, out float clampedVal, out _, out _)
                    ? clampedVal
                    : targetVal;

                if (liveOn || zoomOn)
                    yield return WaitForLiveShowcaseGlide(GetLivePostHoldSec());

                SpatialWorldService.InvalidateCache();
                onDone?.Invoke(new Dictionary<string, object>
                {
                    { "ok", setOk },
                    { "actorKey", actorKey },
                    { "sliderId", sliderId },
                    { "startValue", Math.Round(startVal, 3) },
                    { "finalValue", Math.Round(finalVal, 3) },
                    { "cameraFocus", camModeStr }
                });
                yield break;
            }

            // Button / toggle / drawer / tab / stepper command syntax: ui:<group>:<action>[:<arg1>...]
            bool ok = win.ExecuteLiveUiCommand(trimmed, actor, out string status, out string cmdCamStr, out string cmdCamHint);
            if (ok && zoomOn && !string.Equals(cmdCamStr, "None", StringComparison.OrdinalIgnoreCase) &&
                Enum.TryParse<LiveCamFocusMode>(cmdCamStr, true, out var cmdCamMode))
            {
                FocusLiveCamera(actorKey, cmdCamMode, -1, cmdCamHint, null, 0.55f);
            }

            if (liveOn || zoomOn)
                yield return WaitForLiveShowcaseGlide(GetLivePostHoldSec());

            SpatialWorldService.InvalidateCache();
            onDone?.Invoke(new Dictionary<string, object>
            {
                { "ok", ok },
                { "actorKey", actorKey },
                { "command", trimmed },
                { "status", status },
                { "cameraFocus", cmdCamStr }
            });
        }
    }
}
