using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BepInEx;
using HarmonyLib;
using KKAPI.Studio;
using Studio;
using UnityEngine;

namespace HS2_Studio_MCP
{
    internal static class SceneAssemblerService
    {
        public static Dictionary<string, object> GetSceneManifest()
        {
            var studio = global::Studio.Studio.Instance;
            if (!StudioAPI.StudioLoaded || studio == null)
                return new Dictionary<string, object> { { "ok", false }, { "error", "Studio not loaded." } };

            var characters = new List<object>();
            var items = new List<object>();
            var lights = new List<object>();
            var others = new List<object>();

            var dic = studio.dicObjectCtrl;
            if (dic != null)
            {
                foreach (var kv in dic.OrderBy(x => x.Key))
                {
                    if (!StudioReflect.IsValidObject(kv.Key, kv.Value)) continue;
                    var oci = kv.Value;
                    var info = BuildObjectSummary(kv.Key, oci);
                    if (oci is OCIChar) characters.Add(info);
                    else if (oci is OCIItem) items.Add(info);
                    else if (oci is OCILight) lights.Add(info);
                    else others.Add(info);
                }
            }

            return new Dictionary<string, object>
            {
                { "ok", true },
                { "map", GetCurrentMapInfo() },
                { "camera", CameraCaptureService.GetCameraState() },
                { "counts", new Dictionary<string, object>
                    {
                        { "characters", characters.Count },
                        { "items", items.Count },
                        { "lights", lights.Count },
                        { "others", others.Count }
                    }
                },
                { "characters", characters },
                { "items", items },
                { "lights", lights },
                { "others", others }
            };
        }

        private static Dictionary<string, object> BuildObjectSummary(int key, ObjectCtrlInfo oci)
        {
            Vector3 pos = Vector3.zero, rot = Vector3.zero, scale = Vector3.one;
            if (oci.guideObject != null && oci.guideObject.changeAmount != null)
            {
                pos = oci.guideObject.changeAmount.pos;
                rot = oci.guideObject.changeAmount.rot;
                scale = oci.guideObject.changeAmount.scale;
            }
            var d = new Dictionary<string, object>
            {
                { "objectKey", key },
                { "kind", StudioReflect.GetObjectKind(oci) },
                { "name", StudioReflect.GetDisplayName(oci, key) },
                { "visible", oci.treeNodeObject != null && oci.treeNodeObject.visible },
                { "parentKey", StudioReflect.GetParentKey(oci) },
                { "pos", StudioReflect.Vec3List(pos) },
                { "rot", StudioReflect.Vec3List(rot, 2) },
                { "scale", StudioReflect.Vec3List(scale) }
            };

            if (oci is OCIChar c)
            {
                d["sex"] = (c.charInfo != null && c.charInfo.sex == 0) ? "male" : "female";
                d["fkActive"] = StudioReflect.GetMember<bool>(c.oiCharInfo, "enableFK", false);
                d["ikActive"] = StudioReflect.GetMember<bool>(c.oiCharInfo, "enableIK", false);
            }
            else if (oci is OCIItem it && it.itemInfo != null)
            {
                d["group"] = it.itemInfo.group;
                d["category"] = it.itemInfo.category;
                d["no"] = it.itemInfo.no;
            }
            else if (oci is OCILight l)
            {
                try
                {
                    if (l.light != null)
                    {
                        d["lightType"] = l.light.type.ToString();
                        d["enabled"] = l.light.enabled;
                        d["intensity"] = Math.Round(l.light.intensity, 3);
                        d["colorHex"] = "#" + ColorUtility.ToHtmlStringRGBA(l.light.color);
                    }
                }
                catch { }
            }
            return d;
        }

        public static Dictionary<string, object> GetCurrentMapInfo()
        {
            var res = new Dictionary<string, object> { { "mapNo", -1 }, { "name", "None" } };
            try
            {
                var studio = global::Studio.Studio.Instance;
                var sceneInfo = studio?.sceneInfo;
                var mapObj = GetMapController();
                int mapNo = -1;
                if (sceneInfo != null)
                    mapNo = StudioReflect.GetMember<int>(sceneInfo, "map", -1);
                if (mapNo < 0 && mapObj != null)
                    mapNo = StudioReflect.GetMember<int>(mapObj, "no", -1);

                res["mapNo"] = mapNo;
                if (mapNo >= 0)
                {
                    var maps = EnumerateMapTable();
                    var hit = maps.FirstOrDefault(m => m.No == mapNo);
                    if (hit != null) res["name"] = hit.Name;
                }
                if (mapObj != null)
                {
                    var mapRoot = StudioReflect.GetMemberRaw(mapObj, "mapRoot") as GameObject;
                    if (mapRoot != null) res["mapRootName"] = mapRoot.name;
                }
            }
            catch { }
            return res;
        }

