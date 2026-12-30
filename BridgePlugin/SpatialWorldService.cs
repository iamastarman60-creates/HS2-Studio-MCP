using System;
using System.Collections.Generic;
using System.Linq;
using Studio;
using UnityEngine;

namespace HS2_Studio_MCP
{
    internal sealed class SpatialHit
    {
        public bool Hit;
        public Vector3 Point;
        public Vector3 Normal;
        public float Distance;
        public int ObjectKey = -1; // -1 = map / world
        public string Kind = "map";
        public string Name = "map";
        public string Method = "";
    }

    internal static class SpatialWorldService
    {
        // HS2 StudioNEOV2 calibrated scale: 1.0 Unity world unit = 10.5 cm (~9.5238 units = 1.0 meter)
        public const float CmPerUnit = 10.5f;
        public const float UnitsPerMeter = 100.0f / CmPerUnit;
        private const int ChunkTriCount = 96;

        private struct BoneProbe
        {
            public string Query;
            public float RadiusCm;
            public BoneProbe(string q, float r) { Query = q; RadiusCm = r; }
        }

        // Mirrors PoseAliveStudio.RigController.FloorProbeBones for rock-solid skeletal grounding & bounds
        private static readonly BoneProbe[] SkeletalProbes =
        {
            new BoneProbe("Toes01_L", 1.8f),
            new BoneProbe("Toes01_R", 1.8f),
            new BoneProbe("Foot01_L", 7.0f),
            new BoneProbe("Foot01_R", 7.0f),
            new BoneProbe("LegLow01_L", 6.5f),
            new BoneProbe("LegLow01_R", 6.5f),
            new BoneProbe("LegUp00_L", 9.0f),
            new BoneProbe("LegUp00_R", 9.0f),
            new BoneProbe("Hand_L", 3.5f),
            new BoneProbe("Hand_R", 3.5f),
            new BoneProbe("ArmLow01_L", 4.5f),
            new BoneProbe("ArmLow01_R", 4.5f),
            new BoneProbe("ArmUp00_L", 6.5f),
            new BoneProbe("ArmUp00_R", 6.5f),
            new BoneProbe("Kosi02", 11.5f),
            new BoneProbe("Spine02", 11.0f),
            new BoneProbe("Spine03", 12.0f),
            new BoneProbe("Head", 11.5f)
        };

        private sealed class TriChunk
        {
            public Bounds Box;
            public int TriStart;
            public int TriEnd;
        }

        private sealed class SurfaceMeshEntry
        {
            public int ObjectKey; // -1 = map
            public string Kind;   // "map" | "item" | "character"
            public string Name;
            public Bounds WorldBounds;
            public bool IsBoxFallback;
            public Vector3[] WorldVerts;
            public int[] Triangles;
            public readonly List<TriChunk> Chunks = new List<TriChunk>();
        }

        private static readonly List<SurfaceMeshEntry> CachedSurfaces = new List<SurfaceMeshEntry>();
        private static float _cacheBuiltTime = -999f;
        private static bool _cacheDirty = true;

        public static void InvalidateCache()
        {
            CachedSurfaces.Clear();
            CachedSurfaces.TrimExcess();
            _cacheDirty = true;
        }

        private static void EnsureSurfaceCache(bool forceRebuild = false)
        {
            if (!forceRebuild && !_cacheDirty && (Time.realtimeSinceStartup - _cacheBuiltTime) < 2.0f && CachedSurfaces.Count > 0)
                return;

            CachedSurfaces.Clear();
            _cacheDirty = false;
            _cacheBuiltTime = Time.realtimeSinceStartup;

            var studio = global::Studio.Studio.Instance;
            if (studio == null) return;

            var studioRoots = new HashSet<Transform>();
            if (studio.dicObjectCtrl != null)
            {
                foreach (var kv in studio.dicObjectCtrl)
                {
                    if (!StudioReflect.IsValidObject(kv.Key, kv.Value)) continue;
                    var oci = kv.Value;
                    if (oci is OCIItem it && it.objectItem != null)
                    {
                        studioRoots.Add(it.objectItem.transform);
                        if (it.treeNodeObject == null || it.treeNodeObject.visible)
                            AddHierarchyMeshes(it.objectItem.transform, kv.Key, "item", StudioReflect.GetDisplayName(oci, kv.Key));
                    }
                    else if (oci is OCIChar c && c.charInfo != null)
                    {
                        studioRoots.Add(c.charInfo.transform);
                        if (c.treeNodeObject == null || c.treeNodeObject.visible)
                        {
                            if (TryComputeCharacterBounds(c, out var cb))
                            {
                                CachedSurfaces.Add(new SurfaceMeshEntry
                                {
                                    ObjectKey = kv.Key,
                                    Kind = "character",
                                    Name = StudioReflect.GetDisplayName(oci, kv.Key),
                                    WorldBounds = cb,
                                    IsBoxFallback = true
                                });
                            }
                        }
                    }
                }
            }

            // Index loaded Studio Map meshes (active MeshFilters under mapRoot or non-studio scene roots)
            var mapCtrl = SceneAssemblerService.GetMapController();
            var mapRoot = mapCtrl != null ? StudioReflect.GetMemberRaw(mapCtrl, "mapRoot") as GameObject : null;
            if (mapRoot != null && mapRoot.activeInHierarchy)
            {
                AddHierarchyMeshes(mapRoot.transform, -1, "map", mapRoot.name);
            }
            else
            {
                var allMfs = UnityEngine.Object.FindObjectsOfType<MeshFilter>();
                for (int i = 0; i < allMfs.Length; i++)
                {
                    var mf = allMfs[i];
                    if (mf == null || mf.sharedMesh == null || !mf.gameObject.activeInHierarchy) continue;
                    if (IsGuideOrUiObject(mf.transform)) continue;
                    if (IsDescendantOfAny(mf.transform, studioRoots)) continue;
                    var mr = mf.GetComponent<MeshRenderer>();
                    if (mr == null || !mr.enabled) continue;
                    TryAddStaticMesh(mf, mr, -1, "map", mf.gameObject.name);
                }
            }
        }

