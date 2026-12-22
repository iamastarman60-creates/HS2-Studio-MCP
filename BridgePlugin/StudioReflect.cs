using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using HarmonyLib;
using Studio;
using UnityEngine;

namespace HS2_Studio_MCP
{
    internal sealed class EcosystemStatus
    {
        public bool HasPoseAliveStudio;
        public bool HasAutomaticStudio;
        public bool HasTimeline;
        public bool HasVideoExport;
        public bool HasFkIk;
        public bool HasNodesConstraints;
        public bool HasMaterialEditor;
        public bool HasHS2PE;
        public bool HasABMX;

        public Dictionary<string, object> ToDict()
        {
            return new Dictionary<string, object>
            {
                { "poseAliveStudio", HasPoseAliveStudio },
                { "automaticStudio", HasAutomaticStudio },
                { "timeline", HasTimeline },
                { "videoExport", HasVideoExport },
                { "fkik", HasFkIk },
                { "nodesConstraints", HasNodesConstraints },
                { "materialEditor", HasMaterialEditor },
                { "hs2pe", HasHS2PE },
                { "abmx", HasABMX }
            };
        }
    }

    internal static class StudioReflect
    {
        private static readonly Dictionary<string, MethodInfo> MethodCache = new Dictionary<string, MethodInfo>();
        private static readonly Dictionary<string, PropertyInfo> PropCache = new Dictionary<string, PropertyInfo>();
        private static readonly Dictionary<string, FieldInfo> FieldCache = new Dictionary<string, FieldInfo>();

        public static EcosystemStatus DetectEcosystem()
        {
            var st = new EcosystemStatus();
            try
            {
                var asms = AppDomain.CurrentDomain.GetAssemblies();
                for (int i = 0; i < asms.Length; i++)
                {
                    string name = asms[i].GetName().Name ?? string.Empty;
                    if (string.Equals(name, "PoseAliveStudio", StringComparison.OrdinalIgnoreCase)) st.HasPoseAliveStudio = true;
                    if (string.Equals(name, "AutomaticStudio", StringComparison.OrdinalIgnoreCase)) st.HasAutomaticStudio = true;
                    if (string.Equals(name, "Timeline", StringComparison.OrdinalIgnoreCase)) st.HasTimeline = true;
                    if (string.Equals(name, "VideoExport", StringComparison.OrdinalIgnoreCase)) st.HasVideoExport = true;
                    if (name.IndexOf("FKIK", StringComparison.OrdinalIgnoreCase) >= 0) st.HasFkIk = true;
                    if (name.IndexOf("NodesConstraints", StringComparison.OrdinalIgnoreCase) >= 0) st.HasNodesConstraints = true;
                    if (name.IndexOf("MaterialEditor", StringComparison.OrdinalIgnoreCase) >= 0) st.HasMaterialEditor = true;
                    if (string.Equals(name, "HS2PE", StringComparison.OrdinalIgnoreCase)) st.HasHS2PE = true;
                    if (string.Equals(name, "HS2ABMX", StringComparison.OrdinalIgnoreCase)) st.HasABMX = true;
                }
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogDebug("DetectEcosystem error: " + ex.Message);
            }
            return st;
        }

        public static bool InvokeFirst(object target, string methodName, out object result, params object[] args)
        {
            result = null;
            if (target == null) return false;
            var type = target.GetType();
            var key = $"{type.FullName}.{methodName}({args.Length})";

            if (!MethodCache.TryGetValue(key, out var mi))
            {
                foreach (var c in type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (c.Name != methodName) continue;
                    var ps = c.GetParameters();
                    if (ps.Length >= args.Length && CountRequired(ps) <= args.Length)
                    {
                        mi = c;
                        break;
                    }
                }
                MethodCache[key] = mi;
            }

            if (mi == null) return false;
            try
            {
                var ps = mi.GetParameters();
                var finalArgs = new object[ps.Length];
                for (int i = 0; i < ps.Length; i++)
                {
                    if (i < args.Length)
                        finalArgs[i] = ConvertArg(args[i], ps[i].ParameterType);
                    else
                        finalArgs[i] = ps[i].HasDefaultValue ? ps[i].DefaultValue : GetDefault(ps[i].ParameterType);
                }
                result = mi.Invoke(target, finalArgs);
                return true;
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogDebug($"StudioReflect.InvokeFirst({key}) failed: {ex.Message}");
                return false;
            }
        }

        public static bool InvokeFirst(object target, string methodName, params object[] args)
        {
            return InvokeFirst(target, methodName, out _, args);
        }