        internal sealed class MapEntry
        {
            public int No;
            public string Name;
            public string AssetBundle;
            public string AssetName;
        }

        internal static object GetMapController()
        {
            var studio = global::Studio.Studio.Instance;
            var mapObj = StudioReflect.GetMemberRaw(studio, "mapCtrl");
            if (mapObj != null) return mapObj;
            var mapType = AccessTools.TypeByName("Studio.Map");
            if (mapType != null)
                return StudioReflect.GetMemberRaw(mapType, "Instance") ?? UnityEngine.Object.FindObjectOfType(mapType);
            return null;
        }

        private static List<MapEntry> EnumerateMapTable()
        {
            var list = new List<MapEntry>();
            var info = Info.Instance;
            if (info == null) return list;

            var rawDic = StudioReflect.GetMemberRaw(info, "dicMapLoadInfo") as IDictionary;
            if (rawDic == null) return list;

            foreach (DictionaryEntry de in rawDic)
            {
                try
                {
                    int no = Convert.ToInt32(de.Key);
                    object val = de.Value;
                    string name = StudioReflect.GetMember<string>(val, "name", $"Map #{no}");
                    string bundle = StudioReflect.GetMember<string>(val, "bundlePath", "");
                    string asset = StudioReflect.GetMember<string>(val, "fileName", "");
                    list.Add(new MapEntry { No = no, Name = name, AssetBundle = bundle, AssetName = asset });
                }
                catch { }
            }
            list.Sort((a, b) => a.No.CompareTo(b.No));
            return list;
        }

        public static Dictionary<string, object> ListMaps(string query, int limit)
        {
            var all = EnumerateMapTable();
            string q = (query ?? string.Empty).Trim();
            var filtered = string.IsNullOrEmpty(q)
                ? all
                : all.Where(m =>
                    (m.Name != null && m.Name.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0) ||
                    (m.AssetName != null && m.AssetName.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0) ||
                    m.No.ToString() == q).ToList();

            int cap = Math.Max(1, Math.Min(200, limit <= 0 ? 40 : limit));
            var items = new List<object>();
            for (int i = 0; i < Math.Min(cap, filtered.Count); i++)
            {
                var m = filtered[i];
                items.Add(new Dictionary<string, object>
                {
                    { "mapNo", m.No },
                    { "name", m.Name },
                    { "assetName", m.AssetName }
                });
            }
            return new Dictionary<string, object>
            {
                { "ok", true },
                { "totalMaps", all.Count },
                { "matched", filtered.Count },
                { "currentMap", GetCurrentMapInfo() },
                { "maps", items }
            };
        }

