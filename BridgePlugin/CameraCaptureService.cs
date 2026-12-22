using System;
using System.Collections;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Studio;
using UnityEngine;

namespace HS2_Studio_MCP
{
    internal sealed class SolvedShotPose
    {
        public bool Ok;
        public string Error = "";
        public Vector3 CamPos;
        public Vector3 CamTarget;
        public float RequestedFov = 32f;
        public float Fov = 32f;
        public float RollDeg = 0f;
        public string ShotType = "medium";
        public float IdealDistance = 20f;
        public float ActualDistance = 20f;
        public float FinalAzimuthDeg = 0f;
        public int LineOfActionSide = 1;
        public bool OcclusionAdjusted = false;
        public string OcclusionNote = "clear";
        public Vector3 SubjectFront = Vector3.forward;
        public Vector3 SubjectAnchor = Vector3.zero;
        public HashSet<int> TargetIgnoreKeys = new HashSet<int>();
        public List<Vector3> SubjectProbePoints = new List<Vector3>();
    }

    internal enum LiveCamFocusMode
    {
        FullBody,
        FaceDetail,
        HandDetail,
        FeetDetail,
        TorsoDetail,
        ContactPoint,
        PropFull
    }

    internal static class CameraCaptureService
    {
        public const float MaxIndoorCompensatedFov = 56.0f;

        public static Dictionary<string, object> GetCameraState()
        {
            var cam = Camera.main;
            var studio = global::Studio.Studio.Instance;
            var camCtrl = studio != null ? StudioReflect.GetMemberRaw(studio, "cameraCtrl") : null;
            var camData = camCtrl != null ? StudioReflect.GetMemberRaw(camCtrl, "cameraData") : null;

            Vector3 camPos = cam != null ? cam.transform.position : Vector3.zero;
            Vector3 camFwd = cam != null ? cam.transform.forward : Vector3.forward;
            Vector3 camEuler = cam != null ? cam.transform.eulerAngles : Vector3.zero;
            float fov = cam != null ? cam.fieldOfView : 35f;
            float aspect = cam != null ? cam.aspect : (16f / 9f);

            Vector3 target = camPos + camFwd * 20.0f;
            float dist = 20.0f;
            if (camData != null)
            {
                target = StudioReflect.GetMember<Vector3>(camData, "pos", target);
                Vector3 dVec = StudioReflect.GetMember<Vector3>(camData, "distance", new Vector3(0f, 0f, -20f));
                dist = dVec.magnitude;
                fov = StudioReflect.GetMember<float>(camData, "parse", fov);
            }

            return new Dictionary<string, object>
            {
                { "pos", StudioReflect.Vec3List(camPos, 3) },
                { "target", StudioReflect.Vec3List(target, 3) },
                { "forward", StudioReflect.Vec3List(camFwd, 4) },
                { "euler", StudioReflect.Vec3List(camEuler, 2) },
                { "distance", Math.Round(dist, 3) },
                { "fov", Math.Round(fov, 2) },
                { "aspect", Math.Round(aspect, 4) },
                { "viewport", new List<object> { Screen.width, Screen.height } }
            };
        }

        public static void ApplyCameraRaw(Vector3 pos, Vector3 target, float fov, float rollDeg)
        {
            var studio = global::Studio.Studio.Instance;
            var camCtrl = studio != null ? StudioReflect.GetMemberRaw(studio, "cameraCtrl") : null;
            var camData = camCtrl != null ? StudioReflect.GetMemberRaw(camCtrl, "cameraData") : null;
            var cam = Camera.main;

            Vector3 diff = target - pos;
            float dist = Mathf.Max(0.05f, diff.magnitude);
            Vector3 dir = diff.sqrMagnitude > 1e-6f ? (diff / dist) : Vector3.forward;
            Quaternion rot = Quaternion.LookRotation(dir, Vector3.up) * Quaternion.Euler(0f, 0f, rollDeg);
            float clampedFov = Mathf.Clamp(fov, 8f, 110f);

            if (camData != null)
            {
                StudioReflect.SetMember(camData, "pos", target);
                StudioReflect.SetMember(camData, "rotate", rot.eulerAngles);
                StudioReflect.SetMember(camData, "distance", new Vector3(0f, 0f, -dist));
                StudioReflect.SetMember(camData, "parse", clampedFov);
                StudioReflect.InvokeFirst(camCtrl, "SetCamera", camData);
            }
            if (cam != null)
            {
                cam.transform.position = pos;
                cam.transform.rotation = rot;
                cam.fieldOfView = clampedFov;
            }
        }

        public static Dictionary<string, object> SetCamera(Vector3 pos, Vector3 target, float fov, float rollDeg)
        {
            CancelLiveCameraGlide();
            ApplyCameraRaw(pos, target, fov, rollDeg);
            return new Dictionary<string, object>
            {
                { "ok", true },
                { "camera", GetCameraState() }
            };
        }

        /// <summary>
        /// Exact pinhole FOV compensation when an indoor wall forces camera distance below idealDist:
        /// widens FOV smoothly (up to 56 deg) so subjects remain cleanly framed with zero fisheye distortion.
        /// </summary>
        public static float ComputeCompensatedFov(float requestedFov, float idealDist, float actualDist, float maxFov = MaxIndoorCompensatedFov)
        {
            if (actualDist >= idealDist * 0.92f || actualDist <= 0.1f)
                return requestedFov;
            float tanHalfReq = Mathf.Tan(requestedFov * 0.5f * Mathf.Deg2Rad);
            float scale = idealDist / Mathf.Max(2.5f, actualDist);
            float compFov = 2.0f * Mathf.Atan(tanHalfReq * scale) * Mathf.Rad2Deg;
            return Mathf.Clamp(compFov, requestedFov, Mathf.Max(requestedFov, maxFov));
        }

        /// <summary>
        /// Multi-Subject + Lens-Width Visibility Probe (v0.4.2):
        /// Casts inside-out rays from center + every actor's eyes_mid (and left/right lens offsets +/-1.4u)
        /// toward candidatePos. Returns the safe clear distance along (lookTarget -> candidatePos) and
        /// whether ALL subject faces are 100% unobstructed at that distance (prevents room partition clips!).
        /// </summary>
        public static float ProbeMultiSubjectClearDistance(
            Vector3 lookTarget,
            List<Vector3> subjectPoints,
            Vector3 candidatePos,
            float idealDist,
            HashSet<int> ignoreKeys,
            out bool allFacesClear)
        {
            allFacesClear = true;
            Vector3 axis = candidatePos - lookTarget;
            float fullDist = axis.magnitude;
            if (fullDist < 0.1f) return idealDist;
            Vector3 dir = axis / fullDist;

            // 1. Center ray + +/-1.4u lateral lens-clearance rays from lookTarget
            Vector3 side = Vector3.Cross(Vector3.up, dir);
            if (side.sqrMagnitude < 1e-4f) side = Vector3.right; else side.Normalize();

            float minSafe = idealDist;
            // v0.5.0: Wider +/-2.6u peripheral lens rays + +/-1.8u vertical headroom ray prevent doorway/closet edges grazing frame corners!
            Vector3[] lensOffsets = { Vector3.zero, side * 2.6f, -side * 2.6f, Vector3.up * 1.4f };
            for (int i = 0; i < lensOffsets.Length; i++)
            {
                Vector3 cand = candidatePos + lensOffsets[i];
                var los = SpatialWorldService.CheckLineOfSight(lookTarget, cand, ignoreKeys);
                if (!StudioReflect.GetBool(los, "clear", true))
                {
                    float hd = StudioReflect.GetFloat(los, "hitDistance", idealDist * 0.4f);
                    float safe = Mathf.Max(3.5f, hd - 2.4f);
                    if (safe < minSafe) minSafe = safe;
                }
            }

            // 2. Verify EVERY actor's face (eyes_mid / head) has unobstructed sightline to the clamped camera position!
            if (subjectPoints != null && subjectPoints.Count > 0)
            {
                // Up to 2 pullback steps if a partition blocks one actor's face even when center ray was clear
                for (int iter = 0; iter < 2; iter++)
                {
                    Vector3 testCam = lookTarget + dir * minSafe;
                    bool blockedFace = false;
                    float worstFrac = 1.0f;

                    for (int p = 0; p < subjectPoints.Count; p++)
                    {
                        Vector3 facePt = subjectPoints[p];
                        var fLos = SpatialWorldService.CheckLineOfSight(facePt, testCam, ignoreKeys);
                        if (!StudioReflect.GetBool(fLos, "clear", true))
                        {
                            blockedFace = true;
                            float totalD = Mathf.Max(0.5f, Vector3.Distance(facePt, testCam));
                            float hitD = StudioReflect.GetFloat(fLos, "hitDistance", totalD * 0.5f);
                            float frac = Mathf.Clamp((hitD - 2.0f) / totalD, 0.25f, 0.92f);
                            if (frac < worstFrac) worstFrac = frac;
                        }
                    }

                    if (!blockedFace)
                    {
                        allFacesClear = true;
                        break;
                    }

                    allFacesClear = false;
                    minSafe = Mathf.Max(3.5f, minSafe * worstFrac);
                }
            }

            return minSafe;
        }