        private static bool IsDescendantOfAny(Transform tr, HashSet<Transform> roots)
        {
            var cur = tr;
            while (cur != null)
            {
                if (roots.Contains(cur)) return true;
                cur = cur.parent;
            }
            return false;
        }

        internal static bool IsGuideOrUiObject(Transform tr)
        {
            var cur = tr;
            while (cur != null)
            {
                string n = cur.name ?? string.Empty;
                if (n.IndexOf("Guide", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("Gizmo", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("Canvas", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("StudioScene", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("cmpguid", StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
                cur = cur.parent;
            }
            return false;
        }

        private static void AddHierarchyMeshes(Transform root, int objectKey, string kind, string name)
        {
            var mfs = root.GetComponentsInChildren<MeshFilter>(false);
            for (int i = 0; i < mfs.Length; i++)
            {
                var mf = mfs[i];
                if (mf == null || mf.sharedMesh == null || !mf.gameObject.activeInHierarchy) continue;
                if (IsGuideOrUiObject(mf.transform)) continue;
                var mr = mf.GetComponent<MeshRenderer>();
                if (mr == null || !mr.enabled) continue;
                TryAddStaticMesh(mf, mr, objectKey, kind, name);
            }
        }

        private static void TryAddStaticMesh(MeshFilter mf, MeshRenderer mr, int objectKey, string kind, string name)
        {
            try
            {
                Mesh mesh = mf.sharedMesh;
                if (mesh == null) return;
                // Skip non-physical shadow/decal quads (e.g., o_h2_mi_myShadow01_00 at y=-1) so floor raycasts never snap beneath floors
                string meshObjName = (mf.gameObject.name ?? "") + " " + (name ?? "");
                if (meshObjName.IndexOf("shadow", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    meshObjName.IndexOf("kage", StringComparison.OrdinalIgnoreCase) >= 0)
                    return;
                // Skip giant skybox domes (> 1500 HS2 units = ~150m)
                if (mr.bounds.size.magnitude > 1500f) return;

                if (!mesh.isReadable)
                {
                    CachedSurfaces.Add(new SurfaceMeshEntry
                    {
                        ObjectKey = objectKey,
                        Kind = kind,
                        Name = name,
                        WorldBounds = mr.bounds,
                        IsBoxFallback = true
                    });
                    return;
                }

                Vector3[] lv = mesh.vertices;
                int[] tris = mesh.triangles;
                if (lv == null || lv.Length == 0 || tris == null || tris.Length < 3) return;

                if (kind == "map" && tris.Length > 90000)
                {
                    CachedSurfaces.Add(new SurfaceMeshEntry
                    {
                        ObjectKey = objectKey,
                        Kind = kind,
                        Name = name,
                        WorldBounds = mr.bounds,
                        IsBoxFallback = true
                    });
                    return;
                }

                Matrix4x4 l2w = mf.transform.localToWorldMatrix;
                Vector3[] wv = new Vector3[lv.Length];
                for (int i = 0; i < lv.Length; i++) wv[i] = l2w.MultiplyPoint3x4(lv[i]);

                var entry = new SurfaceMeshEntry
                {
                    ObjectKey = objectKey,
                    Kind = kind,
                    Name = name,
                    WorldVerts = wv,
                    Triangles = tris
                };
                BuildChunks(entry);
                CachedSurfaces.Add(entry);
            }
            catch { }
        }

        private static void BuildChunks(SurfaceMeshEntry entry)
        {
            var verts = entry.WorldVerts;
            var tris = entry.Triangles;
            int step = ChunkTriCount * 3;
            Vector3 mMin = Vector3.one * float.MaxValue;
            Vector3 mMax = Vector3.one * float.MinValue;

            for (int start = 0; start < tris.Length; start += step)
            {
                int end = Math.Min(start + step, tris.Length);
                Vector3 cMin = Vector3.one * float.MaxValue;
                Vector3 cMax = Vector3.one * float.MinValue;
                for (int t = start; t < end; t++)
                {
                    Vector3 v = verts[tris[t]];
                    if (v.x < cMin.x) cMin.x = v.x;
                    if (v.y < cMin.y) cMin.y = v.y;
                    if (v.z < cMin.z) cMin.z = v.z;
                    if (v.x > cMax.x) cMax.x = v.x;
                    if (v.y > cMax.y) cMax.y = v.y;
                    if (v.z > cMax.z) cMax.z = v.z;
                }
                mMin = Vector3.Min(mMin, cMin);
                mMax = Vector3.Max(mMax, cMax);
                var box = new Bounds();
                box.SetMinMax(cMin - Vector3.one * 0.02f, cMax + Vector3.one * 0.02f);
                entry.Chunks.Add(new TriChunk { Box = box, TriStart = start, TriEnd = end });
            }
            var full = new Bounds();
            full.SetMinMax(mMin - Vector3.one * 0.05f, mMax + Vector3.one * 0.05f);
            entry.WorldBounds = full;
        }

        // ---- Anatomical Landmarks, Skeletal Height & Immune Character Bounds ----

        public static Transform FindCharacterBone(OCIChar chara, params string[] queries)
        {
            if (chara?.charInfo == null) return null;
            var all = chara.charInfo.GetComponentsInChildren<Transform>(true);
            for (int q = 0; q < queries.Length; q++)
            {
                string pat = queries[q];
                for (int i = 0; i < all.Length; i++)
                {
                    if (all[i] != null && string.Equals(all[i].name, pat, StringComparison.OrdinalIgnoreCase))
                        return all[i];
                }
                for (int i = 0; i < all.Length; i++)
                {
                    if (all[i] != null && all[i].name.IndexOf(pat, StringComparison.OrdinalIgnoreCase) >= 0)
                        return all[i];
                }
            }
            return null;
        }

        public static float MeasureCharacterHeight(OCIChar chara)
        {
            if (chara == null) return 15.5f;
            try
            {
                Transform head = FindCharacterBone(chara, "cf_J_Head", "cm_J_Head", "Head");
                Transform foot = FindCharacterBone(chara, "cf_J_Foot01_L", "cm_J_Foot01_L", "Foot01_L")
                                 ?? FindCharacterBone(chara, "cf_J_Foot01_R", "cm_J_Foot01_R", "Foot01_R");
                if (head != null && foot != null)
                {
                    float h = Vector3.Distance(head.position, foot.position);
                    if (h > 3.0f && h < 40.0f) return h * 1.12f;
                }
            }
            catch { }
            return 15.5f;
        }

        public static bool ComputeLowestCharacterSurfaceY(OCIChar chara, out float lowestY)
        {
            lowestY = 0f;
            if (chara == null) return false;
            float unitPerCm = MeasureCharacterHeight(chara) / 155.0f;
            bool found = false;
            float minY = float.MaxValue;
            for (int i = 0; i < SkeletalProbes.Length; i++)
            {
                Transform tr = FindCharacterBone(chara, SkeletalProbes[i].Query);
                if (tr == null) continue;
                float surfY = tr.position.y - SkeletalProbes[i].RadiusCm * unitPerCm;
                if (surfY < minY) { minY = surfY; found = true; }
            }
            if (found) { lowestY = minY; return true; }
            return false;
        }

        /// <summary>
        /// Computes a clean, tight world-space AABB for an HS2 character directly from live anatomical
        /// skeleton bones—completely immune to inflated SkinnedMeshRenderer rest-pose/skirt/hair bounds.
        /// </summary>
        public static bool TryComputeCharacterBounds(OCIChar chara, out Bounds bounds)
        {
            bounds = new Bounds();
            if (chara?.charInfo == null) return false;

            float unitPerCm = MeasureCharacterHeight(chara) / 155.0f;
            Vector3 bMin = Vector3.one * float.MaxValue;
            Vector3 bMax = Vector3.one * float.MinValue;
            int hits = 0;

            for (int i = 0; i < SkeletalProbes.Length; i++)
            {
                Transform tr = FindCharacterBone(chara, SkeletalProbes[i].Query);
                if (tr == null) continue;
                float r = SkeletalProbes[i].RadiusCm * unitPerCm;
                Vector3 p = tr.position;
                Vector3 pad = new Vector3(r, r, r);
                // Crown extends slightly further above Head bone center
                Vector3 padUp = SkeletalProbes[i].Query == "Head" ? new Vector3(r, r * 1.45f, r) : pad;
                bMin = Vector3.Min(bMin, p - pad);
                bMax = Vector3.Max(bMax, p + padUp);
                hits++;
            }

            if (hits >= 3)
            {
                bounds.SetMinMax(bMin, bMax);
                return true;
            }

            Vector3 rp = chara.guideObject != null ? chara.guideObject.changeAmount.pos : chara.charInfo.transform.position;
            bounds = new Bounds(rp + Vector3.up * 7.75f, new Vector3(4.2f, 15.5f, 3.2f));
            return true;
        }

        public static Dictionary<string, Vector3> GetActorLandmarks(OCIChar chara)
        {
            var pts = new Dictionary<string, Vector3>(StringComparer.Ordinal);
            if (chara?.charInfo == null) return pts;

            Transform head = FindCharacterBone(chara, "cf_J_Head", "cm_J_Head", "Head");
            Transform neck = FindCharacterBone(chara, "cf_J_Neck", "cm_J_Neck", "Neck");
            Transform chest = FindCharacterBone(chara, "cf_J_Spine03", "cm_J_Spine03", "Spine03");
            Transform pelvis = FindCharacterBone(chara, "cf_J_Kosi02", "cm_J_Kosi02", "cf_J_Hips", "Hips");
            Transform eyeL = FindCharacterBone(chara, "cf_J_Eye_t_L", "cm_J_Eye_t_L", "Eye_t_L");
            Transform eyeR = FindCharacterBone(chara, "cf_J_Eye_t_R", "cm_J_Eye_t_R", "Eye_t_R");
            Transform footL = FindCharacterBone(chara, "cf_J_Foot01_L", "cm_J_Foot01_L", "Foot01_L");
            Transform footR = FindCharacterBone(chara, "cf_J_Foot01_R", "cm_J_Foot01_R", "Foot01_R");
            Transform handL = FindCharacterBone(chara, "cf_J_Hand_L", "cm_J_Hand_L", "Hand_L");
            Transform handR = FindCharacterBone(chara, "cf_J_Hand_R", "cm_J_Hand_R", "Hand_R");

            if (head != null) pts["head"] = head.position;
            if (neck != null) pts["neck"] = neck.position;
            if (chest != null) pts["chest"] = chest.position;
            if (pelvis != null) pts["pelvis"] = pelvis.position;
            if (eyeL != null && eyeR != null) pts["eyes_mid"] = 0.5f * (eyeL.position + eyeR.position);
            else if (head != null) pts["eyes_mid"] = head.position + head.up * 0.75f + head.forward * 0.55f;
            if (footL != null) pts["foot_L"] = footL.position;
            if (footR != null) pts["foot_R"] = footR.position;
            if (handL != null) pts["hand_L"] = handL.position;
            if (handR != null) pts["hand_R"] = handR.position;

            if (TryComputeCharacterBounds(chara, out var b))
            {
                pts["crown"] = new Vector3(b.center.x, b.max.y, b.center.z);
                pts["feet_center"] = new Vector3(b.center.x, b.min.y, b.center.z);
            }
            return pts;
        }

        public static bool TryComputeObjectBounds(ObjectCtrlInfo oci, out Bounds bounds)
        {
            bounds = new Bounds();
            if (oci == null) return false;
            if (oci is OCIChar c) return TryComputeCharacterBounds(c, out bounds);

            Transform root = null;
            if (oci is OCIItem it && it.objectItem != null) root = it.objectItem.transform;
            else if (oci.guideObject != null) root = oci.guideObject.transformTarget;
            if (root == null) return false;

            bool hasAny = false;
            var rends = root.GetComponentsInChildren<Renderer>(false);
            for (int i = 0; i < rends.Length; i++)
            {
                var r = rends[i];
                if (r == null || !r.enabled || !r.gameObject.activeInHierarchy) continue;
                if (!(r is MeshRenderer) && !(r is SkinnedMeshRenderer)) continue;
                if (IsGuideOrUiObject(r.transform)) continue;
                var rb = r.bounds;
                if (rb.size.sqrMagnitude < 1e-6f || rb.size.magnitude > 1500f) continue;

                if (!hasAny) { bounds = rb; hasAny = true; }
                else bounds.Encapsulate(rb);
            }

            if (!hasAny && oci.guideObject != null)
            {
                bounds = new Bounds(oci.guideObject.changeAmount.pos, Vector3.one * 2.0f);
                return true;
            }
            return hasAny;
        }

        // Heuristic: skip architectural room shells, floors, rugs, ceilings, or giant backdrops in collision checks
        internal static bool IsRoomShellOrFloorProp(string name, Bounds b)
        {
            string n = (name ?? string.Empty).ToLowerInvariant();
            if (b.size.x > 35f || b.size.z > 35f) return true; // Room shell, walls, floor slab
            if (b.size.y < 0.8f && (b.size.x > 8f || b.size.z > 8f)) return true; // Flat floor/rug/mat
            if (n.Contains("floor") || n.Contains("wall") || n.Contains("ceiling") || n.Contains("room") ||
                n.Contains("myroom") || n.Contains("carpet") || n.Contains("rug") || n.Contains("sky") ||
                n.Contains("ground") || n.Contains("stage"))
                return true;
            return false;
        }

        // ---- Hybrid Raycaster (Physics Colliders + Triangle Mesh + AABB Fallback) ----

        public static SpatialHit RaycastScene(
            Ray ray,
            float maxDistance,
            HashSet<int> ignoreKeys = null,
            int onlyTargetKey = -2,
            bool requireUpwardNormal = false)
        {
            EnsureSurfaceCache();
            var best = new SpatialHit { Hit = false, Distance = maxDistance };
            var studio = global::Studio.Studio.Instance;

            try
            {
                var physHits = Physics.RaycastAll(ray, maxDistance);
                for (int i = 0; i < physHits.Length; i++)
                {
                    var h = physHits[i];
                    if (h.collider == null || h.distance >= best.Distance) continue;
                    if (IsGuideOrUiObject(h.collider.transform)) continue;
                    if (requireUpwardNormal && h.normal.y < 0.35f) continue;

                    int hitKey = ResolveObjectKeyForTransform(studio, h.collider.transform);
                    if (ignoreKeys != null && ignoreKeys.Contains(hitKey)) continue;
                    if (onlyTargetKey != -2 && hitKey != onlyTargetKey) continue;

                    best.Hit = true;
                    best.Distance = h.distance;
                    best.Point = h.point;
                    best.Normal = h.normal.normalized;
                    best.ObjectKey = hitKey;
                    best.Kind = hitKey >= 0 ? "object" : "map";
                    best.Name = h.collider.gameObject.name;
                    best.Method = "physics_collider";
                }
            }
            catch { }

            for (int eIdx = 0; eIdx < CachedSurfaces.Count; eIdx++)
            {
                var entry = CachedSurfaces[eIdx];
                if (ignoreKeys != null && ignoreKeys.Contains(entry.ObjectKey)) continue;
                if (onlyTargetKey != -2 && entry.ObjectKey != onlyTargetKey) continue;

                if (!entry.WorldBounds.IntersectRay(ray, out float bDist) || bDist > best.Distance)
                    continue;

                if (entry.IsBoxFallback)
                {
                    if (bDist >= 0f && bDist < best.Distance)
                    {
                        Vector3 pt = ray.origin + ray.direction * bDist;
                        Vector3 n = EstimateBoxNormal(entry.WorldBounds, pt);
                        if (!requireUpwardNormal || n.y >= 0.35f)
                        {
                            best.Hit = true;
                            best.Distance = bDist;
                            best.Point = pt;
                            best.Normal = n;
                            best.ObjectKey = entry.ObjectKey;
                            best.Kind = entry.Kind;
                            best.Name = entry.Name;
                            best.Method = "mesh_aabb";
                        }
                    }
                    continue;
                }

                for (int cIdx = 0; cIdx < entry.Chunks.Count; cIdx++)
                {
                    var chunk = entry.Chunks[cIdx];
                    if (!chunk.Box.IntersectRay(ray, out float cDist) || cDist > best.Distance) continue;

                    var verts = entry.WorldVerts;
                    var tris = entry.Triangles;
                    for (int t = chunk.TriStart; t < chunk.TriEnd; t += 3)
                    {
                        Vector3 v0 = verts[tris[t]];
                        Vector3 v1 = verts[tris[t + 1]];
                        Vector3 v2 = verts[tris[t + 2]];
                        if (RayIntersectsTriangle(ray.origin, ray.direction, v0, v1, v2, out float dist) && dist < best.Distance)
                        {
                            Vector3 n = Vector3.Cross(v1 - v0, v2 - v0);
                            if (n.sqrMagnitude < 1e-10f) n = Vector3.up;
                            else n.Normalize();
                            if (Vector3.Dot(n, ray.direction) > 0f) n = -n;
                            if (requireUpwardNormal && n.y < 0.35f) continue;

                            best.Hit = true;
                            best.Distance = dist;
                            best.Point = ray.origin + ray.direction * dist;
                            best.Normal = n;
                            best.ObjectKey = entry.ObjectKey;
                            best.Kind = entry.Kind;
                            best.Name = entry.Name;
                            best.Method = "triangle_mesh";
                        }
                    }
                }
            }

            return best;
        }

        private static int ResolveObjectKeyForTransform(global::Studio.Studio studio, Transform tr)
        {
            if (studio?.dicObjectCtrl == null || tr == null) return -1;
            foreach (var kv in studio.dicObjectCtrl)
            {
                var oci = kv.Value;
                Transform root = null;
                if (oci is OCIChar c && c.charInfo != null) root = c.charInfo.transform;
                else if (oci is OCIItem it && it.objectItem != null) root = it.objectItem.transform;
                if (root != null && (tr == root || tr.IsChildOf(root)))
                    return kv.Key;
            }
            return -1;
        }

        private static Vector3 EstimateBoxNormal(Bounds b, Vector3 pt)
        {
            float dxMin = Mathf.Abs(pt.x - b.min.x), dxMax = Mathf.Abs(pt.x - b.max.x);
            float dyMin = Mathf.Abs(pt.y - b.min.y), dyMax = Mathf.Abs(pt.y - b.max.y);
            float dzMin = Mathf.Abs(pt.z - b.min.z), dzMax = Mathf.Abs(pt.z - b.max.z);
            float m = Mathf.Min(Mathf.Min(dxMin, dxMax), Mathf.Min(Mathf.Min(dyMin, dyMax), Mathf.Min(dzMin, dzMax)));
            if (m == dyMax) return Vector3.up;
            if (m == dyMin) return Vector3.down;
            if (m == dxMax) return Vector3.right;
            if (m == dxMin) return Vector3.left;
            if (m == dzMax) return Vector3.forward;
            return Vector3.back;
        }

        private static bool RayIntersectsTriangle(Vector3 orig, Vector3 dir, Vector3 v0, Vector3 v1, Vector3 v2, out float t)
        {
            t = 0f;
            Vector3 e1 = v1 - v0;
            Vector3 e2 = v2 - v0;
            Vector3 h = Vector3.Cross(dir, e2);
            float a = Vector3.Dot(e1, h);
            if (Mathf.Abs(a) < 1e-7f) return false;
            float f = 1f / a;
            Vector3 s = orig - v0;
            float u = f * Vector3.Dot(s, h);
            if (u < 0f || u > 1f) return false;
            Vector3 q = Vector3.Cross(s, e1);
            float v = f * Vector3.Dot(dir, q);
            if (v < 0f || u + v > 1f) return false;
            float dist = f * Vector3.Dot(e2, q);
            if (dist <= 1e-4f) return false;
            t = dist;
            return true;
        }

        // ---- Public Spatial Endpoints ----

        public static Dictionary<string, object> GetSpatialManifest(bool includeMapBounds)
        {
            EnsureSurfaceCache();
            var studio = global::Studio.Studio.Instance;
            if (studio == null) return new Dictionary<string, object> { { "ok", false }, { "error", "Studio not loaded." } };

            var actors = new List<object>();
            var props = new List<object>();
            var lights = new List<object>();

            foreach (var kv in studio.dicObjectCtrl.OrderBy(x => x.Key))
            {
                if (!StudioReflect.IsValidObject(kv.Key, kv.Value)) continue;
                var oci = kv.Value;
                if (oci.treeNodeObject != null && !oci.treeNodeObject.visible) continue;

                Vector3 rootPos = oci.guideObject != null ? oci.guideObject.changeAmount.pos : Vector3.zero;
                Vector3 rootRot = oci.guideObject != null ? oci.guideObject.changeAmount.rot : Vector3.zero;

                if (oci is OCIChar c)
                {
                    TryComputeCharacterBounds(c, out var b);
                    var lms = GetActorLandmarks(c);
                    var lmDict = new Dictionary<string, object>();
                    foreach (var lp in lms) lmDict[lp.Key] = StudioReflect.Vec3List(lp.Value, 3);

                    Vector3 fwd = c.charInfo != null ? c.charInfo.transform.forward : (Quaternion.Euler(rootRot) * Vector3.forward);
                    fwd.y = 0f;
                    if (fwd.sqrMagnitude > 1e-4f) fwd.Normalize(); else fwd = Vector3.forward;

                    actors.Add(new Dictionary<string, object>
                    {
                        { "objectKey", kv.Key },
                        { "name", StudioReflect.GetDisplayName(oci, kv.Key) },
                        { "heightUnits", Math.Round(MeasureCharacterHeight(c), 3) },
                        { "heightCm", Math.Round(MeasureCharacterHeight(c) * CmPerUnit, 1) },
                        { "rootPos", StudioReflect.Vec3List(rootPos, 3) },
                        { "rootRot", StudioReflect.Vec3List(rootRot, 2) },
                        { "forwardXZ", StudioReflect.Vec3List(fwd, 3) },
                        { "aabbMin", StudioReflect.Vec3List(b.min, 3) },
                        { "aabbMax", StudioReflect.Vec3List(b.max, 3) },
                        { "size", StudioReflect.Vec3List(b.size, 3) },
                        { "landmarks", lmDict }
                    });
                }
                else if (oci is OCIItem it)
                {
                    string iName = StudioReflect.GetDisplayName(oci, kv.Key);
                    TryComputeObjectBounds(it, out var b);
                    props.Add(new Dictionary<string, object>
                    {
                        { "objectKey", kv.Key },
                        { "name", iName },
                        { "isRoomShell", IsRoomShellOrFloorProp(iName, b) },
                        { "rootPos", StudioReflect.Vec3List(rootPos, 3) },
                        { "rootRot", StudioReflect.Vec3List(rootRot, 2) },
                        { "aabbMin", StudioReflect.Vec3List(b.min, 3) },
                        { "aabbMax", StudioReflect.Vec3List(b.max, 3) },
                        { "size", StudioReflect.Vec3List(b.size, 3) }
                    });
                }
                else if (oci is OCILight l)
                {
                    Vector3 fwd = Quaternion.Euler(rootRot) * Vector3.forward;
                    lights.Add(new Dictionary<string, object>
                    {
                        { "objectKey", kv.Key },
                        { "name", StudioReflect.GetDisplayName(oci, kv.Key) },
                        { "pos", StudioReflect.Vec3List(rootPos, 3) },
                        { "forward", StudioReflect.Vec3List(fwd, 3) },
                        { "lightType", l.light != null ? l.light.type.ToString() : "Unknown" }
                    });
                }
            }

            var res = new Dictionary<string, object>
            {
                { "ok", true },
                { "unitScale", new Dictionary<string, object>
                    {
                        { "cmPerUnit", CmPerUnit },
                        { "unitsPerMeter", Math.Round(UnitsPerMeter, 4) },
                        { "note", "1 HS2 Studio unit = 10.5 cm (~9.52 units = 1 meter; standing character is ~15.5 units tall)." }
                    }
                },
                { "map", SceneAssemblerService.GetCurrentMapInfo() },
                { "camera", CameraCaptureService.GetCameraState() },
                { "actors", actors },
                { "props", props },
                { "lights", lights },
                { "indexedSurfaceCount", CachedSurfaces.Count }
            };

            if (includeMapBounds)
            {
                bool hasMap = false;
                Bounds mapB = new Bounds();
                for (int i = 0; i < CachedSurfaces.Count; i++)
                {
                    if (CachedSurfaces[i].Kind != "map") continue;
                    var sb = CachedSurfaces[i].WorldBounds;
                    if (sb.size.magnitude > 800f) continue;
                    if (!hasMap) { mapB = sb; hasMap = true; }
                    else mapB.Encapsulate(sb);
                }
                if (hasMap)
                {
                    res["mapBounds"] = new Dictionary<string, object>
                    {
                        { "min", StudioReflect.Vec3List(mapB.min, 3) },
                        { "max", StudioReflect.Vec3List(mapB.max, 3) },
                        { "size", StudioReflect.Vec3List(mapB.size, 3) }
                    };
                }
            }

            return res;
        }

        public static Dictionary<string, object> PlaceOnSurface(Dictionary<string, object> req)
        {
            var studio = global::Studio.Studio.Instance;
            int key = StudioReflect.GetInt(req, "objectKey", -1);
            if (studio == null || !studio.dicObjectCtrl.TryGetValue(key, out var oci) || !StudioReflect.IsValidObject(key, oci))
                return new Dictionary<string, object> { { "ok", false }, { "error", $"Object #{key} not found." } };
            if (oci.guideObject == null || oci.guideObject.changeAmount == null)
                return new Dictionary<string, object> { { "ok", false }, { "error", $"Object #{key} has no GuideObject." } };

            Vector3 curPos = oci.guideObject.changeAmount.pos;
            float x = req.ContainsKey("x") ? StudioReflect.GetFloat(req, "x", curPos.x) : curPos.x;
            float z = req.ContainsKey("z") ? StudioReflect.GetFloat(req, "z", curPos.z) : curPos.z;
            // Default probe height = 10 HS2 units (~1.05m) above current Y: clears beds/tables/stairs while staying below indoor ceilings
            float probeTopY = StudioReflect.GetFloat(req, "probeTopY", curPos.y + 10.0f);
            float surfaceOffset = StudioReflect.GetFloat(req, "surfaceOffset", 0.0f);
            int targetSurfKey = StudioReflect.GetInt(req, "targetSurfaceKey", -2);

            float bottomOffsetFromRoot = 0f;
            if (oci is OCIChar chara && ComputeLowestCharacterSurfaceY(chara, out float lowestY))
            {
                bottomOffsetFromRoot = lowestY - curPos.y;
            }
            else if (TryComputeObjectBounds(oci, out var beforeBounds))
            {
                bottomOffsetFromRoot = beforeBounds.min.y - curPos.y;
            }

            EnsureSurfaceCache(forceRebuild: true);
            var ignore = new HashSet<int> { key };
            var ray = new Ray(new Vector3(x, probeTopY, z), Vector3.down);
            var hit = RaycastScene(ray, maxDistance: 200f, ignoreKeys: ignore, onlyTargetKey: targetSurfKey, requireUpwardNormal: true);

            float landingY = hit.Hit ? hit.Point.y : 0f;
            float newRootY = landingY - bottomOffsetFromRoot + surfaceOffset;

            oci.guideObject.changeAmount.pos = new Vector3(x, newRootY, z);
            InvalidateCache();

            return new Dictionary<string, object>
            {
                { "ok", true },
                { "objectKey", key },
                { "surfaceHit", hit.Hit },
                { "surfaceKind", hit.Hit ? hit.Kind : "world_y0_fallback" },
                { "surfaceName", hit.Hit ? hit.Name : "y=0" },
                { "surfaceKey", hit.ObjectKey },
                { "hitMethod", hit.Hit ? hit.Method : "fallback_y0" },
                { "surfaceY", Math.Round(landingY, 4) },
                { "bottomOffsetFromRoot", Math.Round(bottomOffsetFromRoot, 4) },
                { "placedRootPos", StudioReflect.Vec3List(oci.guideObject.changeAmount.pos, 3) }
            };
        }

        public static Dictionary<string, object> CheckCollisions(float marginUnits, bool includePropPairs)
        {
            var studio = global::Studio.Studio.Instance;
            if (studio == null) return new Dictionary<string, object> { { "ok", false }, { "error", "Studio not loaded." } };

            var actors = new List<Tuple<int, string, Bounds>>();
            var props = new List<Tuple<int, string, Bounds>>();
            int skippedRoomShells = 0;

            foreach (var kv in studio.dicObjectCtrl.OrderBy(x => x.Key))
            {
                if (!StudioReflect.IsValidObject(kv.Key, kv.Value)) continue;
                var oci = kv.Value;
                if (oci.treeNodeObject != null && !oci.treeNodeObject.visible) continue;

                if (oci is OCIChar c && TryComputeCharacterBounds(c, out var cb))
                {
                    actors.Add(Tuple.Create(kv.Key, StudioReflect.GetDisplayName(oci, kv.Key), cb));
                }
                else if (oci is OCIItem it && TryComputeObjectBounds(it, out var pb))
                {
                    string nm = StudioReflect.GetDisplayName(oci, kv.Key);
                    if (IsRoomShellOrFloorProp(nm, pb)) { skippedRoomShells++; continue; }
                    props.Add(Tuple.Create(kv.Key, nm, pb));
                }
            }

            var overlaps = new List<object>();

            void TestPair(int keyA, string nameA, string kindA, Bounds a, int keyB, string nameB, string kindB, Bounds b)
            {
                float ox = Mathf.Min(a.max.x, b.max.x) - Mathf.Max(a.min.x, b.min.x) - marginUnits;
                float oy = Mathf.Min(a.max.y, b.max.y) - Mathf.Max(a.min.y, b.min.y) - marginUnits;
                float oz = Mathf.Min(a.max.z, b.max.z) - Mathf.Max(a.min.z, b.min.z) - marginUnits;
                if (ox <= 0f || oy <= 0f || oz <= 0f) return;

                float minPen = Mathf.Min(ox, Mathf.Min(oy, oz));
                Vector3 sep = Vector3.zero;
                if (minPen == ox) sep.x = (a.center.x >= b.center.x ? 1f : -1f) * (ox + marginUnits);
                else if (minPen == oz) sep.z = (a.center.z >= b.center.z ? 1f : -1f) * (oz + marginUnits);
                else sep.y = (a.center.y >= b.center.y ? 1f : -1f) * (oy + marginUnits);

                overlaps.Add(new Dictionary<string, object>
                {
                    { "keyA", keyA }, { "nameA", nameA }, { "kindA", kindA },
                    { "keyB", keyB }, { "nameB", nameB }, { "kindB", kindB },
                    { "overlapUnits", new List<object> { Math.Round(ox, 3), Math.Round(oy, 3), Math.Round(oz, 3) } },
                    { "minPenetrationCm", Math.Round(minPen * CmPerUnit, 1) },
                    { "suggestedShiftForA", StudioReflect.Vec3List(sep, 3) }
                });
            }

            // 1. Actor vs Actor
            for (int i = 0; i < actors.Count; i++)
                for (int j = i + 1; j < actors.Count; j++)
                    TestPair(actors[i].Item1, actors[i].Item2, "character", actors[i].Item3,
                             actors[j].Item1, actors[j].Item2, "character", actors[j].Item3);

            // 2. Actor vs Non-Shell Props
            for (int i = 0; i < actors.Count; i++)
                for (int j = 0; j < props.Count; j++)
                    TestPair(actors[i].Item1, actors[i].Item2, "character", actors[i].Item3,
                             props[j].Item1, props[j].Item2, "item", props[j].Item3);

            // 3. Optional Prop vs Prop (off by default to ignore static map furniture overlaps)
            if (includePropPairs)
            {
                for (int i = 0; i < props.Count; i++)
                    for (int j = i + 1; j < props.Count; j++)
                        TestPair(props[i].Item1, props[i].Item2, "item", props[i].Item3,
                                 props[j].Item1, props[j].Item2, "item", props[j].Item3);
            }

            return new Dictionary<string, object>
            {
                { "ok", true },
                { "actorsChecked", actors.Count },
                { "propsChecked", props.Count },
                { "skippedRoomShells", skippedRoomShells },
                { "collisionCount", overlaps.Count },
                { "collisions", overlaps }
            };
        }

        public static Dictionary<string, object> CheckLineOfSight(Vector3 fromPos, Vector3 toPos, HashSet<int> ignoreKeys)
        {
            Vector3 diff = toPos - fromPos;
            float dist = diff.magnitude;
            if (dist < 1e-3f)
                return new Dictionary<string, object> { { "ok", true }, { "clear", true }, { "distance", 0.0 } };

            var ray = new Ray(fromPos, diff / dist);
            var hit = RaycastScene(ray, maxDistance: Mathf.Max(0.1f, dist - 0.5f), ignoreKeys: ignoreKeys, onlyTargetKey: -2, requireUpwardNormal: false);

            var res = new Dictionary<string, object>
            {
                { "ok", true },
                { "clear", !hit.Hit },
                { "totalDistance", Math.Round(dist, 3) }
            };
            if (hit.Hit)
            {
                res["blockerKey"] = hit.ObjectKey;
                res["blockerKind"] = hit.Kind;
                res["blockerName"] = hit.Name;
                res["hitPoint"] = StudioReflect.Vec3List(hit.Point, 3);
                res["hitDistance"] = Math.Round(hit.Distance, 3);
                res["hitMethod"] = hit.Method;
            }
            return res;
        }
    }
}