        public static IEnumerator LoadMapCoroutine(int mapNo, Action<Dictionary<string, object>> onDone)
        {
            var studio = global::Studio.Studio.Instance;
            if (studio == null)
            {
                onDone?.Invoke(new Dictionary<string, object> { { "ok", false }, { "error", "Studio not loaded." } });
                yield break;
            }

            bool invoked = false;
            string methodUsed = "";
            try
            {
                // Studio.Instance.AddMap(int _no, bool _wait = false, bool _fade = true)
                if (StudioReflect.InvokeFirst(studio, "AddMap", mapNo, false, false) ||
                    StudioReflect.InvokeFirst(studio, "AddMap", mapNo))
                {
                    invoked = true;
                    methodUsed = "Studio.AddMap";
                }
                else
                {
                    var mapCtrl = GetMapController();
                    if (mapCtrl != null && (StudioReflect.InvokeFirst(mapCtrl, "LoadMap", mapNo) ||
                                            StudioReflect.InvokeFirst(mapCtrl, "LoadMapCoroutine", mapNo)))
                    {
                        invoked = true;
                        methodUsed = "Map.LoadMap";
                    }
                }
            }
            catch (Exception ex)
            {
                onDone?.Invoke(new Dictionary<string, object> { { "ok", false }, { "error", ex.Message } });
                yield break;
            }

            if (!invoked)
            {
                onDone?.Invoke(new Dictionary<string, object> { { "ok", false }, { "error", "Could not invoke Studio map loader." } });
                yield break;
            }

            // Wait up to ~6 seconds for async map scene/item spawn to settle
            float deadline = Time.realtimeSinceStartup + 6.0f;
            var mapCtrlObj = GetMapController();
            int prevCount = studio.dicObjectCtrl != null ? studio.dicObjectCtrl.Count : 0;
            int stableFrames = 0;
            for (int f = 0; f < 6; f++) yield return null;
            while (Time.realtimeSinceStartup < deadline)
            {
                bool loading = mapCtrlObj != null && StudioReflect.GetMember<bool>(mapCtrlObj, "isLoading", false);
                int curMap = studio.sceneInfo != null ? StudioReflect.GetMember<int>(studio.sceneInfo, "map", -1) : -1;
                if (curMap < 0 && mapCtrlObj != null) curMap = StudioReflect.GetMember<int>(mapCtrlObj, "no", -1);
                int curCount = studio.dicObjectCtrl != null ? studio.dicObjectCtrl.Count : 0;
                if (!loading && (curMap == mapNo || mapNo < 0) && curCount == prevCount)
                {
                    stableFrames++;
                    if (stableFrames >= 4) break;
                }
                else
                {
                    stableFrames = 0;
                    prevCount = curCount;
                }
                yield return null;
            }

            SpatialWorldService.InvalidateCache();
            onDone?.Invoke(new Dictionary<string, object>
            {
                { "ok", true },
                { "requestedMapNo", mapNo },
                { "method", methodUsed },
                { "currentMap", GetCurrentMapInfo() }
            });
        }

        public static Dictionary<string, object> ListCharacterCards(string sex, string query, int limit)
        {
            string root = Path.Combine(Paths.GameRootPath, "UserData", "chara");
            var dirs = new List<KeyValuePair<string, string>>();
            string s = (sex ?? "all").Trim().ToLowerInvariant();
            if (s == "all" || s == "female" || s == "f") dirs.Add(new KeyValuePair<string, string>("female", Path.Combine(root, "female")));
            if (s == "all" || s == "male" || s == "m") dirs.Add(new KeyValuePair<string, string>("male", Path.Combine(root, "male")));

            string q = (query ?? string.Empty).Trim();
            var found = new List<Dictionary<string, object>>();
            int cap = Math.Max(1, Math.Min(200, limit <= 0 ? 40 : limit));

            foreach (var pair in dirs)
            {
                if (!Directory.Exists(pair.Value)) continue;
                foreach (var fp in Directory.EnumerateFiles(pair.Value, "*.png", SearchOption.AllDirectories))
                {
                    string fn = Path.GetFileNameWithoutExtension(fp);
                    if (!string.IsNullOrEmpty(q) &&
                        fn.IndexOf(q, StringComparison.OrdinalIgnoreCase) < 0 &&
                        fp.IndexOf(q, StringComparison.OrdinalIgnoreCase) < 0)
                        continue;

                    var fi = new FileInfo(fp);
                    found.Add(new Dictionary<string, object>
                    {
                        { "name", fn },
                        { "sex", pair.Key },
                        { "path", fp },
                        { "sizeBytes", fi.Length },
                        { "modifiedUtc", fi.LastWriteTimeUtc.ToString("yyyy-MM-ddTHH:mm:ssZ") }
                    });
                }
            }

            found.Sort((a, b) => string.CompareOrdinal((string)b["modifiedUtc"], (string)a["modifiedUtc"]));
            int total = found.Count;
            if (found.Count > cap) found = found.GetRange(0, cap);

            return new Dictionary<string, object>
            {
                { "ok", true },
                { "totalMatched", total },
                { "cards", found }
            };
        }

        public static Dictionary<string, object> SpawnCharacter(Dictionary<string, object> req)
        {
            var studio = global::Studio.Studio.Instance;
            if (studio == null) return new Dictionary<string, object> { { "ok", false }, { "error", "Studio not loaded." } };

            string cardPath = StudioReflect.GetString(req, "cardPath", "");
            string sex = StudioReflect.GetString(req, "sex", "female").Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(cardPath) || !File.Exists(cardPath))
                return new Dictionary<string, object> { { "ok", false }, { "error", $"Character card not found: '{cardPath}'" } };