        public static SolvedShotPose ComputeShotPose(Dictionary<string, object> req)
        {
            var solved = new SolvedShotPose();
            var studio = global::Studio.Studio.Instance;
            if (studio == null)
            {
                solved.Ok = false;
                solved.Error = "Studio not loaded.";
                return solved;
            }

            var targetKeys = StudioReflect.GetIntList(req, "targetKeys");
            string shotType = StudioReflect.GetString(req, "shotType", "medium").Trim().ToLowerInvariant();
            float azimuthDeg = StudioReflect.GetFloat(req, "azimuthDeg", 0f);
            float elevationDeg = StudioReflect.GetFloat(req, "elevationDeg", 5f);
            float fov = Mathf.Clamp(StudioReflect.GetFloat(req, "fov", 32f), 10f, 95f);
            float rollDeg = StudioReflect.GetFloat(req, "rollDeg", 0f);
            int lineSide = StudioReflect.GetInt(req, "lineOfActionSide", 1) < 0 ? -1 : 1;
            bool strictSide = StudioReflect.GetBool(req, "strictSide", false);
            bool autoCompensateFov = StudioReflect.GetBool(req, "autoCompensateFov", true);
            float rotX = Mathf.Clamp(StudioReflect.GetFloat(req, "ruleOfThirdsX", 0f), -1f, 1f);
            float rotY = Mathf.Clamp(StudioReflect.GetFloat(req, "ruleOfThirdsY", 0f), -1f, 1f);
            bool avoidOcclusion = StudioReflect.GetBool(req, "avoidOcclusion", true);

            solved.ShotType = shotType;
            solved.RequestedFov = fov;
            solved.Fov = fov;
            solved.RollDeg = rollDeg;
            solved.LineOfActionSide = lineSide;

            var targets = new List<KeyValuePair<int, ObjectCtrlInfo>>();
            if (targetKeys.Count > 0)
            {
                for (int i = 0; i < targetKeys.Count; i++)
                {
                    if (studio.dicObjectCtrl.TryGetValue(targetKeys[i], out var oci) && StudioReflect.IsValidObject(targetKeys[i], oci))
                        targets.Add(new KeyValuePair<int, ObjectCtrlInfo>(targetKeys[i], oci));
                }
            }
            else
            {
                foreach (var kv in studio.dicObjectCtrl)
                {
                    if (kv.Value is OCIChar && StudioReflect.IsValidObject(kv.Key, kv.Value))
                        targets.Add(kv);
                }
            }

            if (targets.Count == 0)
            {
                solved.Ok = false;
                solved.Error = "No valid target objects to frame.";
                return solved;
            }

            var cam = Camera.main;
            float aspect = cam != null ? Mathf.Max(0.5f, cam.aspect) : (16f / 9f);

            Vector3 lookTarget = Vector3.zero;
            Vector3 subjectFront = Vector3.forward;
            float spanH = 15.5f;
            float spanW = 8.0f;
            float fillRatio = 0.72f;
            bool isMultiActorLineShot = false;
            var ignoreSet = new HashSet<int>();
            var probePoints = new List<Vector3>();
            foreach (var kv in targets)
            {
                ignoreSet.Add(kv.Key);
                if (kv.Value is OCIChar tc)
                {
                    var lms = SpatialWorldService.GetActorLandmarks(tc);
                    Vector3 anchorPt;
                    if (lms.TryGetValue("eyes_mid", out anchorPt) || lms.TryGetValue("head", out anchorPt))
                    {
                        probePoints.Add(anchorPt);
                        // Also probe outer shoulder silhouette (+/-1.8u) so foreground wall corners never clip an actor's outer arm/body!
                        Vector3 trRight = tc.charInfo != null ? tc.charInfo.transform.right : Vector3.right;
                        trRight.y = 0f;
                        if (trRight.sqrMagnitude > 1e-4f) trRight.Normalize(); else trRight = Vector3.right;
                        Vector3 chestY = lms.TryGetValue("chest", out var cp) ? cp : (anchorPt - Vector3.up * 2.2f);
                        probePoints.Add(chestY + trRight * 1.8f);
                        probePoints.Add(chestY - trRight * 1.8f);
                    }
                }
            }
            solved.TargetIgnoreKeys = ignoreSet;
            solved.SubjectProbePoints = probePoints;

            // ---- 1. True Cinema Over-the-Shoulder (v0.4.2: Tight Foreground Shoulder Framing!) ----
            if ((shotType == "over_the_shoulder" || shotType == "ots") && targets.Count >= 2 &&
                targets[0].Value is OCIChar focusChar && targets[1].Value is OCIChar shoulderChar)
            {
                var lmFocus = SpatialWorldService.GetActorLandmarks(focusChar);
                var lmShoulder = SpatialWorldService.GetActorLandmarks(shoulderChar);
                float fh = SpatialWorldService.MeasureCharacterHeight(focusChar);
                float sh = SpatialWorldService.MeasureCharacterHeight(shoulderChar);
                Vector3 focusEye = lmFocus.ContainsKey("eyes_mid") ? lmFocus["eyes_mid"] : focusChar.charInfo.transform.position + Vector3.up * (fh * 0.90f);
                Vector3 shChest = lmShoulder.ContainsKey("chest") ? lmShoulder["chest"] : shoulderChar.charInfo.transform.position + Vector3.up * (sh * 0.78f);
                Vector3 shHead = lmShoulder.ContainsKey("head") ? lmShoulder["head"] : shoulderChar.charInfo.transform.position + Vector3.up * (sh * 0.88f);

                Vector3 axis = focusEye - shChest;
                axis.y = 0f;
                float actorSep = Mathf.Max(4.0f, axis.magnitude);
                if (axis.sqrMagnitude < 1e-4f) axis = Vector3.forward; else axis.Normalize();
                Vector3 sideRight = Vector3.Cross(Vector3.up, axis).normalized;

                // Evaluate candidate sides (requested side first, opposite side if wall blocks behind shoulder actor!)
                int[] sideOrder = strictSide ? new[] { lineSide } : new[] { lineSide, -lineSide };
                // Tight cinema shoulder offsets: 0.21..0.31 * sh (~34..50 cm) keeps Actor B visibly in foreground edge!
                float[] lateralMults = { 0.23f, 0.28f, 0.33f };
                float idealBehind = Mathf.Clamp(sh * 0.44f, 5.5f, 8.2f);

                Vector3 bestCamPos = shChest - axis * idealBehind + sideRight * (sh * 0.25f * lineSide) + Vector3.up * (sh * 0.14f);
                Vector3 bestLook = focusEye;
                int chosenSide = lineSide;
                float bestScore = -999f;
                string otsNote = "clear";

                for (int si = 0; si < sideOrder.Length; si++)
                {
                    int sSign = sideOrder[si];
                    // Near-shoulder edge of foreground actor B (for framing lookTarget cleanly between A and B's shoulder!)
                    Vector3 shoulderEdgeB = shHead + sideRight * (sh * 0.10f * sSign) - Vector3.up * (sh * 0.06f);
                    Vector3 candLook = Vector3.Lerp(focusEye - Vector3.up * (fh * 0.02f), shoulderEdgeB, 0.16f);

                    for (int li = 0; li < lateralMults.Length; li++)
                    {
                        float lat = sh * lateralMults[li];
                        Vector3 idealPos = shChest - axis * idealBehind + sideRight * (lat * sSign) + Vector3.up * (sh * 0.14f);

                        // A. Separate WALL clearance check (ignores both actors!)
                        float wallDist = Vector3.Distance(candLook, idealPos);
                        Vector3 finalPos = idealPos;
                        bool wallClamped = false;
                        if (avoidOcclusion)
                        {
                            var wallLos = SpatialWorldService.CheckLineOfSight(candLook, idealPos, ignoreSet);
                            if (!StudioReflect.GetBool(wallLos, "clear", true))
                            {
                                float hitD = StudioReflect.GetFloat(wallLos, "hitDistance", wallDist * 0.6f);
                                float safeD = Mathf.Max(actorSep + 3.0f, hitD - 2.0f);
                                Vector3 fromTgt = (idealPos - candLook).normalized;
                                finalPos = candLook + fromTgt * Mathf.Min(wallDist, safeD);
                                wallClamped = true;
                            }
                        }

                        // Ensure camera is strictly BEHIND foreground Actor B (positive behindDist >= 2.8u so B appears in foreground!)
                        float behindB = Vector3.Dot(shChest - finalPos, axis);
                        if (behindB < 2.6f) continue;

                        // B. Separate FOREGROUND ACTOR face occlusion check (ray ONLY against foreground actor B!)
                        Vector3 rayDiff = finalPos - focusEye;
                        float rayDist = rayDiff.magnitude;
                        var fgHit = SpatialWorldService.RaycastScene(
                            new Ray(focusEye, rayDiff / Mathf.Max(0.1f, rayDist)),
                            Mathf.Max(0.1f, rayDist - 0.5f),
                            ignoreKeys: new HashSet<int> { targets[0].Key },
                            onlyTargetKey: targets[1].Key,
                            requireUpwardNormal: false);

                        // Score: prefer unobstructed A face, behindB >= 4.5u, requested side, and tight shoulder framing!
                        float score = 0f;
                        if (!fgHit.Hit) score += 100f;
                        else score -= 40f;
                        score += Mathf.Min(behindB, idealBehind) * 4.0f;
                        if (sSign == lineSide) score += 12f;
                        if (!wallClamped) score += 15f;
                        score -= li * 6f; // prefer tighter shoulder framing when clear

                        if (score > bestScore)
                        {
                            bestScore = score;
                            bestCamPos = finalPos;
                            bestLook = candLook;
                            chosenSide = sSign;
                            otsNote = !fgHit.Hit && !wallClamped
                                ? (sSign == lineSide ? "ots_clean_foreground_shoulder" : $"ots_auto_flipped_side({sSign})_clean")
                                : (wallClamped ? $"ots_side({sSign})_wall_clamped_behindB_{behindB:F1}u" : $"ots_side({sSign})_lat{lateralMults[li]:F2}");
                        }
                    }
                }

                float idealOtsDist = actorSep + idealBehind;
                float actualOtsDist = Vector3.Distance(bestCamPos, bestLook);
                float effFov = autoCompensateFov ? ComputeCompensatedFov(fov, idealOtsDist, actualOtsDist, 48.0f) : fov;
                ApplyRuleOfThirds(bestCamPos, ref bestLook, effFov, aspect, rotX, rotY);

                solved.Ok = true;
                solved.CamPos = bestCamPos;
                solved.CamTarget = bestLook;
                solved.Fov = effFov;
                solved.LineOfActionSide = chosenSide;
                solved.SubjectAnchor = bestLook;
                solved.SubjectFront = sideRight * chosenSide;
                solved.IdealDistance = idealOtsDist;
                solved.ActualDistance = actualOtsDist;
                solved.FinalAzimuthDeg = azimuthDeg;
                solved.OcclusionAdjusted = otsNote != "ots_clean_foreground_shoulder";
                solved.OcclusionNote = otsNote;
                return solved;
            }

            // ---- 2. Single Character Framing ----
            if (targets.Count == 1 && targets[0].Value is OCIChar singleChar)
            {
                var lms = SpatialWorldService.GetActorLandmarks(singleChar);
                SpatialWorldService.TryComputeCharacterBounds(singleChar, out var cb);
                Vector3 eyes = lms.ContainsKey("eyes_mid") ? lms["eyes_mid"] : new Vector3(cb.center.x, cb.max.y - 1.2f, cb.center.z);
                Vector3 chest = lms.ContainsKey("chest") ? lms["chest"] : new Vector3(cb.center.x, cb.min.y + cb.size.y * 0.72f, cb.center.z);
                Vector3 pelvis = lms.ContainsKey("pelvis") ? lms["pelvis"] : new Vector3(cb.center.x, cb.min.y + cb.size.y * 0.52f, cb.center.z);
                float h = Mathf.Max(4.0f, cb.size.y);

                // v0.4.5: Blend live Head bone forward with body forward so close-ups ALWAYS face the character's face!
                Vector3 bodyFwd = singleChar.charInfo != null ? singleChar.charInfo.transform.forward : Vector3.forward;
                bodyFwd.y = 0f;
                if (bodyFwd.sqrMagnitude < 1e-4f) bodyFwd = Vector3.forward; else bodyFwd.Normalize();

                Transform headBone = SpatialWorldService.FindCharacterBone(singleChar, "cf_J_Head", "cm_J_Head", "Head");
                if (headBone != null)
                {
                    Vector3 headFwd = headBone.forward;
                    headFwd.y = 0f;
                    if (headFwd.sqrMagnitude > 1e-4f)
                    {
                        headFwd.Normalize();
                        // Guard against weird head-bone local axis: only blend if within 95 deg of bodyFwd
                        subjectFront = Vector3.Dot(headFwd, bodyFwd) > -0.1f
                            ? (bodyFwd * 0.45f + headFwd * 0.55f).normalized
                            : bodyFwd;
                    }
                    else subjectFront = bodyFwd;
                }
                else subjectFront = bodyFwd;

                // Keep Rule-of-Thirds gentle on close-ups so face stays comfortably inside the frame
                if (shotType == "close_up" || shotType == "closeup" || shotType == "extreme_close_up" || shotType == "ecu")
                {
                    rotX = Mathf.Clamp(rotX, -0.35f, 0.35f);
                    rotY = Mathf.Clamp(rotY, -0.25f, 0.25f);
                }

                switch (shotType)
                {
                    case "extreme_close_up":
                    case "ecu":
                        lookTarget = eyes;
                        spanH = h * 0.14f; spanW = h * 0.14f; fillRatio = 0.78f;
                        break;
                    case "close_up":
                    case "closeup":
                        lookTarget = eyes - Vector3.up * (h * 0.03f);
                        spanH = h * 0.24f; spanW = h * 0.26f; fillRatio = 0.76f;
                        break;
                    case "medium_close":
                    case "mcu":
                        lookTarget = Vector3.Lerp(chest, eyes, 0.45f);
                        spanH = h * 0.42f; spanW = h * 0.44f; fillRatio = 0.76f;
                        break;
                    case "cowboy":
                        lookTarget = new Vector3(cb.center.x, cb.min.y + h * 0.72f, cb.center.z);
                        spanH = h * 0.72f; spanW = h * 0.55f; fillRatio = 0.78f;
                        break;
                    case "full":
                    case "full_body":
                        lookTarget = new Vector3(cb.center.x, cb.min.y + h * 0.54f, cb.center.z);
                        spanH = h * 1.12f; spanW = Mathf.Max(cb.size.x, cb.size.z) * 1.18f; fillRatio = 0.80f;
                        break;
                    case "wide":
                    case "establishing":
                        lookTarget = new Vector3(cb.center.x, cb.min.y + h * 0.56f, cb.center.z);
                        spanH = h * 1.65f; spanW = h * 2.20f; fillRatio = 0.75f;
                        break;
                    default: // medium (waist-up with full headroom!)
                        float mTop = cb.max.y + h * 0.12f;
                        float mBot = cb.min.y + h * 0.44f;
                        lookTarget = new Vector3(cb.center.x, 0.5f * (mTop + mBot), cb.center.z);
                        spanH = mTop - mBot; spanW = h * 0.50f; fillRatio = 0.76f;
                        break;
                }
            }
            else
            {
                // ---- 3. Multi-Actor / Two-Shot / Prop Group (v0.4.2 Crown-Aware Vertical Framing!) ----
                Bounds combined = new Bounds();
                bool hasB = false;
                var actorCenters = new List<Vector3>();
                var actorFwds = new List<Vector3>();
                float maxCrownY = float.MinValue;
                float minFootY = float.MaxValue;

                for (int i = 0; i < targets.Count; i++)
                {
                    if (SpatialWorldService.TryComputeObjectBounds(targets[i].Value, out var b))
                    {
                        if (!hasB) { combined = b; hasB = true; }
                        else combined.Encapsulate(b);
                        if (b.max.y > maxCrownY) maxCrownY = b.max.y;
                        if (b.min.y < minFootY) minFootY = b.min.y;
                        if (targets[i].Value is OCIChar mc)
                        {
                            actorCenters.Add(b.center);
                            Vector3 f = mc.charInfo != null ? mc.charInfo.transform.forward : Vector3.forward;
                            f.y = 0f;
                            if (f.sqrMagnitude > 1e-4f) actorFwds.Add(f.normalized);
                        }
                    }
                }

                if (actorCenters.Count >= 2)
                {
                    Vector3 lineAxis = actorCenters[1] - actorCenters[0];
                    lineAxis.y = 0f;
                    bool facingEachOther = actorFwds.Count >= 2 && Vector3.Dot(actorFwds[0], actorFwds[1]) < -0.20f;
                    if (lineAxis.sqrMagnitude > 0.25f && (facingEachOther || shotType == "two_shot"))
                    {
                        isMultiActorLineShot = true;
                        Vector3 perp = Vector3.Cross(Vector3.up, lineAxis.normalized).normalized;
                        Vector3 avgF = Vector3.zero;
                        for (int i = 0; i < actorFwds.Count; i++) avgF += actorFwds[i];
                        if (avgF.sqrMagnitude > 0.15f && Vector3.Dot(perp, avgF) < 0f) perp = -perp;
                        subjectFront = perp * lineSide;
                    }
                    else
                    {
                        Vector3 fwdSum = Vector3.zero;
                        for (int i = 0; i < actorFwds.Count; i++) fwdSum += actorFwds[i];
                        if (fwdSum.sqrMagnitude > 1e-3f) subjectFront = fwdSum.normalized;
                        else if (lineAxis.sqrMagnitude > 0.25f) subjectFront = Vector3.Cross(Vector3.up, lineAxis.normalized).normalized * lineSide;
                    }
                }
                else if (actorFwds.Count == 1)
                {
                    subjectFront = actorFwds[0];
                }

                float fullH = Mathf.Max(3.0f, maxCrownY - minFootY);
                Vector3 camRightRef = Vector3.Cross(Vector3.up, subjectFront).normalized;
                float projSpanW = Mathf.Abs(camRightRef.x) * combined.size.x + Mathf.Abs(camRightRef.z) * combined.size.z;
                float horizSpan = Mathf.Max(5.5f, projSpanW);

                if (shotType == "close_up" || shotType == "medium_close")
                {
                    float topY = maxCrownY + fullH * 0.12f;
                    float botY = minFootY + fullH * 0.62f;
                    lookTarget = new Vector3(combined.center.x, 0.5f * (topY + botY), combined.center.z);
                    spanH = topY - botY; spanW = horizSpan * 1.18f;
                }
                else if (shotType == "medium" || shotType == "two_shot")
                {
                    // Guaranteed Crown + 14% Headroom down to Waist/Hips (center at ~0.78 * fullH, zero cropped heads!)
                    float topY = maxCrownY + fullH * 0.14f;
                    float botY = minFootY + fullH * 0.42f;
                    lookTarget = new Vector3(combined.center.x, 0.5f * (topY + botY), combined.center.z);
                    spanH = topY - botY; spanW = horizSpan * 1.28f;
                }
                else
                {
                    float topY = maxCrownY + fullH * 0.14f;
                    float botY = minFootY - fullH * 0.04f;
                    lookTarget = new Vector3(combined.center.x, 0.5f * (topY + botY), combined.center.z);
                    spanH = (topY - botY) * (shotType == "wide" || shotType == "establishing" ? 1.30f : 1.04f);
                    spanW = horizSpan * (shotType == "wide" || shotType == "establishing" ? 1.50f : 1.22f);
                }
            }

            float vRad = fov * Mathf.Deg2Rad;
            float tanHalfV = Mathf.Tan(vRad * 0.5f);
            float tanHalfH = tanHalfV * aspect;
            float distV = (spanH * 0.5f) / Mathf.Max(1e-4f, tanHalfV * fillRatio);
            float distH = (spanW * 0.5f) / Mathf.Max(1e-4f, tanHalfH * fillRatio);
            float idealDist = Mathf.Clamp(Mathf.Max(distV, distH), 2.5f, 220.0f);

            Vector3 chosenCamPos = ComputeOrbitPosition(lookTarget, subjectFront, azimuthDeg, elevationDeg, idealDist);
            float actualDist = idealDist;
            bool occlusionAdjusted = false;
            string occlusionNote = "clear";

            if (avoidOcclusion)
            {
                float primaryClear = ProbeMultiSubjectClearDistance(lookTarget, probePoints, chosenCamPos, idealDist, ignoreSet, out bool primaryAllClear);
                if (!primaryAllClear || primaryClear < idealDist - 0.1f)
                {
                    float bestScore = primaryClear + (primaryAllClear ? 50f : 0f);
                    float bestClear = primaryClear;
                    float bestAz = azimuthDeg;
                    Vector3 bestFront = subjectFront;
                    int bestSide = lineSide;
                    string bestNote = $"pulled_inside_wall_to_{primaryClear:F1}u";

                    // Search open azimuth angles on requested side + opposite side (if multi-actor & not strictSide)
                    var sidesToSearch = new List<Tuple<int, Vector3>> { Tuple.Create(lineSide, subjectFront) };
                    if (isMultiActorLineShot && !strictSide)
                        sidesToSearch.Add(Tuple.Create(-lineSide, -subjectFront));

                    float[] offsets = { 0f, -15f, 15f, -28f, 28f, -40f, 40f, -52f, 52f };
                    for (int si = 0; si < sidesToSearch.Count; si++)
                    {
                        int sSign = sidesToSearch[si].Item1;
                        Vector3 sFront = sidesToSearch[si].Item2;
                        for (int oi = 0; oi < offsets.Length; oi++)
                        {
                            float candAz = azimuthDeg + offsets[oi];
                            Vector3 cand = ComputeOrbitPosition(lookTarget, sFront, candAz, elevationDeg, idealDist);
                            float cClear = ProbeMultiSubjectClearDistance(lookTarget, probePoints, cand, idealDist, ignoreSet, out bool cAllClear);
                            // Prefer ALL faces unobstructed + large distance + closer to requested azimuth
                            float score = cClear + (cAllClear ? 50f : 0f) - Mathf.Abs(offsets[oi]) * 0.08f + (sSign == lineSide ? 2.0f : 0f);
                            if (score > bestScore + 0.5f)
                            {
                                bestScore = score;
                                bestClear = cClear;
                                bestAz = candAz;
                                bestFront = sFront;
                                bestSide = sSign;
                                bestNote = sSign != lineSide
                                    ? $"auto_flipped_side({bestSide})_az{bestAz:0}_dist_{cClear:F1}u"
                                    : $"shifted_az{bestAz:0}_dist_{cClear:F1}u";
                            }
                        }
                    }

                    subjectFront = bestFront;
                    lineSide = bestSide;
                    azimuthDeg = bestAz;
                    actualDist = bestClear;
                    chosenCamPos = ComputeOrbitPosition(lookTarget, subjectFront, azimuthDeg, elevationDeg, actualDist);
                    occlusionAdjusted = true;
                    occlusionNote = bestNote;
                }
            }

            float effFovFinal = autoCompensateFov ? ComputeCompensatedFov(fov, idealDist, actualDist) : fov;
            if (effFovFinal > fov + 0.5f)
            {
                occlusionAdjusted = true;
                occlusionNote += $"_fov_comp_{fov:0}to{effFovFinal:0}deg";
            }

            ApplyRuleOfThirds(chosenCamPos, ref lookTarget, effFovFinal, aspect, rotX, rotY);

            solved.Ok = true;
            solved.CamPos = chosenCamPos;
            solved.CamTarget = lookTarget;
            solved.Fov = effFovFinal;
            solved.LineOfActionSide = lineSide;
            solved.SubjectAnchor = lookTarget;
            solved.SubjectFront = subjectFront;
            solved.IdealDistance = idealDist;
            solved.ActualDistance = actualDist;
            solved.FinalAzimuthDeg = azimuthDeg;
            solved.OcclusionAdjusted = occlusionAdjusted;
            solved.OcclusionNote = occlusionNote;
            return solved;
        }

