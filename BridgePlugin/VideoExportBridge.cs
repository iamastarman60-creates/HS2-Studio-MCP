using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace HS2_Studio_MCP
{
    /// <summary>
    /// Reflection bridge to VideoExport 2.1.1 (status, UI toggle, start/stop MP4/GIF rendering).
    /// </summary>
    internal static class VideoExportBridge
    {
        private static Type _veType;

        private static object GetInstance(out Type veType)
        {
            if (_veType == null)
                _veType = AccessTools.TypeByName("VideoExport.VideoExport");
            veType = _veType;
            if (veType == null) return null;

            var f = AccessTools.Field(veType, "_self") ?? AccessTools.Field(veType, "instance") ?? AccessTools.Field(veType, "_instance");
            if (f != null)
            {
                var v = f.GetValue(null);
                if (v != null) return v;
            }
            if (typeof(UnityEngine.Object).IsAssignableFrom(veType))
                return UnityEngine.Object.FindObjectOfType(veType);
            return null;
        }

        public static Dictionary<string, object> Control(Dictionary<string, object> req)
        {
            string cmd = StudioReflect.GetString(req, "command", "status").Trim().ToLowerInvariant();
            var inst = GetInstance(out var veType);
            if (inst == null)
            {
                return new Dictionary<string, object>
                {
                    { "ok", false },
                    { "available", false },
                    { "error", "VideoExport plugin is not loaded or not active." }
                };
            }

            bool isRecording = StudioReflect.GetMember<bool>(inst, "_isRecording",
                StudioReflect.GetMember<bool>(inst, "isRecording", false));
            bool showUi = StudioReflect.GetMember<bool>(inst, "_showUI",
                StudioReflect.GetMember<bool>(inst, "showUI", false));
            int fps = StudioReflect.GetMember<int>(inst, "_fps", 60);

            string statusMsg = "";
            bool ok = true;

            try
            {
                switch (cmd)
                {
                    case "toggle_ui":
                        bool nextUi = !showUi;
                        if (StudioReflect.SetMember(inst, "_showUI", nextUi) || StudioReflect.SetMember(inst, "showUI", nextUi))
                        {
                            showUi = nextUi;
                            statusMsg = nextUi ? "Opened VideoExport window." : "Closed VideoExport window.";
                        }
                        else
                        {
                            ok = false;
                            statusMsg = "Could not toggle VideoExport UI flag.";
                        }
                        break;

                    case "start_recording":
                        if (isRecording)
                        {
                            statusMsg = "VideoExport is already recording.";
                        }
                        else if (StudioReflect.InvokeFirst(inst, "RecordVideo") ||
                                 StudioReflect.InvokeFirst(inst, "StartRecording"))
                        {
                            isRecording = true;
                            statusMsg = "Started VideoExport recording (ensure 'Limit By: Timeline' is selected in VideoExport).";
                        }
                        else
                        {
                            StudioReflect.SetMember(inst, "_showUI", true);
                            ok = false;
                            statusMsg = "Opened VideoExport UI — click Start Recording (or press Ctrl+E) to render.";
                        }
                        break;

                    case "stop_recording":
                        if (!isRecording)
                        {
                            statusMsg = "VideoExport is not currently recording.";
                        }
                        else if (StudioReflect.InvokeFirst(inst, "StopRecording") ||
                                 StudioReflect.SetMember(inst, "_breakRecording", true))
                        {
                            statusMsg = "Signaled VideoExport to stop recording.";
                        }
                        else
                        {
                            ok = false;
                            statusMsg = "Could not signal VideoExport to stop; press Ctrl+E in Studio.";
                        }
                        break;

                    default:
                        statusMsg = isRecording ? "VideoExport is currently recording." : "VideoExport 2.1.1 ready (idle).";
                        break;
                }
            }
            catch (Exception ex)
            {
                ok = false;
                statusMsg = "VideoExport error: " + ex.Message;
            }

            return new Dictionary<string, object>
            {
                { "ok", ok },
                { "available", true },
                { "command", cmd },
                { "isRecording", isRecording },
                { "showUi", showUi },
                { "fps", fps },
                { "status", statusMsg }
            };
        }
    }
}