            var beforeKeys = new HashSet<int>(studio.dicObjectCtrl.Keys);
            bool isMale = (sex == "male" || sex == "m") || cardPath.IndexOf("\\male\\", StringComparison.OrdinalIgnoreCase) >= 0;

            try
            {
                if (isMale)
                {
                    bool invoked = StudioReflect.InvokeFirst(studio, "AddMale", cardPath);
                    bool appeared = studio.dicObjectCtrl.Any(kv => !beforeKeys.Contains(kv.Key) && kv.Value is OCIChar);
                    if (!invoked && !appeared)
                        StudioReflect.InvokeStatic(AccessTools.TypeByName("Studio.AddObjectMale"), "Add", cardPath);
                }
                else
                {
                    bool invoked = StudioReflect.InvokeFirst(studio, "AddFemale", cardPath);
                    bool appeared = studio.dicObjectCtrl.Any(kv => !beforeKeys.Contains(kv.Key) && kv.Value is OCIChar);
                    if (!invoked && !appeared)
                        StudioReflect.InvokeStatic(AccessTools.TypeByName("Studio.AddObjectFemale"), "Add", cardPath);
                }
            }
            catch (Exception ex)
            {
                return new Dictionary<string, object> { { "ok", false }, { "error", "Spawn failed: " + ex.Message } };
            }

            int newKey = -1;
            OCIChar newChar = null;
            foreach (var kv in studio.dicObjectCtrl)
            {
                if (!beforeKeys.Contains(kv.Key) && kv.Value is OCIChar c)
                {
                    newKey = kv.Key;
                    newChar = c;
                    break;
                }
            }

            if (newChar == null)
                return new Dictionary<string, object> { { "ok", false }, { "error", "Character did not appear in dicObjectCtrl after spawn." } };

            Vector3 pos = new Vector3(
                StudioReflect.GetFloat(req, "x", 0f),
                StudioReflect.GetFloat(req, "y", 0f),
                StudioReflect.GetFloat(req, "z", 0f));
            float yaw = StudioReflect.GetFloat(req, "yaw", 0f);
            // Avoid HS2 exact-180 degree hip/thigh singularity
            if (Mathf.Abs(Mathf.DeltaAngle(yaw, 180f)) < 0.25f) yaw = 179.5f;

            if (newChar.guideObject != null && newChar.guideObject.changeAmount != null)
            {
                newChar.guideObject.changeAmount.pos = pos;
                newChar.guideObject.changeAmount.rot = new Vector3(0f, yaw, 0f);
            }

            string customName = StudioReflect.GetString(req, "name", "");
            if (!string.IsNullOrEmpty(customName) && newChar.treeNodeObject != null)
                newChar.treeNodeObject.textName = customName;

            SpatialWorldService.InvalidateCache();
            return new Dictionary<string, object>
            {
                { "ok", true },
                { "objectKey", newKey },
                { "object", BuildObjectSummary(newKey, newChar) }
            };
        }