        private static void ApplyRuleOfThirds(Vector3 camPos, ref Vector3 lookTarget, float fovDeg, float aspect, float rotX, float rotY)
        {
            if (Mathf.Abs(rotX) < 1e-3f && Mathf.Abs(rotY) < 1e-3f) return;
            Vector3 diff = lookTarget - camPos;
            float dist = diff.magnitude;
            if (dist < 0.1f) return;
            Vector3 fwd = diff / dist;
            Vector3 right = Vector3.Cross(Vector3.up, fwd);
            if (right.sqrMagnitude < 1e-4f) right = Vector3.right; else right.Normalize();
            Vector3 up = Vector3.Cross(fwd, right).normalized;

            float visH = 2f * dist * Mathf.Tan(fovDeg * 0.5f * Mathf.Deg2Rad);
            float visW = visH * aspect;
            lookTarget -= right * (rotX * (visW / 6.0f));
            lookTarget -= up * (rotY * (visH / 6.0f));
        }

        public static Dictionary<string, object> FrameShot(Dictionary<string, object> req)
        {
            var solved = ComputeShotPose(req);
            if (!solved.Ok)
                return new Dictionary<string, object> { { "ok", false }, { "error", solved.Error } };

            var res = SetCamera(solved.CamPos, solved.CamTarget, solved.Fov, solved.RollDeg);
            res["shotType"] = solved.ShotType;
            res["idealDistance"] = Math.Round(solved.IdealDistance, 3);
            res["actualDistance"] = Math.Round(solved.ActualDistance, 3);
            res["requestedFov"] = Math.Round(solved.RequestedFov, 1);
            res["effectiveFov"] = Math.Round(solved.Fov, 1);
            res["finalAzimuthDeg"] = Math.Round(solved.FinalAzimuthDeg, 1);
            res["lineOfActionSide"] = solved.LineOfActionSide;
            res["occlusionAdjusted"] = solved.OcclusionAdjusted;
            res["occlusionNote"] = solved.OcclusionNote;
            return res;
        }

