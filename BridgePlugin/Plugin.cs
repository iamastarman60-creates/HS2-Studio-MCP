using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BepInEx;
using BepInEx.Logging;
using KKAPI;
using KKAPI.Studio;
using UnityEngine;

namespace HS2_Studio_MCP
{
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    [BepInProcess("StudioNEOV2")]
    [BepInDependency(KoikatuAPI.GUID, KoikatuAPI.VersionConst)]
    [BepInDependency("com.posealivestudio.hs2", BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency("com.iamastarman60-creates.hs2.automaticstudio", BepInDependency.DependencyFlags.SoftDependency)]
    public sealed class Plugin : BaseUnityPlugin
    {
        public const string PluginGuid = "com.hs2.studio.mcp";
        public const string PluginName = "HS2 Studio MCP Director";
        public const string PluginVersion = "1.0.2";
        public const int Port = 9895;

        internal static Plugin Instance { get; private set; }
        internal static ManualLogSource Log { get; private set; }
        internal static EcosystemStatus Ecosystem { get; private set; }

        private HttpListener _listener;
        private Thread _httpThread;
        private volatile bool _running;
        private int _heavyOpInFlight;
        private readonly ConcurrentQueue<Action> _mainQueue = new ConcurrentQueue<Action>();

        private void Awake()
        {
            Instance = this;
            Log = Logger;
            Ecosystem = StudioReflect.DetectEcosystem();

            StudioAPI.StudioLoadedChanged += (_, __) =>
            {
                if (StudioAPI.StudioLoaded)
                {
                    Ecosystem = StudioReflect.DetectEcosystem();
                    SpatialWorldService.InvalidateCache();
                    bool tlReg = TimelineDirectorBridge.TryRegister();
                    Log.LogInfo($"{PluginName} v{PluginVersion} ready on http://127.0.0.1:{Port} (PoseAlive={Ecosystem.HasPoseAliveStudio}, AutoStudio={Ecosystem.HasAutomaticStudio}, Timeline={Ecosystem.HasTimeline}, CamTrackReg={tlReg}, VideoExport={Ecosystem.HasVideoExport})");
                }
            };

            StartHttpServer();
            Log.LogInfo($"{PluginName} v{PluginVersion} HTTP bridge listening on 127.0.0.1:{Port}");
        }

        private void Update()
        {
            int processed = 0;
            while (processed < 16 && _mainQueue.TryDequeue(out var act))
            {
                processed++;
                try { act(); }
                catch (Exception ex) { Log.LogError("MainQueue error: " + ex); }
            }
            if (StudioAPI.StudioLoaded)
            {
                float dt = Mathf.Min(Time.deltaTime, 0.1f);
                try { CameraDirectorService.Update(dt); }
                catch (Exception ex) { Log.LogDebug("CameraDirectorService.Update: " + ex.Message); }
                try { CameraCaptureService.TickLiveShowcaseCamera(dt); }
                catch (Exception ex) { Log.LogDebug("CameraCaptureService.TickLiveShowcaseCamera: " + ex.Message); }
            }
        }

        private void LateUpdate()
        {
            if (!StudioAPI.StudioLoaded) return;
            try { TimelineDirectorBridge.TickLateUpdate(); }
            catch (Exception ex) { Log.LogDebug("TimelineDirectorBridge.TickLateUpdate: " + ex.Message); }
        }

        private void OnDestroy()
        {
            _running = false;
            try { _listener?.Stop(); _listener?.Close(); } catch { }
            try { _httpThread?.Join(500); } catch { }
        }

        private void StartHttpServer()
        {
            try
            {
                _listener = new HttpListener();
                _listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
                _listener.Start();
                _running = true;
                _httpThread = new Thread(HttpLoop) { IsBackground = true, Name = "HS2_Studio_MCP_HTTP" };
                _httpThread.Start();
            }
            catch (Exception ex)
            {
                Log.LogError($"Failed to bind HTTP listener on port {Port}: {ex.Message}");
            }
        }

        private void HttpLoop()
        {
            while (_running && _listener != null && _listener.IsListening)
            {
                HttpListenerContext ctx = null;
                try { ctx = _listener.GetContext(); }
                catch { if (!_running) break; continue; }

                if (ctx == null) continue;
                ThreadPool.QueueUserWorkItem(_ => HandleContext(ctx));
            }
        }

        private void HandleContext(HttpListenerContext ctx)
        {
            bool heavySlotAcquired = false;
            try
            {
                string path = (ctx.Request.Url?.AbsolutePath ?? "/").TrimEnd('/');
                if (string.IsNullOrEmpty(path)) path = "/";

                var query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (string k in ctx.Request.QueryString.AllKeys)
                {
                    if (!string.IsNullOrEmpty(k))
                        query[k] = ctx.Request.QueryString[k] ?? string.Empty;
                }

                Dictionary<string, object> body = null;
                if (ctx.Request.HttpMethod == "POST" && ctx.Request.HasEntityBody)
                {
                    using (var sr = new StreamReader(ctx.Request.InputStream, Encoding.UTF8))
                    {
                        string raw = sr.ReadToEnd();
                        body = MiniJson.Deserialize(raw) as Dictionary<string, object>;
                    }
                }
                if (body == null) body = new Dictionary<string, object>();

                // Binary PNG endpoint
                if (path == "/capture/viewport")
                {
                    bool hideUi = !query.TryGetValue("hide_ui", out var hVal) || !string.Equals(hVal, "false", StringComparison.OrdinalIgnoreCase);
                    byte[] png = RunOnMainCoroutine<byte[]>(cb => CameraCaptureService.CaptureViewportCoroutine(hideUi, cb), 15000);
                    if (png == null || png.Length == 0)
                    {
                        WriteJson(ctx.Response, 500, new Dictionary<string, object> { { "ok", false }, { "error", "Viewport capture failed." } });
                        return;
                    }
                    ctx.Response.StatusCode = 200;
                    ctx.Response.ContentType = "image/png";
                    ctx.Response.ContentLength64 = png.Length;
                    ctx.Response.OutputStream.Write(png, 0, png.Length);
                    return;
                }

                // Single-flight heavy scene/map load endpoints
                if (path == "/scene/load")
                {
                    if (Interlocked.CompareExchange(ref _heavyOpInFlight, 1, 0) != 0)
                    {
                        WriteJson(ctx.Response, 409, new Dictionary<string, object> { { "ok", false }, { "error", "Another scene or map load is already in progress. Please wait for it to finish." } });
                        return;
                    }
                    heavySlotAcquired = true;
                    string filePath = StudioReflect.GetString(body, "filePath", "");
                    bool importMode = StudioReflect.GetBool(body, "importMode", false);
                    var loadRes = RunOnMain(() => SceneAssemblerService.LoadScene(filePath, importMode), 90000);
                    WriteJson(ctx.Response, 200, loadRes);
                    return;
                }

                // Async map-load coroutine endpoint
                if (path == "/map/load")
                {
                    if (Interlocked.CompareExchange(ref _heavyOpInFlight, 1, 0) != 0)
                    {
                        WriteJson(ctx.Response, 409, new Dictionary<string, object> { { "ok", false }, { "error", "Another scene or map load is already in progress. Please wait for it to finish." } });
                        return;
                    }
                    heavySlotAcquired = true;
                    int mapNo = StudioReflect.GetInt(body, "mapNo", -1);
                    var mapRes = RunOnMainCoroutine<Dictionary<string, object>>(cb => SceneAssemblerService.LoadMapCoroutine(mapNo, cb), 30000);
                    WriteJson(ctx.Response, 200, mapRes ?? new Dictionary<string, object> { { "ok", false }, { "error", "Map load timed out." } });
                    return;
                }

                // Async Live Showcase PoseAlive coroutines (live UI tab/drawer/auto-scroll + smooth slider glide + auto-zoom camera!)
                if (path == "/posealive/init_natural_pose")
                {
                    var r = RunOnMainCoroutine<Dictionary<string, object>>(cb => PoseAliveAdapter.InitNaturalPoseCoroutine(body, cb), 15000);
                    WriteJson(ctx.Response, 200, r ?? new Dictionary<string, object> { { "ok", false }, { "error", "Init natural pose timed out." } });
                    return;
                }
                if (path == "/posealive/sculpt_pose")
                {
                    var r = RunOnMainCoroutine<Dictionary<string, object>>(cb => PoseAliveAdapter.SculptPoseCoroutine(body, cb), 15000);
                    WriteJson(ctx.Response, 200, r ?? new Dictionary<string, object> { { "ok", false }, { "error", "Sculpt pose timed out." } });
                    return;
                }
                if (path == "/posealive/hand_grip")
                {
                    var r = RunOnMainCoroutine<Dictionary<string, object>>(cb => PoseAliveAdapter.SetHandGripCoroutine(body, cb), 15000);
                    WriteJson(ctx.Response, 200, r ?? new Dictionary<string, object> { { "ok", false }, { "error", "Hand grip timed out." } });
                    return;
                }
                if (path == "/posealive/face_preset")
                {
                    var r = RunOnMainCoroutine<Dictionary<string, object>>(cb => PoseAliveAdapter.SetFacePresetCoroutine(body, cb), 15000);
                    WriteJson(ctx.Response, 200, r ?? new Dictionary<string, object> { { "ok", false }, { "error", "Face preset timed out." } });
                    return;
                }
                if (path == "/posealive/align_actors")
                {
                    var r = RunOnMainCoroutine<Dictionary<string, object>>(cb => PoseAliveAdapter.AlignActorsCoroutine(body, cb), 15000);
                    WriteJson(ctx.Response, 200, r ?? new Dictionary<string, object> { { "ok", false }, { "error", "Align actors timed out." } });
                    return;
                }
                if (path == "/posealive/mount")
                {
                    var r = RunOnMainCoroutine<Dictionary<string, object>>(cb => PoseAliveAdapter.ManageMountCoroutine(body, cb), 15000);
                    WriteJson(ctx.Response, 200, r ?? new Dictionary<string, object> { { "ok", false }, { "error", "Mount timed out." } });
                    return;
                }
                if (path == "/posealive/head_aim")
                {
                    var r = RunOnMainCoroutine<Dictionary<string, object>>(cb => PoseAliveAdapter.SetHeadAimCoroutine(body, cb), 15000);
                    WriteJson(ctx.Response, 200, r ?? new Dictionary<string, object> { { "ok", false }, { "error", "Head aim timed out." } });
                    return;
                }
                if (path == "/posealive/pin_feet")
                {
                    var r = RunOnMainCoroutine<Dictionary<string, object>>(cb => PoseAliveAdapter.PinFeetOrManagePinsCoroutine(body, cb), 15000);
                    WriteJson(ctx.Response, 200, r ?? new Dictionary<string, object> { { "ok", false }, { "error", "Pin feet timed out." } });
                    return;
                }
                if (path == "/posealive/pin_limb")
                {
                    var r = RunOnMainCoroutine<Dictionary<string, object>>(cb => PoseAliveAdapter.PinLimbCoroutine(body, cb), 15000);
                    WriteJson(ctx.Response, 200, r ?? new Dictionary<string, object> { { "ok", false }, { "error", "Pin limb timed out." } });
                    return;
                }
                if (path == "/posealive/life")
                {
                    var r = RunOnMainCoroutine<Dictionary<string, object>>(cb => PoseAliveAdapter.SetProceduralLifeCoroutine(body, cb), 15000);
                    WriteJson(ctx.Response, 200, r ?? new Dictionary<string, object> { { "ok", false }, { "error", "Procedural life timed out." } });
                    return;
                }
                if (path == "/posealive/keypose")
                {
                    var r = RunOnMainCoroutine<Dictionary<string, object>>(cb => PoseAliveAdapter.ControlKeyPosesCoroutine(body, cb), 15000);
                    WriteJson(ctx.Response, 200, r ?? new Dictionary<string, object> { { "ok", false }, { "error", "KeyPose timed out." } });
                    return;
                }
                if (path == "/posealive/posebridge/import")
                {
                    var r = RunOnMainCoroutine<Dictionary<string, object>>(cb => PoseAliveAdapter.ImportPoseBridgeCoroutine(body, cb), 20000);
                    WriteJson(ctx.Response, 200, r ?? new Dictionary<string, object> { { "ok", false }, { "error", "PoseBridge import timed out." } });
                    return;
                }
                if (path == "/posealive/posebridge/control")
                {
                    var r = RunOnMainCoroutine<Dictionary<string, object>>(cb => PoseAliveAdapter.ControlPoseBridgeCoroutine(body, cb), 15000);
                    WriteJson(ctx.Response, 200, r ?? new Dictionary<string, object> { { "ok", false }, { "error", "PoseBridge control timed out." } });
                    return;
                }

                // Async multi-timestamp Storyboard Contact Sheet capture coroutine
                if (path == "/capture/storyboard_strip")
                {
                    var tsList = new List<float>();
                    if (body.TryGetValue("timestamps", out var rawTs) && rawTs is System.Collections.IList il)
                    {
                        for (int i = 0; i < il.Count && tsList.Count < 6; i++)
                        {
                            try { tsList.Add(Convert.ToSingle(il[i], System.Globalization.CultureInfo.InvariantCulture)); } catch { }
                        }
                    }
                    if (tsList.Count == 0) tsList.Add(0f);
                    bool hideUi = StudioReflect.GetBool(body, "hideUi", true);
                    bool restoreCam = StudioReflect.GetBool(body, "restoreCamera", true);
                    var stripRes = RunOnMainCoroutine<Dictionary<string, object>>(
                        cb => CameraCaptureService.CaptureStoryboardStripCoroutine(tsList, hideUi, restoreCam, cb),
                        30000);
                    WriteJson(ctx.Response, 200, stripRes ?? new Dictionary<string, object> { { "ok", false }, { "error", "Storyboard strip capture timed out." } });
                    return;
                }

                // Synchronous Unity main-thread dispatch for all other endpoints
                var result = RunOnMain(() => DispatchRoute(path, query, body), 20000);
                WriteJson(ctx.Response, 200, result);
            }
            catch (TimeoutException tex)
            {
                try
                {
                    WriteJson(ctx.Response, 504, new Dictionary<string, object>
                    {
                        { "ok", false },
                        { "error", tex.Message }
                    });
                }
                catch { }
            }
            catch (Exception ex)
            {
                try
                {
                    WriteJson(ctx.Response, 500, new Dictionary<string, object>
                    {
                        { "ok", false },
                        { "error", ex.Message }
                    });
                }
                catch { }
            }
            finally
            {
                if (heavySlotAcquired)
                    Volatile.Write(ref _heavyOpInFlight, 0);
                try { ctx?.Response?.Close(); } catch { }
            }
        }

        private Dictionary<string, object> DispatchRoute(string path, Dictionary<string, string> q, Dictionary<string, object> body)
        {
            if (path == "/ping")
            {
                var studio = global::Studio.Studio.Instance;
                int objCount = studio?.dicObjectCtrl != null ? studio.dicObjectCtrl.Count : 0;
                return new Dictionary<string, object>
                {
                    { "ok", true },
                    { "plugin", PluginName },
                    { "guid", PluginGuid },
                    { "version", PluginVersion },
                    { "port", Port },
                    { "studioLoaded", StudioAPI.StudioLoaded && studio != null },
                    { "objectCount", objCount },
                    { "ecosystem", (Ecosystem ?? StudioReflect.DetectEcosystem()).ToDict() }
                };
            }

            if (!StudioAPI.StudioLoaded || global::Studio.Studio.Instance == null)
                return new Dictionary<string, object> { { "ok", false }, { "error", "StudioNEOV2 is not fully loaded yet." } };

            if (path == "/scene/manifest")
                return SceneAssemblerService.GetSceneManifest();

            if (path == "/catalog/maps")
                return SceneAssemblerService.ListMaps(GetQ(q, "query", ""), GetQInt(q, "limit", 40));

            if (path == "/catalog/characters")
                return SceneAssemblerService.ListCharacterCards(GetQ(q, "sex", "all"), GetQ(q, "query", ""), GetQInt(q, "limit", 40));

            if (path == "/catalog/items")
                return SceneAssemblerService.SearchItems(GetQ(q, "query", ""), GetQInt(q, "group", -1), GetQInt(q, "category", -1), GetQInt(q, "limit", 40));

            if (path == "/object/spawn_character")
                return SceneAssemblerService.SpawnCharacter(body);

            if (path == "/object/spawn_item")
                return SceneAssemblerService.SpawnItem(body);

            if (path == "/object/transform")
                return SceneAssemblerService.SetTransform(body);

            if (path == "/object/parent")
                return SceneAssemblerService.SetParent(body);

            if (path == "/object/delete")
                return SceneAssemblerService.DeleteObject(StudioReflect.GetInt(body, "objectKey", -1));

            if (path == "/object/visibility")
                return SceneAssemblerService.SetVisibility(StudioReflect.GetInt(body, "objectKey", -1), StudioReflect.GetBool(body, "visible", true));

            if (path == "/character/clothes")
                return SceneAssemblerService.SetCharacterClothes(body);

            if (path == "/scene/save")
                return SceneAssemblerService.SaveScene(StudioReflect.GetString(body, "filePath", ""));

            if (path == "/scene/load")
                return SceneAssemblerService.LoadScene(StudioReflect.GetString(body, "filePath", ""), StudioReflect.GetBool(body, "importMode", false));

            if (path == "/spatial/manifest")
                return SpatialWorldService.GetSpatialManifest(!string.Equals(GetQ(q, "include_map_bounds", "true"), "false", StringComparison.OrdinalIgnoreCase));

            if (path == "/spatial/place_on_surface")
                return SpatialWorldService.PlaceOnSurface(body);

            if (path == "/spatial/collisions")
                return SpatialWorldService.CheckCollisions(GetQFloat(q, "margin", 0.25f), string.Equals(GetQ(q, "include_prop_pairs", "false"), "true", StringComparison.OrdinalIgnoreCase));

            if (path == "/spatial/line_of_sight")
            {
                if (!StudioReflect.TryGetVector3(body, "fromPos", out var fromPos) ||
                    !StudioReflect.TryGetVector3(body, "toPos", out var toPos))
                    return new Dictionary<string, object> { { "ok", false }, { "error", "Provide fromPos and toPos as [x,y,z]." } };
                var ignore = new HashSet<int>(StudioReflect.GetIntList(body, "ignoreKeys"));
                return SpatialWorldService.CheckLineOfSight(fromPos, toPos, ignore);
            }

            if (path == "/camera/set")
            {
                if (!StudioReflect.TryGetVector3(body, "pos", out var pos) ||
                    !StudioReflect.TryGetVector3(body, "target", out var target))
                    return new Dictionary<string, object> { { "ok", false }, { "error", "Provide pos and target as [x,y,z]." } };
                return CameraCaptureService.SetCamera(pos, target, StudioReflect.GetFloat(body, "fov", 35f), StudioReflect.GetFloat(body, "roll", 0f));
            }

            if (path == "/camera/frame_shot")
                return CameraCaptureService.FrameShot(body);

            if (path == "/viewport/guides")
                return CameraCaptureService.SetViewportGuidesVisible(StudioReflect.GetBool(body, "visible", false));

            // ---- Phase 2: Actor Arbitration ----
            if (path == "/arbitration/state")
                return ActorArbitrator.GetState();

            // ---- Phase 2: AutomaticStudio Native Adapter ----
            if (path == "/auto/animations")
                return AutomaticStudioAdapter.SearchAnimations(GetQ(q, "query", ""), GetQ(q, "group", ""), GetQInt(q, "limit", 40));

            if (path == "/auto/play_animation")
                return AutomaticStudioAdapter.PlayAnimation(body);

            if (path == "/auto/poses")
                return AutomaticStudioAdapter.SearchPoses(GetQ(q, "query", ""), GetQ(q, "folder", ""), GetQInt(q, "limit", 40));

            if (path == "/auto/apply_pose")
                return AutomaticStudioAdapter.ApplyPose(body);

            if (path == "/auto/expression")
                return AutomaticStudioAdapter.SetExpression(body);

            if (path == "/auto/lighting_rig")
                return AutomaticStudioAdapter.ApplyLightingRig(body);

            if (path == "/auto/environment")
                return AutomaticStudioAdapter.SetEnvironment(body);

            if (path == "/auto/sequence/build")
                return AutomaticStudioAdapter.BuildSequence(body);

            if (path == "/auto/sequence/control")
                return AutomaticStudioAdapter.ControlSequence(body);

            // ---- Phase 2: PoseAliveStudio Native Adapter ----
            if (path == "/posealive/status")
                return PoseAliveAdapter.GetStatus();

            if (path == "/posealive/align_actors")
                return PoseAliveAdapter.AlignActors(body);

            if (path == "/posealive/mount")
                return PoseAliveAdapter.ManageMount(body);

            if (path == "/posealive/head_aim")
                return PoseAliveAdapter.SetHeadAim(body);

            if (path == "/posealive/pin_feet")
                return PoseAliveAdapter.PinFeetOrManagePins(body);

            if (path == "/posealive/pin_limb")
                return PoseAliveAdapter.PinLimb(body);

            if (path == "/posealive/hand_grip")
                return PoseAliveAdapter.SetHandGrip(body);

            if (path == "/posealive/face_preset")
                return PoseAliveAdapter.SetFacePreset(body);

            if (path == "/posealive/life")
                return PoseAliveAdapter.SetProceduralLife(body);

            if (path == "/posealive/sculpt_pose")
                return PoseAliveAdapter.SculptPose(body);

            if (path == "/posealive/keypose")
                return PoseAliveAdapter.ControlKeyPoses(body);

            // ---- Phase 5 (v0.5.0): Native PoseBridge v3 Biomechanical Motion Engine ----
            if (path == "/posealive/posebridge/files")
                return PoseAliveAdapter.ListPoseBridgeFiles();

            if (path == "/posealive/posebridge/import")
                return PoseAliveAdapter.ImportPoseBridge(body);

            if (path == "/posealive/posebridge/control")
                return PoseAliveAdapter.ControlPoseBridge(body);

            // ---- Phase 3: Mathematical Camera Spline Director ----
            if (path == "/camera/build_track")
                return CameraDirectorService.BuildCameraTrack(body);

            if (path == "/camera/director")
                return CameraDirectorService.ControlDirector(body);

            // ---- Phase 4: Master Storyboard Compiler, Timeline 1.5.6 & VideoExport 2.1.1 ----
            if (path == "/director/compile_storyboard")
                return StoryboardCompilerService.CompileStoryboard(body);

            if (path == "/timeline/sync_master")
                return TimelineDirectorBridge.SyncMasterTimeline(body);

            if (path == "/timeline/control")
                return TimelineDirectorBridge.ControlTimeline(body);

            if (path == "/video_export/control")
                return VideoExportBridge.Control(body);

            return new Dictionary<string, object> { { "ok", false }, { "error", $"Unknown route: {path}" } };
        }

        private T RunOnMain<T>(Func<T> func, int timeoutMs)
        {
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            int cancelled = 0;
            _mainQueue.Enqueue(() =>
            {
                if (Volatile.Read(ref cancelled) != 0)
                {
                    tcs.TrySetCanceled();
                    return;
                }
                try
                {
                    T val = func();
                    if (Volatile.Read(ref cancelled) == 0)
                        tcs.TrySetResult(val);
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            });
            if (!tcs.Task.Wait(timeoutMs))
            {
                Volatile.Write(ref cancelled, 1);
                throw new TimeoutException($"Main-thread Studio operation timed out after {timeoutMs} ms.");
            }
            return tcs.Task.GetAwaiter().GetResult();
        }

        private T RunOnMainCoroutine<T>(Func<Action<T>, System.Collections.IEnumerator> starter, int timeoutMs)
        {
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            int cancelled = 0;
            _mainQueue.Enqueue(() =>
            {
                if (Volatile.Read(ref cancelled) != 0)
                {
                    tcs.TrySetCanceled();
                    return;
                }
                try
                {
                    StartCoroutine(starter(val =>
                    {
                        if (Volatile.Read(ref cancelled) == 0)
                            tcs.TrySetResult(val);
                    }));
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            });
            if (!tcs.Task.Wait(timeoutMs))
            {
                Volatile.Write(ref cancelled, 1);
                throw new TimeoutException($"Studio coroutine timed out after {timeoutMs} ms.");
            }
            return tcs.Task.GetAwaiter().GetResult();
        }

        private static void WriteJson(HttpListenerResponse resp, int status, object payload)
        {
            byte[] data = Encoding.UTF8.GetBytes(MiniJson.Serialize(payload));
            try
            {
                resp.StatusCode = status;
                resp.ContentType = "application/json; charset=utf-8";
                resp.ContentLength64 = data.Length;
                resp.OutputStream.Write(data, 0, data.Length);
            }
            finally
            {
                try { resp.Close(); } catch { }
            }
        }

        private static string GetQ(Dictionary<string, string> q, string k, string def) =>
            q.TryGetValue(k, out var v) ? v : def;

        private static int GetQInt(Dictionary<string, string> q, string k, int def) =>
            q.TryGetValue(k, out var v) && int.TryParse(v, out int r) ? r : def;

        private static float GetQFloat(Dictionary<string, string> q, string k, float def) =>
            q.TryGetValue(k, out var v) && float.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float r) ? r : def;
    }
}