        public static Dictionary<string, object> SearchItems(string query, int groupFilter, int categoryFilter, int limit)
        {
            var info = Info.Instance;
            if (info == null) return new Dictionary<string, object> { { "ok", false }, { "error", "Studio Info not ready." } };

            var dicGroupCat = StudioReflect.GetMemberRaw(info, "dicItemGroupCategory") as IDictionary;
            var dicItemLoad = StudioReflect.GetMemberRaw(info, "dicItemLoadInfo") as IDictionary;
            if (dicGroupCat == null || dicItemLoad == null)
                return new Dictionary<string, object> { { "ok", false }, { "error", "Item catalog tables unavailable." } };

            string q = (query ?? string.Empty).Trim();
            int cap = Math.Max(1, Math.Min(200, limit <= 0 ? 40 : limit));
            var matches = new List<object>();
            int totalScanned = 0;
            int totalMatched = 0;

            foreach (DictionaryEntry gde in dicGroupCat)
            {
                int gId = Convert.ToInt32(gde.Key);
                if (groupFilter >= 0 && gId != groupFilter) continue;
                string gName = StudioReflect.GetMember<string>(gde.Value, "name", $"Group {gId}");
                var dicCat = StudioReflect.GetMemberRaw(gde.Value, "dicCategory") as IDictionary;
                if (!dicItemLoad.Contains(gId)) continue;
                var catItemsMap = dicItemLoad[gId] as IDictionary;
                if (dicCat == null || catItemsMap == null) continue;

                foreach (DictionaryEntry cde in dicCat)
                {
                    int cId = Convert.ToInt32(cde.Key);
                    if (categoryFilter >= 0 && cId != categoryFilter) continue;
                    string cName = StudioReflect.GetMember<string>(cde.Value, "name", $"Category {cId}");
                    if (!catItemsMap.Contains(cId)) continue;
                    var itemMap = catItemsMap[cId] as IDictionary;
                    if (itemMap == null) continue;

                    foreach (DictionaryEntry ide in itemMap)
                    {
                        totalScanned++;
                        int no = Convert.ToInt32(ide.Key);
                        string iName = StudioReflect.GetMember<string>(ide.Value, "name", $"Item #{no}");
                        if (!string.IsNullOrEmpty(q))
                        {
                            bool hit = (iName != null && iName.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0) ||
                                       (cName != null && cName.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0) ||
                                       (gName != null && gName.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0);
                            if (!hit) continue;
                        }
                        totalMatched++;
                        if (matches.Count < cap)
                        {
                            matches.Add(new Dictionary<string, object>
                            {
                                { "group", gId },
                                { "groupName", gName },
                                { "category", cId },
                                { "categoryName", cName },
                                { "no", no },
                                { "name", iName }
                            });
                        }
                    }
                }
            }

            return new Dictionary<string, object>
            {
                { "ok", true },
                { "totalScanned", totalScanned },
                { "totalMatched", totalMatched },
                { "items", matches }
            };
        }

        public static Dictionary<string, object> SpawnItem(Dictionary<string, object> req)
        {
            var studio = global::Studio.Studio.Instance;
            if (studio == null) return new Dictionary<string, object> { { "ok", false }, { "error", "Studio not loaded." } };

            int group = StudioReflect.GetInt(req, "group", 0);
            int category = StudioReflect.GetInt(req, "category", 0);
            int no = StudioReflect.GetInt(req, "no", 0);

            var beforeKeys = new HashSet<int>(studio.dicObjectCtrl.Keys);
            try
            {
                // Fix: Studio.AddItem can create the item in dicObjectCtrl before throwing internally;
                // only fall through to AddObjectItem.Add if NO new OCIItem appeared in dicObjectCtrl!
                bool invoked = StudioReflect.InvokeFirst(studio, "AddItem", group, category, no);
                bool appeared = studio.dicObjectCtrl.Any(kv => !beforeKeys.Contains(kv.Key) && kv.Value is OCIItem);
                if (!invoked && !appeared)
                    StudioReflect.InvokeStatic(AccessTools.TypeByName("Studio.AddObjectItem"), "Add", group, category, no);
            }
            catch (Exception ex)
            {
                return new Dictionary<string, object> { { "ok", false }, { "error", "AddItem failed: " + ex.Message } };
            }

            int newKey = -1;
            OCIItem newItem = null;
            foreach (var kv in studio.dicObjectCtrl)
            {
                if (!beforeKeys.Contains(kv.Key) && kv.Value is OCIItem it)
                {
                    newKey = kv.Key;
                    newItem = it;
                    break;
                }
            }

            if (newItem == null)
                return new Dictionary<string, object> { { "ok", false }, { "error", $"Item ({group}, {category}, {no}) did not spawn." } };

            Vector3 pos = new Vector3(
                StudioReflect.GetFloat(req, "x", 0f),
                StudioReflect.GetFloat(req, "y", 0f),
                StudioReflect.GetFloat(req, "z", 0f));
            float yaw = StudioReflect.GetFloat(req, "yaw", 0f);
            float sc = Mathf.Max(0.01f, StudioReflect.GetFloat(req, "scale", 1f));

            if (newItem.guideObject != null && newItem.guideObject.changeAmount != null)
            {
                newItem.guideObject.changeAmount.pos = pos;
                newItem.guideObject.changeAmount.rot = new Vector3(0f, yaw, 0f);
                newItem.guideObject.changeAmount.scale = new Vector3(sc, sc, sc);
            }

            string customName = StudioReflect.GetString(req, "name", "");
            if (!string.IsNullOrEmpty(customName) && newItem.treeNodeObject != null)
                newItem.treeNodeObject.textName = customName;

            SpatialWorldService.InvalidateCache();
            return new Dictionary<string, object>
            {
                { "ok", true },
                { "objectKey", newKey },
                { "object", BuildObjectSummary(newKey, newItem) }
            };
        }