        public static Vector3 ComputeOrbitPosition(Vector3 target, Vector3 subjectFront, float azimuthDeg, float elevationDeg, float dist)
        {
            Vector3 dirXZ = Quaternion.AngleAxis(azimuthDeg, Vector3.up) * subjectFront;
            dirXZ.y = 0f;
            if (dirXZ.sqrMagnitude < 1e-4f) dirXZ = Vector3.forward; else dirXZ.Normalize();
            Vector3 right = Vector3.Cross(Vector3.up, dirXZ).normalized;
            Vector3 dir = Quaternion.AngleAxis(-elevationDeg, right) * dirXZ;
            return target + dir.normalized * dist;
        }

        public static Vector3 ClampInsideRoom(Vector3 target, Vector3 desiredCamPos, HashSet<int> ignoreKeys)
        {
            var los = SpatialWorldService.CheckLineOfSight(target, desiredCamPos, ignoreKeys);
            if (StudioReflect.GetBool(los, "clear", true)) return desiredCamPos;
            float hitDist = StudioReflect.GetFloat(los, "hitDistance", Vector3.Distance(target, desiredCamPos));
            Vector3 dir = (desiredCamPos - target).normalized;
            float safeDist = Mathf.Max(3.5f, hitDist - 2.2f);
            return target + dir * safeDist;
        }


