using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using AutomaticStudio.Controllers;
using AutomaticStudio.Core;
using AutomaticStudio.Data;
using AutomaticStudio.Scanners;
using Studio;
using UnityEngine;

namespace HS2_Studio_MCP
{
    internal static class AutomaticStudioAdapter
    {
        private static bool EnsureAvailable(out Dictionary<string, object> err)
        {
            err = null;
            if (Plugin.Ecosystem == null || !Plugin.Ecosystem.HasAutomaticStudio)
            {
                err = new Dictionary<string, object> { { "ok", false }, { "error", "AutomaticStudio plugin is not loaded." } };
                return false;
            }
            if (!IsPluginReady())
            {
                err = new Dictionary<string, object> { { "ok", false }, { "error", "AutomaticStudio is not initialized yet." } };
                return false;
            }
            return true;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool IsPluginReady() =>
            AutomaticStudio.Plugin.Instance != null && AutomaticStudio.Plugin.Scanner != null;

        private static OCIChar ResolveChar(int objectKey, out string err)
        {
            err = null;
            var studio = global::Studio.Studio.Instance;
            if (studio == null || !studio.dicObjectCtrl.TryGetValue(objectKey, out var oci) || !(oci is OCIChar c) || !StudioReflect.IsValidObject(objectKey, oci))
            {
                err = $"Character #{objectKey} not found in Studio.";
                return null;
            }
            return c;
        }

        // ---- 1. Search Animations ----
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static Dictionary<string, object> SearchAnimations(string query, string groupFilter, int limit)
        {
            if (!EnsureAvailable(out var err)) return err;
            var scanner = AutomaticStudio.Plugin.Scanner;
            if (scanner.Animations.Count == 0) scanner.ScanAnimations();

            string q = (query ?? "").Trim();
            string g = (groupFilter ?? "").Trim();
            int cap = Math.Max(1, Math.Min(200, limit <= 0 ? 40 : limit));

            var matches = new List<object>();
            int totalMatched = 0;
            for (int i = 0; i < scanner.Animations.Count; i++)
            {
                var a = scanner.Animations[i];
                if (!string.IsNullOrEmpty(g) &&
                    !string.Equals(g, "All Groups", StringComparison.OrdinalIgnoreCase) &&
                    (a.GroupName == null || a.GroupName.IndexOf(g, StringComparison.OrdinalIgnoreCase) < 0))
                    continue;

                if (!string.IsNullOrEmpty(q))
                {
                    bool hit = (a.Name != null && a.Name.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0) ||
                               (a.CategoryName != null && a.CategoryName.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0) ||
                               (a.GroupName != null && a.GroupName.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0) ||
                               (a.Source != null && a.Source.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0) ||
                               string.Equals(a.StableKey, q, StringComparison.OrdinalIgnoreCase);
                    if (!hit) continue;
                }

                totalMatched++;
                if (matches.Count < cap)
                {
                    var cached = AnimationLengthCache.Get(a.StableKey);
                    matches.Add(new Dictionary<string, object>
                    {
                        { "stableKey", a.StableKey },
                        { "group", a.Group },
                        { "category", a.Category },
                        { "no", a.No },
                        { "groupName", a.GroupName },
                        { "categoryName", a.CategoryName },
                        { "name", a.Name },
                        { "source", a.Source },
                        { "durationSec", cached != null ? Math.Round(cached.Length, 3) : -1.0 }
                    });
                }
            }

            return new Dictionary<string, object>
            {
                { "ok", true },
                { "totalAnimations", scanner.Animations.Count },
                { "totalMatched", totalMatched },
                { "groups", scanner.AnimationGroups },
                { "animations", matches }
            };
        }

        // ---- 2. Play Animation ----
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static Dictionary<string, object> PlayAnimation(Dictionary<string, object> req)
        {
            if (!EnsureAvailable(out var err)) return err;
            int key = StudioReflect.GetInt(req, "objectKey", -1);
            var chara = ResolveChar(key, out string cErr);
            if (chara == null) return new Dictionary<string, object> { { "ok", false }, { "error", cErr } };

            var scanner = AutomaticStudio.Plugin.Scanner;
            if (scanner.Animations.Count == 0) scanner.ScanAnimations();

            string stableKey = StudioReflect.GetString(req, "stableKey", "").Trim();
            int group = StudioReflect.GetInt(req, "group", -1);
            int cat = StudioReflect.GetInt(req, "category", -1);
            int no = StudioReflect.GetInt(req, "no", -1);
            float speed = Mathf.Clamp(StudioReflect.GetFloat(req, "speed", 1.0f), 0.0f, 5.0f);
            bool forceLoop = StudioReflect.GetBool(req, "forceLoop", true);

            AnimationEntry entry = null;
            if (!string.IsNullOrEmpty(stableKey))
                entry = scanner.Animations.FirstOrDefault(a => string.Equals(a.StableKey, stableKey, StringComparison.OrdinalIgnoreCase));
            if (entry == null && group >= 0 && cat >= 0 && no >= 0)
                entry = scanner.Animations.FirstOrDefault(a => a.Group == group && a.Category == cat && a.No == no)
                        ?? new AnimationEntry { StableKey = $"b:{group}:{cat}:{no}", Group = group, Category = cat, No = no, Name = $"Anim {group}/{cat}/{no}" };

            if (entry == null)
                return new Dictionary<string, object> { { "ok", false }, { "error", "Provide a valid stableKey or (group, category, no) from studio_search_animations." } };

            ActorArbitrator.ClaimBodyForAutomaticStudio(key, isAnimClip: true, $"play_animation:{entry.Name}");
            bool ok = AutomaticStudio.Plugin.Animations.PlayAnimation(chara, entry, speed, forceLoop, out var measured, out string status);

            return new Dictionary<string, object>
            {
                { "ok", ok },
                { "objectKey", key },
                { "animation", entry.Name },
                { "stableKey", entry.StableKey },
                { "speed", speed },
                { "forceLoop", forceLoop },
                { "durationSec", measured != null ? Math.Round(measured.Length, 3) : -1.0 },
                { "status", status }
            };
        }

        // ---- 3. Search Poses ----
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static Dictionary<string, object> SearchPoses(string query, string folderFilter, int limit)
        {
            if (!EnsureAvailable(out var err)) return err;
            var scanner = AutomaticStudio.Plugin.Scanner;
            if (scanner.Poses.Count == 0) scanner.ScanPoses();

            string q = (query ?? "").Trim();
            string fl = (folderFilter ?? "").Trim();
            int cap = Math.Max(1, Math.Min(200, limit <= 0 ? 40 : limit));

            var matches = new List<object>();
            int totalMatched = 0;
            for (int i = 0; i < scanner.Poses.Count; i++)
            {
                var p = scanner.Poses[i];
                if (!string.IsNullOrEmpty(fl) &&
                    !string.Equals(fl, "All Folders", StringComparison.OrdinalIgnoreCase) &&
                    (p.Folder == null || p.Folder.IndexOf(fl, StringComparison.OrdinalIgnoreCase) < 0))
                    continue;
                if (!string.IsNullOrEmpty(q))
                {
                    bool hit = (p.Name != null && p.Name.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0) ||
                               (p.Folder != null && p.Folder.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0) ||
                               (p.FilePath != null && p.FilePath.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0);
                    if (!hit) continue;
                }
                totalMatched++;
                if (matches.Count < cap)
                {
                    matches.Add(new Dictionary<string, object>
                    {
                        { "name", p.Name },
                        { "folder", p.Folder },
                        { "sex", p.Sex == 0 ? "male" : "female" },
                        { "filePath", p.FilePath }
                    });
                }
            }

            return new Dictionary<string, object>
            {
                { "ok", true },
                { "totalPoses", scanner.Poses.Count },
                { "totalMatched", totalMatched },
                { "folders", scanner.PoseFolders },
                { "poses", matches }
            };
        }

        // ---- 4. Apply Pose ----
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static Dictionary<string, object> ApplyPose(Dictionary<string, object> req)
        {
            if (!EnsureAvailable(out var err)) return err;
            int key = StudioReflect.GetInt(req, "objectKey", -1);
            var chara = ResolveChar(key, out string cErr);
            if (chara == null) return new Dictionary<string, object> { { "ok", false }, { "error", cErr } };

            bool undo = StudioReflect.GetBool(req, "undo", false);
            if (undo)
            {
                bool uOk = AutomaticStudio.Plugin.Poses.UndoPose(chara, out string uStatus);
                SpatialWorldService.InvalidateCache();
                return new Dictionary<string, object> { { "ok", uOk }, { "objectKey", key }, { "status", uStatus } };
            }

            string posePath = StudioReflect.GetString(req, "filePath", "").Trim();
            if (string.IsNullOrEmpty(posePath))
                return new Dictionary<string, object> { { "ok", false }, { "error", "Provide filePath from studio_search_poses (or undo=true)." } };

            ActorArbitrator.ClaimBodyForAutomaticStudio(key, isAnimClip: false, $"apply_pose:{System.IO.Path.GetFileNameWithoutExtension(posePath)}");
            bool ok = AutomaticStudio.Plugin.Poses.ApplyPose(chara, posePath, out string status);
            SpatialWorldService.InvalidateCache();
            return new Dictionary<string, object>
            {
                { "ok", ok },
                { "objectKey", key },
                { "filePath", posePath },
                { "status", status }
            };
        }

        // ---- 5. Set Persistent Expression & Hand Gestures ----
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static Dictionary<string, object> SetExpression(Dictionary<string, object> req)
        {
            if (!EnsureAvailable(out var err)) return err;
            int key = StudioReflect.GetInt(req, "objectKey", -1);
            var chara = ResolveChar(key, out string cErr);
            if (chara == null) return new Dictionary<string, object> { { "ok", false }, { "error", cErr } };

            var expr = AutomaticStudio.Plugin.Expressions;
            var st = expr.GetOrCreateState(key, chara);

            if (StudioReflect.GetBool(req, "clearOverrides", false))
                expr.ClearOverrides(st);

            int browPtn = StudioReflect.GetInt(req, "eyebrowPattern", -1);
            int eyesPtn = StudioReflect.GetInt(req, "eyesPattern", -1);
            int mouthPtn = StudioReflect.GetInt(req, "mouthPattern", -1);
            if (browPtn >= 0) st.EyebrowPtn = browPtn;
            if (eyesPtn >= 0) st.EyesPtn = eyesPtn;
            if (mouthPtn >= 0) st.MouthPtn = mouthPtn;

            if (req.ContainsKey("eyebrowOpen")) st.EyebrowOpen = Mathf.Clamp01(StudioReflect.GetFloat(req, "eyebrowOpen", st.EyebrowOpen));
            if (req.ContainsKey("eyesOpen")) st.EyesOpen = Mathf.Clamp01(StudioReflect.GetFloat(req, "eyesOpen", st.EyesOpen));
            if (req.ContainsKey("mouthOpen")) st.MouthOpen = Mathf.Clamp01(StudioReflect.GetFloat(req, "mouthOpen", st.MouthOpen));
            if (req.ContainsKey("blink")) st.Blink = StudioReflect.GetBool(req, "blink", st.Blink);

            if (req.TryGetValue("blendshapes", out var bsRaw) && bsRaw is Dictionary<string, object> bsMap)
            {
                foreach (var kv in bsMap)
                {
                    try { st.Overrides[kv.Key] = Mathf.Clamp(Convert.ToSingle(kv.Value), 0f, 200f); } catch { }
                }
            }

            ActorArbitrator.ClaimFaceForAutomaticStudio(key, "set_expression");
            expr.ApplyNativeFace(st);

            int lh = StudioReflect.GetInt(req, "leftHandPattern", -1);
            int rh = StudioReflect.GetInt(req, "rightHandPattern", -1);
            if (lh >= 0 || rh >= 0)
            {
                if (lh >= 0) st.LeftHandPtn = lh;
                if (rh >= 0) st.RightHandPtn = rh;
                expr.ApplyHandGestures(st);
            }

            expr.GetPatternCounts(chara, out int maxB, out int maxE, out int maxM);
            return new Dictionary<string, object>
            {
                { "ok", true },
                { "objectKey", key },
                { "eyebrowPattern", st.EyebrowPtn }, { "eyesPattern", st.EyesPtn }, { "mouthPattern", st.MouthPtn },
                { "eyebrowOpen", Math.Round(st.EyebrowOpen, 3) }, { "eyesOpen", Math.Round(st.EyesOpen, 3) }, { "mouthOpen", Math.Round(st.MouthOpen, 3) },
                { "blink", st.Blink },
                { "leftHandPattern", st.LeftHandPtn }, { "rightHandPattern", st.RightHandPtn },
                { "overrideCount", st.Overrides.Count },
                { "maxPatterns", new Dictionary<string, object> { { "eyebrows", maxB }, { "eyes", maxE }, { "mouth", maxM } } }
            };
        }

        // ---- 6. Lighting Auto-Rigs & Individual Studio Lights ----
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static Dictionary<string, object> ApplyLightingRig(Dictionary<string, object> req)
        {
            if (!EnsureAvailable(out var err)) return err;
            var lighting = AutomaticStudio.Plugin.Lighting;
            var studio = global::Studio.Studio.Instance;
            string mode = StudioReflect.GetString(req, "mode", "auto_rig").Trim().ToLowerInvariant();

            if (mode == "spawn_light")
            {
                int lightKind = StudioReflect.GetInt(req, "lightKind", 2); // 0=Directional, 1=Point, 2=Spot
                var before = new HashSet<int>(studio.dicObjectCtrl.Keys);
                var oci = lighting.SpawnLight(lightKind);
                if (oci == null) return new Dictionary<string, object> { { "ok", false }, { "error", "Failed to spawn light." } };

                int newKey = -1;
                foreach (var kv in studio.dicObjectCtrl)
                    if (!before.Contains(kv.Key) && ReferenceEquals(kv.Value, oci)) { newKey = kv.Key; break; }

                if (StudioReflect.TryGetVector3(req, "pos", out var pos))
                {
                    Vector3 rot = StudioReflect.TryGetVector3(req, "rot", out var r) ? r : Vector3.zero;
                    lighting.SetTransform(oci, pos, rot);
                }

                int aimKey = StudioReflect.GetInt(req, "aimAtActorKey", -1);
                if (aimKey >= 0 && studio.dicObjectCtrl.TryGetValue(aimKey, out var tOci) && tOci is OCIChar tChar)
                {
                    // Aim cleanly at character's head/chest height in HS2 units
                    float hUnits = SpatialWorldService.MeasureCharacterHeight(tChar);
                    lighting.AimAtCharacter(oci, tChar, hUnits * 0.85f);
                }

                Color col = StudioReflect.TryParseColor(req.ContainsKey("colorHex") ? req["colorHex"] : null, out var c) ? c : Color.white;
                lighting.SetLightProperties(
                    oci,
                    StudioReflect.GetBool(req, "enabled", true),
                    col,
                    StudioReflect.GetFloat(req, "intensity", 1.25f),
                    StudioReflect.GetFloat(req, "range", 60f),
                    StudioReflect.GetFloat(req, "spotAngle", 50f));

                AutomaticStudio.Plugin.Scanner.RefreshSceneObjects();
                return new Dictionary<string, object> { { "ok", true }, { "mode", "spawn_light" }, { "objectKey", newKey } };
            }

            if (mode == "set_light")
            {
                int lKey = StudioReflect.GetInt(req, "lightKey", -1);
                if (!studio.dicObjectCtrl.TryGetValue(lKey, out var oci) || !(oci is OCILight lOci))
                    return new Dictionary<string, object> { { "ok", false }, { "error", $"Light #{lKey} not found." } };

                var cur = lighting.CaptureLight(lOci);
                Vector3 pos = StudioReflect.TryGetVector3(req, "pos", out var p) ? p : cur.Pos;
                Vector3 rot = StudioReflect.TryGetVector3(req, "rot", out var r) ? r : cur.Rot;
                lighting.SetTransform(lOci, pos, rot);

                int aimKey = StudioReflect.GetInt(req, "aimAtActorKey", -1);
                if (aimKey >= 0 && studio.dicObjectCtrl.TryGetValue(aimKey, out var tOci) && tOci is OCIChar tChar)
                {
                    float hUnits = SpatialWorldService.MeasureCharacterHeight(tChar);
                    lighting.AimAtCharacter(lOci, tChar, hUnits * 0.85f);
                }

                Color col = StudioReflect.TryParseColor(req.ContainsKey("colorHex") ? req["colorHex"] : null, out var c) ? c : cur.Color;
                lighting.SetLightProperties(
                    lOci,
                    req.ContainsKey("enabled") ? StudioReflect.GetBool(req, "enabled", cur.Enabled) : cur.Enabled,
                    col,
                    req.ContainsKey("intensity") ? StudioReflect.GetFloat(req, "intensity", cur.Intensity) : cur.Intensity,
                    req.ContainsKey("range") ? StudioReflect.GetFloat(req, "range", cur.Range) : cur.Range,
                    req.ContainsKey("spotAngle") ? StudioReflect.GetFloat(req, "spotAngle", cur.SpotAngle) : cur.SpotAngle);

                return new Dictionary<string, object> { { "ok", true }, { "mode", "set_light" }, { "objectKey", lKey } };
            }

            // Default: auto_rig preset scaled properly to HS2 Studio character height!
            string preset = StudioReflect.GetString(req, "preset", "3-Point Studio").Trim();
            int targetKey = StudioReflect.GetInt(req, "targetActorKey", -1);
            OCIChar targetChar = targetKey >= 0 ? ResolveChar(targetKey, out _) : null;
            if (targetChar == null)
            {
                foreach (var kv in studio.dicObjectCtrl)
                    if (kv.Value is OCIChar c && StudioReflect.IsValidObject(kv.Key, kv.Value)) { targetChar = c; targetKey = kv.Key; break; }
            }

            int existingLightCount = 0;
            foreach (var kv in studio.dicObjectCtrl)
                if (kv.Value is OCILight) existingLightCount++;

            // v0.4.5: Prevent overexposed blown-out indoor walls on pre-lit maps (>= 10 built-in map lights)!
            float reqScale = StudioReflect.GetFloat(req, "intensityScale", -1f);
            bool autoAttenuated = reqScale < 0f && existingLightCount >= 10;
            float effScale = reqScale >= 0f ? Mathf.Clamp(reqScale, 0.05f, 3.0f) : (autoAttenuated ? 0.42f : 1.0f);

            var beforeKeys = new HashSet<int>(studio.dicObjectCtrl.Keys);
            lighting.ApplyAutoRig(preset, targetChar);

            // Re-scale newly spawned rig lights to HS2 Studio units (~15.5u actor height) + apply indoor exposure balance!
            var spawnedKeys = new List<object>();
            if (targetChar != null)
            {
                float hUnits = SpatialWorldService.MeasureCharacterHeight(targetChar);
                Vector3 basePos = targetChar.charInfo != null ? targetChar.charInfo.transform.position : Vector3.zero;
                Vector3 focus = basePos + Vector3.up * (hUnits * 0.85f);
                foreach (var kv in studio.dicObjectCtrl)
                {
                    if (!beforeKeys.Contains(kv.Key) && kv.Value is OCILight lOci)
                    {
                        spawnedKeys.Add(kv.Key);
                        if (lOci.guideObject != null)
                        {
                            Vector3 rawOffset = lOci.guideObject.changeAmount.pos - (basePos + Vector3.up * 1.45f);
                            lOci.guideObject.changeAmount.pos = focus + rawOffset * (hUnits / 1.65f);
                            lighting.AimAtCharacter(lOci, targetChar, hUnits * 0.85f);
                        }
                        if (lOci.light != null)
                        {
                            float typeMul = (lOci.light.type == LightType.Directional && autoAttenuated) ? 0.78f : 1.0f;
                            float scaledInt = Mathf.Clamp(lOci.light.intensity * effScale * typeMul, 0.05f, 4.0f);
                            float scaledRange = (lOci.light.type == LightType.Spot || lOci.light.type == LightType.Point)
                                ? Mathf.Max(lOci.light.range * 8f, 80f)
                                : lOci.light.range;
                            lighting.SetLightProperties(lOci, lOci.light.enabled, lOci.light.color, scaledInt, scaledRange, lOci.light.spotAngle);
                        }
                    }
                }
            }
            else
            {
                foreach (var kv in studio.dicObjectCtrl)
                    if (!beforeKeys.Contains(kv.Key) && kv.Value is OCILight lOci)
                    {
                        spawnedKeys.Add(kv.Key);
                        if (lOci.light != null && Math.Abs(effScale - 1.0f) > 0.01f)
                            lighting.SetLightProperties(lOci, lOci.light.enabled, lOci.light.color, lOci.light.intensity * effScale, lOci.light.range, lOci.light.spotAngle);
                    }
            }

            AutomaticStudio.Plugin.Scanner.RefreshSceneObjects();
            return new Dictionary<string, object>
            {
                { "ok", true },
                { "mode", "auto_rig" },
                { "preset", preset },
                { "targetActorKey", targetKey },
                { "existingLightCount", existingLightCount },
                { "intensityScaleApplied", Math.Round(effScale, 2) },
                { "autoAttenuatedForPreLitMap", autoAttenuated },
                { "spawnedLightKeys", spawnedKeys }
            };
        }

        // ---- 7. Environment (Ambient, Fog, Shadows) ----
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static Dictionary<string, object> SetEnvironment(Dictionary<string, object> req)
        {
            if (!EnsureAvailable(out var err)) return err;
            var lighting = AutomaticStudio.Plugin.Lighting;

            if (StudioReflect.GetBool(req, "reset", false))
            {
                lighting.ResetToStudioDefaultEnvironment();
                var snap = lighting.CaptureEnvironment();
                return new Dictionary<string, object>
                {
                    { "ok", true },
                    { "reset", true },
                    { "ambientHex", "#" + ColorUtility.ToHtmlStringRGBA(snap.AmbientColor) },
                    { "ambientIntensity", Math.Round(snap.AmbientIntensity, 3) },
                    { "fogEnabled", snap.EnableFog }
                };
            }

            var cur = lighting.CaptureEnvironment();
            Color amb = StudioReflect.TryParseColor(req.ContainsKey("ambientColorHex") ? req["ambientColorHex"] : null, out var ac) ? ac : cur.AmbientColor;
            float ambInt = req.ContainsKey("ambientIntensity") ? StudioReflect.GetFloat(req, "ambientIntensity", cur.AmbientIntensity) : cur.AmbientIntensity;
            bool fogOn = req.ContainsKey("fogEnabled") ? StudioReflect.GetBool(req, "fogEnabled", cur.EnableFog) : cur.EnableFog;
            Color fogCol = StudioReflect.TryParseColor(req.ContainsKey("fogColorHex") ? req["fogColorHex"] : null, out var fc) ? fc : cur.FogColor;
            float fogDens = req.ContainsKey("fogDensity") ? StudioReflect.GetFloat(req, "fogDensity", cur.FogDensity) : cur.FogDensity;
            float shadowDist = req.ContainsKey("shadowDistance") ? StudioReflect.GetFloat(req, "shadowDistance", cur.ShadowDistance) : cur.ShadowDistance;

            lighting.ApplyEnvironment(amb, ambInt, fogOn, fogCol, fogDens, shadowDist);
            return new Dictionary<string, object>
            {
                { "ok", true },
                { "ambientHex", "#" + ColorUtility.ToHtmlStringRGBA(amb) },
                { "ambientIntensity", Math.Round(ambInt, 3) },
                { "fogEnabled", fogOn },
                { "fogHex", "#" + ColorUtility.ToHtmlStringRGBA(fogCol) },
                { "fogDensity", Math.Round(fogDens, 5) },
                { "shadowDistance", Math.Round(shadowDist, 1) }
            };
        }

        // ---- 8. Build Multi-Lane Sequence Project ----
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static Dictionary<string, object> BuildSequence(Dictionary<string, object> req)
        {
            if (!EnsureAvailable(out var err)) return err;
            var scanner = AutomaticStudio.Plugin.Scanner;
            scanner.RefreshAll();

            var proj = new SequenceProject
            {
                Name = StudioReflect.GetString(req, "name", "MCP_Sequence"),
                PlaybackSpeed = Mathf.Clamp(StudioReflect.GetFloat(req, "playbackSpeed", 1.0f), 0.1f, 5.0f),
                Loop = StudioReflect.GetBool(req, "loop", true)
            };

            int totalActions = 0;
            if (req.TryGetValue("characterLanes", out var lanesRaw) && lanesRaw is IList laneList)
            {
                for (int i = 0; i < laneList.Count; i++)
                {
                    if (!(laneList[i] is Dictionary<string, object> ld)) continue;
                    int objKey = StudioReflect.GetInt(ld, "objectKey", -1);
                    var lane = new ActionLane
                    {
                        Name = StudioReflect.GetString(ld, "name", $"Actor #{objKey}"),
                        IsGlobal = false,
                        TargetObjectKey = objKey
                    };

                    if (ld.TryGetValue("actions", out var actsRaw) && actsRaw is IList actList)
                    {
                        for (int j = 0; j < actList.Count; j++)
                        {
                            if (!(actList[j] is Dictionary<string, object> ad)) continue;
                            var sa = ParseSequenceAction(ad, scanner);
                            if (sa != null) { lane.Actions.Add(sa); totalActions++; }
                        }
                    }

                    if (lane.Actions.Count > 0)
                    {
                        proj.CharacterLanes.Add(lane);
                        ActorArbitrator.ClaimBodyForAutomaticStudio(objKey, isAnimClip: true, $"sequence:{proj.Name}");
                    }
                }
            }

            AutomaticStudio.Plugin.LoadProject(proj, autoBindScene: false, statusMsg: $"MCP loaded '{proj.Name}' ({totalActions} actions)");
            float dur = AutomaticStudio.Plugin.Player.RecalculateTotalDuration();

            if (StudioReflect.GetBool(req, "autoPlay", false))
                AutomaticStudio.Plugin.Player.Play();

            return new Dictionary<string, object>
            {
                { "ok", true },
                { "name", proj.Name },
                { "characterLaneCount", proj.CharacterLanes.Count },
                { "totalActions", totalActions },
                { "totalDurationSec", Math.Round(dur, 3) },
                { "isPlaying", AutomaticStudio.Plugin.Player.IsPlaying }
            };
        }

        private static SequenceAction ParseSequenceAction(Dictionary<string, object> d, StudioScanner scanner)
        {
            string typeStr = StudioReflect.GetString(d, "type", "Wait").Trim().ToLowerInvariant();
            ActionType at = ActionType.Wait;
            if (typeStr == "animation" || typeStr == "anim") at = ActionType.Animation;
            else if (typeStr == "pose") at = ActionType.Pose;
            else if (typeStr == "expression" || typeStr == "expr") at = ActionType.Expression;
            else if (typeStr == "gesture") at = ActionType.Gesture;
            else if (typeStr == "wait") at = ActionType.Wait;

            string dmStr = StudioReflect.GetString(d, "durationMode", "custom").Trim().ToLowerInvariant();
            DurationMode dm = DurationMode.CustomDuration;
            if (dmStr == "auto" || dmStr == "autofromanimation") dm = DurationMode.AutoFromAnimation;
            else if (dmStr == "instant" || dmStr == "instantapply") dm = DurationMode.InstantApply;
            else if (dmStr == "hold" || dmStr == "holduntilnext") dm = DurationMode.HoldUntilNext;

            var act = new SequenceAction
            {
                Type = at,
                DisplayName = StudioReflect.GetString(d, "label", at.ToString()),
                DurationMode = dm,
                DurationSeconds = Mathf.Max(0.05f, StudioReflect.GetFloat(d, "durationSec", 3.0f))
            };

            if (at == ActionType.Animation)
            {
                string sk = StudioReflect.GetString(d, "stableKey", "").Trim();
                act.AnimationKey = sk;
                act.AnimGroup = StudioReflect.GetInt(d, "group", 0);
                act.AnimCategory = StudioReflect.GetInt(d, "category", 0);
                act.AnimNo = StudioReflect.GetInt(d, "no", 0);
                if (!string.IsNullOrEmpty(sk))
                {
                    var found = scanner.Animations.FirstOrDefault(a => string.Equals(a.StableKey, sk, StringComparison.OrdinalIgnoreCase));
                    if (found != null)
                    {
                        act.AnimGroup = found.Group;
                        act.AnimCategory = found.Category;
                        act.AnimNo = found.No;
                        if (string.IsNullOrEmpty(act.DisplayName) || act.DisplayName == "Animation") act.DisplayName = found.Name;
                    }
                }
                act.AnimSpeed = Mathf.Clamp(StudioReflect.GetFloat(d, "speed", 1.0f), 0.1f, 5.0f);
                act.AnimForceLoop = StudioReflect.GetBool(d, "forceLoop", false);
            }
            else if (at == ActionType.Pose)
            {
                act.PoseFilePath = StudioReflect.GetString(d, "filePath", "");
            }
            else if (at == ActionType.Expression)
            {
                act.EyebrowPattern = StudioReflect.GetInt(d, "eyebrowPattern", -1);
                act.EyesPattern = StudioReflect.GetInt(d, "eyesPattern", -1);
                act.MouthPattern = StudioReflect.GetInt(d, "mouthPattern", -1);
                act.EyebrowOpenMax = StudioReflect.GetFloat(d, "eyebrowOpen", 1.0f);
                act.EyesOpenMax = StudioReflect.GetFloat(d, "eyesOpen", 1.0f);
                act.MouthOpenMax = StudioReflect.GetFloat(d, "mouthOpen", 0.0f);
                act.BlinkEnabled = StudioReflect.GetBool(d, "blink", true);
            }
            else if (at == ActionType.Gesture)
            {
                act.LeftHandPattern = StudioReflect.GetInt(d, "leftHandPattern", -1);
                act.RightHandPattern = StudioReflect.GetInt(d, "rightHandPattern", -1);
            }
            return act;
        }

        // ---- 9. Sequence Playback, Scrubbing & Timeline 1.5.6 Baking ----
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static Dictionary<string, object> ControlSequence(Dictionary<string, object> req)
        {
            if (!EnsureAvailable(out var err)) return err;
            var player = AutomaticStudio.Plugin.Player;
            var proj = AutomaticStudio.Plugin.CurrentProject;
            string cmd = StudioReflect.GetString(req, "command", "status").Trim().ToLowerInvariant();
            string statusMsg = "";
            bool ok = true;

            switch (cmd)
            {
                case "play":
                    player.Play();
                    statusMsg = "Playing AutomaticStudio sequence.";
                    break;
                case "pause":
                    player.Pause();
                    statusMsg = "Paused AutomaticStudio sequence.";
                    break;
                case "stop":
                    player.Stop();
                    statusMsg = "Stopped AutomaticStudio sequence.";
                    break;
                case "scrub":
                    float t = StudioReflect.GetFloat(req, "timeSec", 0f);
                    player.Scrub(t);
                    statusMsg = $"Scrubbed sequence to {t:F2}s.";
                    break;
                case "bake_timeline":
                    TimelineBridge.TryRegister();
                    ok = TimelineBridge.BakeToTimeline(proj, player, out statusMsg);
                    break;
                case "remove_timeline":
                    ok = TimelineBridge.RemoveFromTimeline(out statusMsg);
                    break;
                default:
                    statusMsg = player.LastTransitionNote;
                    break;
            }

            return new Dictionary<string, object>
            {
                { "ok", ok },
                { "command", cmd },
                { "status", statusMsg },
                { "projectName", proj != null ? proj.Name : "" },
                { "isPlaying", player.IsPlaying },
                { "isPaused", player.IsPaused },
                { "currentTimeSec", Math.Round(player.CurrentTime, 3) },
                { "totalDurationSec", Math.Round(player.TotalDuration, 3) },
                { "timelineAvailable", TimelineBridge.IsAvailable },
                { "hasBakedTimelineTrack", TimelineBridge.HasBakedTrack }
            };
        }
    }
}