        public static Dictionary<string, object> SetTransform(Dictionary<string, object> req)
        {
            var studio = global::Studio.Studio.Instance;
            int key = StudioReflect.GetInt(req, "objectKey", -1);
            if (studio == null || !studio.dicObjectCtrl.TryGetValue(key, out var oci) || !StudioReflect.IsValidObject(key, oci))
                return new Dictionary<string, object> { { "ok", false }, { "error", $"Object #{key} not found." } };
            if (oci.guideObject == null || oci.guideObject.changeAmount == null)
                return new Dictionary<string, object> { { "ok", false }, { "error", $"Object #{key} has no GuideObject." } };

            bool rel = StudioReflect.GetBool(req, "relative", false);
            var ca = oci.guideObject.changeAmount;

            if (StudioReflect.TryGetVector3(req, "pos", out var pos))
                ca.pos = rel ? (ca.pos + pos) : pos;
            if (StudioReflect.TryGetVector3(req, "rot", out var rot))
            {
                Vector3 nextRot = rel ? (ca.rot + rot) : rot;
                if (oci is OCIChar && Mathf.Abs(Mathf.DeltaAngle(nextRot.y, 180f)) < 0.25f)
                    nextRot.y = 179.5f;
                ca.rot = nextRot;
            }
            if (StudioReflect.TryGetVector3(req, "scale", out var sc))
                ca.scale = rel ? Vector3.Scale(ca.scale, sc) : sc;

            SpatialWorldService.InvalidateCache();
            return new Dictionary<string, object>
            {
                { "ok", true },
                { "object", BuildObjectSummary(key, oci) }
            };
        }

        public static Dictionary<string, object> SetParent(Dictionary<string, object> req)
        {
            var studio = global::Studio.Studio.Instance;
            int childKey = StudioReflect.GetInt(req, "childKey", -1);
            int parentKey = StudioReflect.GetInt(req, "parentKey", -1);

            if (studio == null || !studio.dicObjectCtrl.TryGetValue(childKey, out var child) || !StudioReflect.IsValidObject(childKey, child))
                return new Dictionary<string, object> { { "ok", false }, { "error", $"Child object #{childKey} not found." } };

            TreeNodeObject parentNode = null;
            if (parentKey >= 0)
            {
                if (!studio.dicObjectCtrl.TryGetValue(parentKey, out var parent) || !StudioReflect.IsValidObject(parentKey, parent))
                    return new Dictionary<string, object> { { "ok", false }, { "error", $"Parent object #{parentKey} not found." } };
                parentNode = parent.treeNodeObject;
            }

            bool ok = false;
            var treeCtrl = StudioReflect.GetMemberRaw(studio, "treeNodeCtrl");
            if (treeCtrl != null)
                ok = StudioReflect.InvokeFirst(treeCtrl, "SetParent", child.treeNodeObject, parentNode);
            if (!ok)
                ok = StudioReflect.InvokeFirst(child.treeNodeObject, "SetParent", parentNode);

            SpatialWorldService.InvalidateCache();
            return new Dictionary<string, object>
            {
                { "ok", ok },
                { "childKey", childKey },
                { "parentKey", StudioReflect.GetParentKey(child) }
            };
        }

        public static Dictionary<string, object> DeleteObject(int key)
        {
            var studio = global::Studio.Studio.Instance;
            if (studio == null || !studio.dicObjectCtrl.TryGetValue(key, out var oci) || oci == null)
                return new Dictionary<string, object> { { "ok", false }, { "error", $"Object #{key} not found." } };

            bool ok = false;
            var treeCtrl = StudioReflect.GetMemberRaw(studio, "treeNodeCtrl");
            if (treeCtrl != null && oci.treeNodeObject != null)
                ok = StudioReflect.InvokeFirst(treeCtrl, "DeleteNode", oci.treeNodeObject);
            if (!ok)
                ok = StudioReflect.InvokeFirst(oci, "OnDelete");

            SpatialWorldService.InvalidateCache();
            return new Dictionary<string, object> { { "ok", ok }, { "deletedKey", key } };
        }