        // ---- Persistent Viewport Guide/Gizmo Visibility Toggle (v0.4.5) ----

        private static bool _guidesHiddenByMcp = false;
        private static readonly List<Renderer> _hiddenGuideRenderers = new List<Renderer>();

        private static bool IsLikelyFkOrGuideLine(Transform tr)
        {
            for (Transform cur = tr; cur != null; cur = cur.parent)
            {
                string n = (cur.name ?? string.Empty).ToLowerInvariant();
                if (n.Contains("guide") || n.Contains("fk") || n.Contains("bone") || n.Contains("gizmo") || n.Contains("line") || n.Contains("axis"))
                    return true;
            }
            return false;
        }

        public static Dictionary<string, object> SetViewportGuidesVisible(bool visible)
        {
            var studio = global::Studio.Studio.Instance;
            int toggledRenderers = 0;

            try
            {
                // 1. Toggle Studio's native GuideObjectManager visibility & workInfo flags where available
                var gomType = HarmonyLib.AccessTools.TypeByName("Studio.GuideObjectManager");
                if (gomType != null)
                {
                    var gom = StudioReflect.GetMemberRaw(gomType, "Instance") ?? UnityEngine.Object.FindObjectOfType(gomType);
                    if (gom != null)
                    {
                        StudioReflect.SetMember(gom, "isVisible", visible);
                        StudioReflect.SetMember(gom, "drawLightLine", visible);
                    }
                }
                if (studio != null)
                {
                    var workInfo = StudioReflect.GetMemberRaw(studio, "workInfo");
                    if (workInfo != null)
                    {
                        StudioReflect.SetMember(workInfo, "visibleGimmick", visible);
                        StudioReflect.SetMember(workInfo, "visibleAxis", visible);
                    }
                    var sysBtn = StudioReflect.GetMemberRaw(studio, "systemButtonCtrl");
                    if (sysBtn != null)
                        StudioReflect.InvokeFirst(sysBtn, "UpdateInfo");
                }
            }
            catch { }

            // 2. Also directly hide/restore all active Guide/Gizmo 3D sphere/axis renderers (FK/IK balls, light icons)
            if (!visible)
            {
                foreach (var r in UnityEngine.Object.FindObjectsOfType<Renderer>())
                {
                    if (r == null || !r.enabled || !r.gameObject.activeInHierarchy) continue;
                    bool isFkLine = r is LineRenderer && IsLikelyFkOrGuideLine(r.transform);
                    if (SpatialWorldService.IsGuideOrUiObject(r.transform) || isFkLine)
                    {
                        r.enabled = false;
                        if (!_hiddenGuideRenderers.Contains(r))
                            _hiddenGuideRenderers.Add(r);
                        toggledRenderers++;
                    }
                }
                _guidesHiddenByMcp = true;
            }
            else
            {
                for (int i = 0; i < _hiddenGuideRenderers.Count; i++)
                {
                    if (_hiddenGuideRenderers[i] != null)
                    {
                        _hiddenGuideRenderers[i].enabled = true;
                        toggledRenderers++;
                    }
                }
                _hiddenGuideRenderers.Clear();
                _guidesHiddenByMcp = false;
            }

            return new Dictionary<string, object>
            {
                { "ok", true },
                { "guidesVisible", visible },
                { "guidesHiddenByMcp", _guidesHiddenByMcp },
                { "toggledRenderers", toggledRenderers }
            };
        }

        internal sealed class CleanCaptureScope : IDisposable
        {
            private readonly List<Canvas> _canvases = new List<Canvas>();
            private readonly List<Renderer> _gizmos = new List<Renderer>();