        public static object InvokeStatic(Type type, string methodName, params object[] args)
        {
            if (type == null) return null;
            var key = $"static:{type.FullName}.{methodName}({args.Length})";
            if (!MethodCache.TryGetValue(key, out var mi))
            {
                foreach (var c in type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
                {
                    if (c.Name != methodName) continue;
                    var ps = c.GetParameters();
                    if (ps.Length >= args.Length && CountRequired(ps) <= args.Length)
                    {
                        mi = c;
                        break;
                    }
                }
                MethodCache[key] = mi;
            }
            if (mi == null) return null;
            try
            {
                var ps = mi.GetParameters();
                var finalArgs = new object[ps.Length];
                for (int i = 0; i < ps.Length; i++)
                {
                    if (i < args.Length)
                        finalArgs[i] = ConvertArg(args[i], ps[i].ParameterType);
                    else
                        finalArgs[i] = ps[i].HasDefaultValue ? ps[i].DefaultValue : GetDefault(ps[i].ParameterType);
                }
                return mi.Invoke(null, finalArgs);
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogDebug($"StudioReflect.InvokeStatic({key}) failed: {ex.Message}");
                return null;
            }
        }

        public static object GetMemberRaw(object target, string memberName)
        {
            if (target == null) return null;
            var type = target.GetType();
            var key = $"{type.FullName}.{memberName}";

            if (!PropCache.TryGetValue(key, out var pi))
            {
                pi = AccessTools.Property(type, memberName);
                PropCache[key] = pi;
            }
            if (pi != null)
            {
                try { return pi.GetValue(target, null); } catch { }
            }

            if (!FieldCache.TryGetValue(key, out var fi))
            {
                fi = AccessTools.Field(type, memberName);
                FieldCache[key] = fi;
            }
            if (fi != null)
            {
                try { return fi.GetValue(target); } catch { }
            }
            return null;
        }

        public static T GetMember<T>(object target, string memberName, T fallback = default)
        {
            var val = GetMemberRaw(target, memberName);
            if (val == null) return fallback;
            if (val is T typed) return typed;
            try { return (T)Convert.ChangeType(val, typeof(T), CultureInfo.InvariantCulture); }
            catch { return fallback; }
        }

        public static bool SetMember(object target, string memberName, object value)
        {
            if (target == null) return false;
            var type = target.GetType();
            var key = $"{type.FullName}.{memberName}";

            if (!PropCache.TryGetValue(key, out var pi))
            {
                pi = AccessTools.Property(type, memberName);
                PropCache[key] = pi;
            }
            if (pi != null && pi.CanWrite)
            {
                try
                {
                    pi.SetValue(target, ConvertArg(value, pi.PropertyType), null);
                    return true;
                }
                catch { }
            }

            if (!FieldCache.TryGetValue(key, out var fi))
            {
                fi = AccessTools.Field(type, memberName);
                FieldCache[key] = fi;
            }
            if (fi != null)
            {
                try
                {
                    fi.SetValue(target, ConvertArg(value, fi.FieldType));
                    return true;
                }
                catch { }
            }
            return false;
        }

        private static int CountRequired(ParameterInfo[] ps)
        {
            int count = 0;
            for (int i = 0; i < ps.Length; i++)
                if (!ps[i].IsOptional && !ps[i].HasDefaultValue) count++;
            return count;
        }

        private static object ConvertArg(object val, Type targetType)
        {
            if (val == null) return GetDefault(targetType);
            if (targetType.IsInstanceOfType(val)) return val;
            if (targetType.IsEnum)
            {
                if (val is string s) return Enum.Parse(targetType, s, true);
                return Enum.ToObject(targetType, Convert.ToInt32(val, CultureInfo.InvariantCulture));
            }
            try { return Convert.ChangeType(val, targetType, CultureInfo.InvariantCulture); }
            catch { return val; }
        }

        private static object GetDefault(Type t) => t.IsValueType ? Activator.CreateInstance(t) : null;

        // ---- Studio object validators & metadata ----

        public static bool IsValidObject(int key, ObjectCtrlInfo oci)
        {
            if (oci == null || oci.treeNodeObject == null) return false;
            var dic = global::Studio.Studio.Instance?.dicObjectCtrl;
            if (dic == null || !dic.TryGetValue(key, out var cur) || !ReferenceEquals(cur, oci)) return false;
            if (oci is OCIChar c) return c.charInfo != null && c.charInfo.gameObject != null;
            if (oci is OCIItem it) return it.objectItem != null;
            if (oci is OCILight l)
            {
                try { return l.light != null; } catch { return false; }
            }
            return oci.guideObject != null;
        }

        public static string GetObjectKind(ObjectCtrlInfo oci)
        {
            if (oci is OCIChar) return "character";
            if (oci is OCIItem) return "item";
            if (oci is OCILight) return "light";
            if (oci is OCIFolder) return "folder";
            if (oci is OCIRoute) return "route";
            return oci != null ? oci.GetType().Name : "unknown";
        }