        public static Dictionary<string, object> SetVisibility(int key, bool visible)
        {
            var studio = global::Studio.Studio.Instance;
            if (studio == null || !studio.dicObjectCtrl.TryGetValue(key, out var oci) || oci?.treeNodeObject == null)
                return new Dictionary<string, object> { { "ok", false }, { "error", $"Object #{key} not found." } };

            if (!StudioReflect.InvokeFirst(oci.treeNodeObject, "SetVisible", visible))
                oci.treeNodeObject.visible = visible;

            SpatialWorldService.InvalidateCache();
            return new Dictionary<string, object>
            {
                { "ok", true },
                { "objectKey", key },
                { "visible", oci.treeNodeObject.visible }
            };
        }

        public static Dictionary<string, object> SetCharacterClothes(Dictionary<string, object> req)
        {
            var studio = global::Studio.Studio.Instance;
            int key = StudioReflect.GetInt(req, "objectKey", -1);
            if (studio == null || !studio.dicObjectCtrl.TryGetValue(key, out var oci) || !(oci is OCIChar c))
                return new Dictionary<string, object> { { "ok", false }, { "error", $"Character #{key} not found." } };

            string stateStr = StudioReflect.GetString(req, "state", "dressed").Trim().ToLowerInvariant();
            byte stateVal = 0;
            if (stateStr == "half" || stateStr == "shifted" || stateStr == "1") stateVal = 1;
            else if (stateStr == "undressed" || stateStr == "off" || stateStr == "naked" || stateStr == "2") stateVal = 2;

            int slot = StudioReflect.GetInt(req, "slot", -1);
            if (slot >= 0)
                StudioReflect.InvokeFirst(c, "SetClothesState", slot, stateVal);
            else
                StudioReflect.InvokeFirst(c, "SetClothesStateAll", stateVal);

            if (req.ContainsKey("showAccessories"))
            {
                bool showAcc = StudioReflect.GetBool(req, "showAccessories", true);
                for (int i = 0; i < 20; i++)
                    StudioReflect.InvokeFirst(c, "ShowAccessory", i, showAcc);
            }

            return new Dictionary<string, object>
            {
                { "ok", true },
                { "objectKey", key },
                { "state", stateStr },
                { "slot", slot }
            };
        }

        public static Dictionary<string, object> SaveScene(string filePath)
        {
            var studio = global::Studio.Studio.Instance;
            if (studio == null) return new Dictionary<string, object> { { "ok", false }, { "error", "Studio not loaded." } };

            string target = (filePath ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(target))
            {
                string sceneDir = Path.Combine(Paths.GameRootPath, "UserData", "studio", "scene");
                Directory.CreateDirectory(sceneDir);
                target = Path.Combine(sceneDir, $"MCP_Scene_{DateTime.Now:yyyyMMdd_HHmmss}.png");
            }
            else
            {
                string dir = Path.GetDirectoryName(target);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            }

            bool ok = StudioReflect.InvokeFirst(studio, "SaveScene", target);
            if (!ok)
            {
                // Fallback: sceneInfo.Save(target)
                var sceneInfo = StudioReflect.GetMemberRaw(studio, "sceneInfo");
                if (sceneInfo != null) ok = StudioReflect.InvokeFirst(sceneInfo, "Save", target);
            }

            return new Dictionary<string, object>
            {
                { "ok", ok && File.Exists(target) },
                { "path", target }
            };
        }

        public static Dictionary<string, object> LoadScene(string filePath, bool importMode)
        {
            var studio = global::Studio.Studio.Instance;
            if (studio == null) return new Dictionary<string, object> { { "ok", false }, { "error", "Studio not loaded." } };
            if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath))
                return new Dictionary<string, object> { { "ok", false }, { "error", $"Scene file not found: '{filePath}'" } };

            if (!importMode)
                SpatialWorldService.InvalidateCache();

            bool ok = importMode
                ? StudioReflect.InvokeFirst(studio, "ImportScene", filePath)
                : (StudioReflect.InvokeFirst(studio, "LoadScene", filePath) ||
                   StudioReflect.InvokeFirst(studio, "LoadSceneCoroutine", filePath));

            SpatialWorldService.InvalidateCache();
            return new Dictionary<string, object>
            {
                { "ok", ok },
                { "path", filePath },
                { "importMode", importMode }
            };
        }
    }
}