            public void Begin(bool hideUi)
            {
                if (!hideUi) return;
                foreach (var c in UnityEngine.Object.FindObjectsOfType<Canvas>())
                {
                    if (c != null && c.enabled && c.gameObject.activeInHierarchy)
                    {
                        _canvases.Add(c);
                        c.enabled = false;
                    }
                }
                foreach (var r in UnityEngine.Object.FindObjectsOfType<Renderer>())
                {
                    if (r == null || !r.enabled || !r.gameObject.activeInHierarchy) continue;
                    if (SpatialWorldService.IsGuideOrUiObject(r.transform))
                    {
                        _gizmos.Add(r);
                        r.enabled = false;
                    }
                }
            }

            public void Dispose()
            {
                for (int i = 0; i < _canvases.Count; i++)
                    if (_canvases[i] != null) _canvases[i].enabled = true;
                for (int i = 0; i < _gizmos.Count; i++)
                    if (_gizmos[i] != null) _gizmos[i].enabled = true;
                _canvases.Clear();
                _gizmos.Clear();
            }
        }

        public static IEnumerator CaptureViewportCoroutine(bool hideUi, Action<byte[]> onComplete)
        {
            byte[] png = null;
            using (var scope = new CleanCaptureScope())
            {
                scope.Begin(hideUi);
                yield return null;
                yield return new WaitForEndOfFrame();

                var tex = new Texture2D(Screen.width, Screen.height, TextureFormat.RGB24, false);
                try
                {
                    tex.ReadPixels(new Rect(0, 0, Screen.width, Screen.height), 0, 0, false);
                    tex.Apply(false);
                    png = tex.EncodeToPNG();
                }
                finally
                {
                    UnityEngine.Object.Destroy(tex);
                }
            }
            onComplete?.Invoke(png);
        }

        public static IEnumerator CaptureStoryboardStripCoroutine(
            List<float> timestamps,
            bool hideUi,
            bool restoreCamera,
            Action<Dictionary<string, object>> onComplete)
        {
            var savedCam = GetCameraState();
            Vector3 origPos = Vector3.zero, origTarget = Vector3.forward * 20f;
            float origFov = 35f;
            try
            {
                if (savedCam["pos"] is List<object> lp && lp.Count >= 3)
                    origPos = new Vector3(Convert.ToSingle(lp[0]), Convert.ToSingle(lp[1]), Convert.ToSingle(lp[2]));
                if (savedCam["target"] is List<object> lt && lt.Count >= 3)
                    origTarget = new Vector3(Convert.ToSingle(lt[0]), Convert.ToSingle(lt[1]), Convert.ToSingle(lt[2]));
                origFov = Convert.ToSingle(savedCam["fov"]);
            }
            catch { }

            var frames = new List<object>();
            using (var scope = new CleanCaptureScope())
            {
                scope.Begin(hideUi);

                for (int i = 0; i < timestamps.Count; i++)
                {
                    float t = Mathf.Max(0f, timestamps[i]);
                    var evalInfo = StoryboardCompilerService.EvaluateUnifiedSceneAtTime(t);
                    yield return null;
                    yield return null;
                    yield return new WaitForEndOfFrame();

                    byte[] jpg = null;
                    var tex = new Texture2D(Screen.width, Screen.height, TextureFormat.RGB24, false);
                    try
                    {
                        tex.ReadPixels(new Rect(0, 0, Screen.width, Screen.height), 0, 0, false);
                        tex.Apply(false);
                        jpg = tex.EncodeToJPG(82);
                    }
                    finally
                    {
                        UnityEngine.Object.Destroy(tex);
                    }

                    frames.Add(new Dictionary<string, object>
                    {
                        { "timeSec", Math.Round(t, 3) },
                        { "shotName", evalInfo.TryGetValue("activeShot", out var sn) ? sn : "" },
                        { "camera", GetCameraState() },
                        { "jpegBase64", jpg != null ? Convert.ToBase64String(jpg) : "" }
                    });
                }
            }

            if (restoreCamera)
                ApplyCameraRaw(origPos, origTarget, origFov, 0f);

            onComplete?.Invoke(new Dictionary<string, object>
            {
                { "ok", true },
                { "frameCount", frames.Count },
                { "frames", frames }
            });
        }

        // ===================================================================== LIVE AUTO-ZOOM SHOWCASE CAMERA (v0.5.3)

        private static bool _liveGlideActive;
        private static Vector3 _glideStartPos;
        private static Vector3 _glideStartTarget;
        private static float _glideStartFov = 34f;
        private static Vector3 _glideEndPos;
        private static Vector3 _glideEndTarget;
        private static float _glideEndFov = 34f;
        private static float _glideElapsed;
        private static float _glideDuration = 0.36f;

        public static bool IsLiveCameraGliding => _liveGlideActive;

        public static void CancelLiveCameraGlide()
        {
            _liveGlideActive = false;
        }

        public static bool IsLiveUiFollowEnabled()
        {
            if (Plugin.Ecosystem == null || !Plugin.Ecosystem.HasPoseAliveStudio)
                return false;
            return ReadPoseAliveLiveUiFlag();
        }

        public static bool IsLiveAutoZoomEnabled()
        {
            if (Plugin.Ecosystem == null || !Plugin.Ecosystem.HasPoseAliveStudio)
                return true;
            return ReadPoseAliveAutoZoomFlag();
        }