        public static string GetDisplayName(ObjectCtrlInfo oci, int key)
        {
            if (oci?.treeNodeObject != null && !string.IsNullOrEmpty(oci.treeNodeObject.textName))
                return oci.treeNodeObject.textName;
            if (oci is OCIChar c && c.charInfo?.fileParam != null && !string.IsNullOrEmpty(c.charInfo.fileParam.fullname))
                return c.charInfo.fileParam.fullname;
            return $"{GetObjectKind(oci)}_{key}";
        }

        public static int GetParentKey(ObjectCtrlInfo oci)
        {
            if (oci?.treeNodeObject?.parent == null) return -1;
            var dic = global::Studio.Studio.Instance?.dicObjectCtrl;
            if (dic == null) return -1;
            foreach (var kv in dic)
            {
                if (kv.Value != null && ReferenceEquals(kv.Value.treeNodeObject, oci.treeNodeObject.parent))
                    return kv.Key;
            }
            return -1;
        }

        // ---- JSON request parsing helpers ----

        public static string GetString(Dictionary<string, object> d, string key, string def = "")
        {
            if (d == null || !d.TryGetValue(key, out var v) || v == null) return def;
            return Convert.ToString(v, CultureInfo.InvariantCulture) ?? def;
        }

        public static int GetInt(Dictionary<string, object> d, string key, int def = 0)
        {
            if (d == null || !d.TryGetValue(key, out var v) || v == null) return def;
            try { return Convert.ToInt32(v, CultureInfo.InvariantCulture); } catch { return def; }
        }

        public static float GetFloat(Dictionary<string, object> d, string key, float def = 0f)
        {
            if (d == null || !d.TryGetValue(key, out var v) || v == null) return def;
            try { return Convert.ToSingle(v, CultureInfo.InvariantCulture); } catch { return def; }
        }

        public static bool GetBool(Dictionary<string, object> d, string key, bool def = false)
        {
            if (d == null || !d.TryGetValue(key, out var v) || v == null) return def;
            if (v is bool b) return b;
            if (v is string s)
            {
                if (bool.TryParse(s, out bool parsed)) return parsed;
                return s == "1";
            }
            try { return Convert.ToInt32(v, CultureInfo.InvariantCulture) != 0; } catch { return def; }
        }

        public static bool TryGetVector3(Dictionary<string, object> d, string key, out Vector3 vec)
        {
            vec = Vector3.zero;
            if (d == null || !d.TryGetValue(key, out var v) || v == null) return false;
            if (v is IList list && list.Count >= 3)
            {
                try
                {
                    vec = new Vector3(
                        Convert.ToSingle(list[0], CultureInfo.InvariantCulture),
                        Convert.ToSingle(list[1], CultureInfo.InvariantCulture),
                        Convert.ToSingle(list[2], CultureInfo.InvariantCulture));
                    return true;
                }
                catch { return false; }
            }
            return false;
        }

        public static List<int> GetIntList(Dictionary<string, object> d, string key)
        {
            var outList = new List<int>();
            if (d == null || !d.TryGetValue(key, out var v) || v == null) return outList;
            if (v is IList list)
            {
                for (int i = 0; i < list.Count; i++)
                {
                    try { outList.Add(Convert.ToInt32(list[i], CultureInfo.InvariantCulture)); } catch { }
                }
            }
            return outList;
        }

        public static bool TryParseColor(object raw, out Color col)
        {
            col = Color.white;
            if (raw == null) return false;
            if (raw is string s)
            {
                s = s.Trim();
                if (!s.StartsWith("#")) s = "#" + s;
                return ColorUtility.TryParseHtmlString(s, out col);
            }
            if (raw is IList list && list.Count >= 3)
            {
                try
                {
                    float r = Convert.ToSingle(list[0], CultureInfo.InvariantCulture);
                    float g = Convert.ToSingle(list[1], CultureInfo.InvariantCulture);
                    float b = Convert.ToSingle(list[2], CultureInfo.InvariantCulture);
                    float a = list.Count >= 4 ? Convert.ToSingle(list[3], CultureInfo.InvariantCulture) : 1f;
                    if (r > 1f || g > 1f || b > 1f) { r /= 255f; g /= 255f; b /= 255f; if (a > 1f) a /= 255f; }
                    col = new Color(Mathf.Clamp01(r), Mathf.Clamp01(g), Mathf.Clamp01(b), Mathf.Clamp01(a));
                    return true;
                }
                catch { return false; }
            }
            return false;
        }

        public static List<object> Vec3List(Vector3 v, int decimals = 4)
        {
            return new List<object>
            {
                Math.Round(v.x, decimals),
                Math.Round(v.y, decimals),
                Math.Round(v.z, decimals)
            };
        }
    }
}