        public static bool IsLiveSlowDemoPace()
        {
            if (Plugin.Ecosystem == null || !Plugin.Ecosystem.HasPoseAliveStudio)
                return false;
            return ReadPoseAliveSlowPaceFlag();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool ReadPoseAliveSlowPaceFlag()
        {
            try
            {
                return PoseAliveStudio.Plugin.Window != null && PoseAliveStudio.Plugin.Window.LiveSlowDemoPace;
            }
            catch { return false; }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool ReadPoseAliveLiveUiFlag()
        {
            try
            {
                return PoseAliveStudio.Plugin.Window != null && PoseAliveStudio.Plugin.Window.LiveMcpFollow;
            }
            catch { return false; }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool ReadPoseAliveAutoZoomFlag()
        {
            try
            {
                return PoseAliveStudio.Plugin.Window == null || PoseAliveStudio.Plugin.Window.LiveAutoZoomCamera;
            }
            catch { return true; }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool TryGetPoseAliveLeftWindowOverlap(out float leftCoverFraction)
        {
            leftCoverFraction = 0f;
            try
            {
                if (Plugin.Ecosystem == null || !Plugin.Ecosystem.HasPoseAliveStudio)
                    return false;
                var win = PoseAliveStudio.Plugin.Window;
                if (win == null || !win.IsVisible)
                    return false;
                Rect r = win.CurrentWindowRect;
                if (Screen.width > 100 && r.center.x < Screen.width * 0.55f)
                {
                    leftCoverFraction = Mathf.Clamp((r.x + r.width) / Screen.width, 0f, 0.55f);
                    return leftCoverFraction > 0.05f;
                }
            }
            catch { }
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool IsPointerOverPoseAliveUi()
        {
            try
            {
                if (Plugin.Ecosystem == null || !Plugin.Ecosystem.HasPoseAliveStudio)
                    return false;
                return PoseAliveStudio.Plugin.Window != null &&
                       PoseAliveStudio.Plugin.Window.IsVisible &&
                       PoseAliveStudio.Plugin.Window.IsPointerOverWindow;
            }
            catch { return false; }
        }

        public static void TickLiveShowcaseCamera(float dt)
        {
            if (!_liveGlideActive) return;

            // Yield immediately if user manually orbits/pans in the Studio viewport
            if ((Input.GetMouseButtonDown(0) || Input.GetMouseButtonDown(1) || Input.GetMouseButtonDown(2)) && !IsPointerOverPoseAliveUi())
            {
                _liveGlideActive = false;
                return;
            }

            _glideElapsed += Mathf.Max(0f, dt);
            float rawT = _glideDuration > 0.001f ? Mathf.Clamp01(_glideElapsed / _glideDuration) : 1f;
            float u = rawT * rawT * (3f - 2f * rawT);

            Vector3 curPos = Vector3.Lerp(_glideStartPos, _glideEndPos, u);
            Vector3 curTarget = Vector3.Lerp(_glideStartTarget, _glideEndTarget, u);
            float curFov = Mathf.Lerp(_glideStartFov, _glideEndFov, u);

            ApplyCameraRaw(curPos, curTarget, curFov, 0f);

            if (rawT >= 1f)
                _liveGlideActive = false;
        }

        public static void BeginLiveCameraGlide(Vector3 endPos, Vector3 endTarget, float endFov, float durationSec = 0.36f)
        {
            var cam = Camera.main;
            var cur = GetCameraState();

            _glideStartPos = cam != null ? cam.transform.position : endPos;
            _glideStartTarget = endTarget;
            _glideStartFov = cam != null ? cam.fieldOfView : endFov;

            try
            {
                if (cur.TryGetValue("pos", out var pRaw) && pRaw is List<object> lp && lp.Count >= 3)
                    _glideStartPos = new Vector3(Convert.ToSingle(lp[0]), Convert.ToSingle(lp[1]), Convert.ToSingle(lp[2]));
                if (cur.TryGetValue("target", out var tRaw) && tRaw is List<object> lt && lt.Count >= 3)
                    _glideStartTarget = new Vector3(Convert.ToSingle(lt[0]), Convert.ToSingle(lt[1]), Convert.ToSingle(lt[2]));
                if (cur.TryGetValue("fov", out var fRaw))
                    _glideStartFov = Convert.ToSingle(fRaw);
            }
            catch { }

            _glideEndPos = endPos;
            _glideEndTarget = endTarget;
            _glideEndFov = Mathf.Clamp(endFov, 14f, 62f);
            _glideElapsed = 0f;
            float effDur = IsLiveSlowDemoPace() ? Mathf.Max(durationSec, 0.65f) : durationSec;
            _glideDuration = Mathf.Max(0.05f, effDur);

            // If camera is already right on target, skip unnecessary jitter
            if (Vector3.Distance(_glideStartPos, _glideEndPos) < 0.08f &&
                Vector3.Distance(_glideStartTarget, _glideEndTarget) < 0.05f &&
                Mathf.Abs(_glideStartFov - _glideEndFov) < 0.3f)
            {
                ApplyCameraRaw(_glideEndPos, _glideEndTarget, _glideEndFov, 0f);
                _liveGlideActive = false;
                return;
            }

            _liveGlideActive = true;
        }

        /// <summary>
        /// Smoothly positions the Studio camera for Live Showcase:
        /// - FullBody / PropFull: slightly farther away so the entire head-to-boot body is clearly visible.
        /// - FaceDetail / HandDetail / FeetDetail / TorsoDetail / ContactPoint: zooms smoothly in onto the
        ///   exact body region being modified so every finger, eye, ankle, or contact change is unmistakable!
        /// - Automatically offsets framing to the right when PoseAlive Studio's window is open on the left.
        /// </summary>
        public static bool FocusLiveCameraOnActor(
            int actorKey,
            LiveCamFocusMode mode,
            int secondaryKey = -1,
            string detailHint = "",
            Vector3? explicitWorldPoint = null,
            float glideDuration = 0.38f)
        {
            if (!IsLiveAutoZoomEnabled()) return false;
            var studio = global::Studio.Studio.Instance;
            if (studio == null || studio.dicObjectCtrl == null) return false;

            OCIChar primaryChar = null;
            if (actorKey >= 0 && studio.dicObjectCtrl.TryGetValue(actorKey, out var oci1) && oci1 is OCIChar c1 && StudioReflect.IsValidObject(actorKey, c1))
                primaryChar = c1;
            if (primaryChar == null)
            {
                foreach (var kv in studio.dicObjectCtrl)
                {
                    if (kv.Value is OCIChar fc && StudioReflect.IsValidObject(kv.Key, fc))
                    {
                        primaryChar = fc;
                        actorKey = kv.Key;
                        break;
                    }
                }
            }
            if (primaryChar == null) return false;

            ObjectCtrlInfo secondaryObj = null;
            if (secondaryKey >= 0 && secondaryKey != actorKey &&
                studio.dicObjectCtrl.TryGetValue(secondaryKey, out var oci2) &&
                StudioReflect.IsValidObject(secondaryKey, oci2))
            {
                secondaryObj = oci2;
            }

            var lms = SpatialWorldService.GetActorLandmarks(primaryChar);
            SpatialWorldService.TryComputeCharacterBounds(primaryChar, out Bounds cb);
            float charH = Mathf.Max(8.0f, cb.size.y > 4.0f ? cb.size.y : SpatialWorldService.MeasureCharacterHeight(primaryChar));

            Vector3 bodyFwd = primaryChar.charInfo != null ? primaryChar.charInfo.transform.forward : Vector3.forward;
            bodyFwd.y = 0f;
            if (bodyFwd.sqrMagnitude < 1e-4f) bodyFwd = Vector3.forward; else bodyFwd.Normalize();

            Vector3 headFront = bodyFwd;
            Transform headBone = SpatialWorldService.FindCharacterBone(primaryChar, "cf_J_Head", "cm_J_Head", "Head");
            if (headBone != null)
            {
                Vector3 hf = headBone.forward;
                hf.y = 0f;
                if (hf.sqrMagnitude > 1e-4f)
                {
                    hf.Normalize();
                    if (Vector3.Dot(hf, bodyFwd) > -0.15f)
                        headFront = (bodyFwd * 0.35f + hf * 0.65f).normalized;
                }
            }

            string hint = (detailHint ?? string.Empty).Trim().ToLowerInvariant();
            Vector3 lookTarget = new Vector3(cb.center.x, cb.min.y + charH * 0.52f, cb.center.z);
            Vector3 viewFront = bodyFwd;
            float azimuthDeg = 14f;
            float elevationDeg = 6f;
            float fov = 34f;
            float dist = Mathf.Clamp(charH * 2.25f, 34f, 54f);

            var ignoreSet = new HashSet<int> { actorKey };
            if (secondaryKey >= 0) ignoreSet.Add(secondaryKey);

            switch (mode)
            {
                case LiveCamFocusMode.FaceDetail:
                {
                    Vector3 facePt = lms.ContainsKey("eyes_mid")
                        ? lms["eyes_mid"]
                        : (lms.ContainsKey("head") ? lms["head"] : new Vector3(cb.center.x, cb.max.y - 1.3f, cb.center.z));
                    lookTarget = facePt - Vector3.up * 0.25f;
                    viewFront = headFront;
                    azimuthDeg = 8f;
                    elevationDeg = 2f;
                    fov = 32f;
                    dist = 6.2f;
                    break;
                }

                case LiveCamFocusMode.HandDetail:
                {
                    bool hasL = lms.TryGetValue("hand_L", out Vector3 hL);
                    bool hasR = lms.TryGetValue("hand_R", out Vector3 hR);
                    if (hint.Contains("left") && hasL)
                    {
                        lookTarget = hL;
                        azimuthDeg = -20f;
                        dist = 5.8f;
                    }
                    else if (hint.Contains("right") && hasR)
                    {
                        lookTarget = hR;
                        azimuthDeg = 20f;
                        dist = 5.8f;
                    }
                    else if (hasL && hasR)
                    {
                        lookTarget = (hL + hR) * 0.5f;
                        float sep = Vector3.Distance(hL, hR);
                        azimuthDeg = 10f;
                        dist = Mathf.Clamp(5.6f + sep * 1.15f, 6.0f, 12.5f);
                    }
                    else
                    {
                        lookTarget = lms.ContainsKey("chest") ? lms["chest"] : cb.center;
                        dist = 9.0f;
                    }
                    viewFront = bodyFwd;
                    elevationDeg = 7f;
                    fov = 32f;
                    break;
                }

                case LiveCamFocusMode.FeetDetail:
                {
                    bool hasFL = lms.TryGetValue("foot_L", out Vector3 fL);
                    bool hasFR = lms.TryGetValue("foot_R", out Vector3 fR);
                    if (hint.Contains("left") && hasFL)
                    {
                        lookTarget = fL + Vector3.up * 0.45f;
                        azimuthDeg = -24f;
                        dist = 8.2f;
                    }
                    else if (hint.Contains("right") && hasFR)
                    {
                        lookTarget = fR + Vector3.up * 0.45f;
                        azimuthDeg = 24f;
                        dist = 8.2f;
                    }
                    else if (hasFL && hasFR)
                    {
                        lookTarget = (fL + fR) * 0.5f + Vector3.up * 0.55f;
                        azimuthDeg = 22f;
                        dist = 9.8f;
                    }
                    else
                    {
                        lookTarget = new Vector3(cb.center.x, cb.min.y + 1.2f, cb.center.z);
                        dist = 9.8f;
                    }
                    viewFront = bodyFwd;
                    elevationDeg = 11f;
                    fov = 32f;
                    break;
                }

                case LiveCamFocusMode.TorsoDetail:
                {
                    if ((hint.Contains("hip") || hint.Contains("pelvis") || hint.Contains("glute")) && lms.TryGetValue("pelvis", out Vector3 pelv))
                        lookTarget = pelv + Vector3.up * 0.5f;
                    else if (lms.TryGetValue("chest", out Vector3 ch))
                        lookTarget = ch - Vector3.up * 0.4f;
                    else
                        lookTarget = new Vector3(cb.center.x, cb.min.y + charH * 0.65f, cb.center.z);

                    viewFront = bodyFwd;
                    azimuthDeg = 18f;
                    elevationDeg = 5f;
                    fov = 33f;
                    dist = 13.5f;
                    break;
                }

                case LiveCamFocusMode.ContactPoint:
                {
                    if (explicitWorldPoint.HasValue)
                    {
                        lookTarget = explicitWorldPoint.Value;
                    }
                    else if (hint.Contains("left") && lms.TryGetValue("hand_L", out Vector3 cL))
                    {
                        lookTarget = cL;
                    }
                    else if (lms.TryGetValue("hand_R", out Vector3 cR))
                    {
                        lookTarget = cR;
                    }
                    else if (lms.TryGetValue("chest", out Vector3 cCh))
                    {
                        lookTarget = cCh;
                    }

                    if (secondaryObj is OCIChar secChar)
                    {
                        Vector3 axis = secChar.charInfo.transform.position - primaryChar.charInfo.transform.position;
                        axis.y = 0f;
                        if (axis.sqrMagnitude > 0.05f)
                            viewFront = Vector3.Cross(Vector3.up, axis.normalized).normalized;
                        azimuthDeg = 18f;
                    }
                    else
                    {
                        viewFront = bodyFwd;
                        azimuthDeg = 26f;
                    }
                    elevationDeg = 8f;
                    fov = 32f;
                    dist = 7.4f;
                    break;
                }

                case LiveCamFocusMode.PropFull:
                {
                    Bounds comb = cb;
                    if (secondaryObj != null && SpatialWorldService.TryComputeObjectBounds(secondaryObj, out Bounds pb))
                        comb.Encapsulate(pb);
                    float fullH = Mathf.Max(charH, comb.size.y);
                    float horiz = Mathf.Max(comb.size.x, comb.size.z);
                    lookTarget = new Vector3(comb.center.x, comb.min.y + fullH * 0.52f, comb.center.z);
                    viewFront = bodyFwd;
                    azimuthDeg = 24f;
                    elevationDeg = 10f;
                    fov = 34f;
                    dist = Mathf.Clamp(Mathf.Max(fullH * 2.25f, horiz * 2.05f), 32f, 60f);
                    break;
                }

                default: // FullBody (slightly farther away so head-to-boot full body is clearly visible!)
                {
                    Bounds comb = cb;
                    if (secondaryObj != null && SpatialWorldService.TryComputeObjectBounds(secondaryObj, out Bounds sb))
                    {
                        comb.Encapsulate(sb);
                        if (secondaryObj is OCIChar secC)
                        {
                            Vector3 line = sb.center - cb.center;
                            line.y = 0f;
                            Vector3 f2 = secC.charInfo != null ? secC.charInfo.transform.forward : Vector3.forward;
                            f2.y = 0f;
                            if (line.sqrMagnitude > 0.25f && f2.sqrMagnitude > 1e-4f && Vector3.Dot(bodyFwd, f2.normalized) < -0.20f)
                            {
                                Vector3 perp = Vector3.Cross(Vector3.up, line.normalized).normalized;
                                viewFront = perp;
                                azimuthDeg = 14f;
                            }
                            else
                            {
                                Vector3 avgF = bodyFwd + (f2.sqrMagnitude > 1e-4f ? f2.normalized : bodyFwd);
                                viewFront = avgF.sqrMagnitude > 1e-4f ? avgF.normalized : bodyFwd;
                                azimuthDeg = 16f;
                            }
                        }
                        float fullH = Mathf.Max(charH, comb.size.y);
                        float horiz = Mathf.Max(comb.size.x, comb.size.z);
                        lookTarget = new Vector3(comb.center.x, comb.min.y + fullH * 0.52f, comb.center.z);
                        elevationDeg = 7f;
                        fov = 34f;
                        dist = Mathf.Clamp(Mathf.Max(fullH * 2.42f, horiz * 2.25f), 38f, 74f);
                    }
                    else
                    {
                        bool isInverted = primaryChar.guideObject != null && primaryChar.guideObject.transformTarget != null &&
                                          primaryChar.guideObject.transformTarget.up.y < -0.30f;
                        lookTarget = isInverted
                            ? new Vector3(cb.center.x, cb.center.y, cb.center.z)
                            : new Vector3(cb.center.x, cb.min.y + charH * 0.53f, cb.center.z);
                        viewFront = bodyFwd;
                        azimuthDeg = 14f;
                        elevationDeg = isInverted ? 4f : 6f;
                        fov = 34f;
                        dist = isInverted
                            ? Mathf.Clamp(charH * 2.60f, 40f, 62f)
                            : Mathf.Clamp(charH * 2.35f, 36f, 56f);
                    }
                    break;
                }
            }

            Vector3 camPos = ComputeOrbitPosition(lookTarget, viewFront, azimuthDeg, elevationDeg, dist);

            // Keep camera inside walls if an indoor map is loaded
            int loadedMapNo = studio.sceneInfo != null
                ? StudioReflect.GetMember<int>(studio.sceneInfo, "map", StudioReflect.GetMember<int>(studio.sceneInfo, "mapNo", -1))
                : -1;
            if (loadedMapNo >= 0)
            {
                camPos = ClampInsideRoom(lookTarget, camPos, ignoreSet);
                float actualD = Vector3.Distance(camPos, lookTarget);
                fov = ComputeCompensatedFov(fov, dist, actualD, 52f);
            }

            // Shift subject cleanly into the open right viewport area when PoseAlive Studio is open on the left!
            if (TryGetPoseAliveLeftWindowOverlap(out float leftCover))
            {
                if (mode == LiveCamFocusMode.FullBody || mode == LiveCamFocusMode.PropFull)
                {
                    Vector3 pullDir = (camPos - lookTarget);
                    if (pullDir.sqrMagnitude > 0.01f)
                        camPos = lookTarget + pullDir * 1.12f;
                }

                var cam = Camera.main;
                float aspect = cam != null ? Mathf.Max(0.8f, cam.aspect) : (16f / 9f);
                float actualDist = Mathf.Max(1.0f, Vector3.Distance(camPos, lookTarget));
                float visH = 2f * actualDist * Mathf.Tan(fov * 0.5f * Mathf.Deg2Rad);
                float visW = visH * aspect;

                Vector3 camFwd = (lookTarget - camPos).normalized;
                Vector3 camRight = Vector3.Cross(Vector3.up, camFwd);
                if (camRight.sqrMagnitude > 1e-4f)
                {
                    camRight.Normalize();
                    // Shifting target toward camera-left places both actors cleanly in the open right viewport!
                    float shift = leftCover * 0.44f * visW;
                    lookTarget -= camRight * shift;
                    camPos -= camRight * shift;
                }
            }

            BeginLiveCameraGlide(camPos, lookTarget, fov, glideDuration);
            return true;
        }
    }
}
