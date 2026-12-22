# HS2-Studio-MCP (`v0.5.0` — Complete Production Director Suite)

A dedicated, math-driven Director MCP engine for **Honey Select 2 (`StudioNEOV2`)** running on `http://127.0.0.1:9895` with compile-time-safe native integration into **AutomaticStudio**, **PoseAliveStudio**, **Timeline 1.5.6**, and **VideoExport 2.1.1**.

## Complete 4-Phase Architecture (55 Flat MCP Tools)
* **Phase 1 — World Assembly & 3D Spatial Brain (22 tools):** Map loading, character/prop spawning, HS2 skeletal bounds (`10.5 cm/unit`), hybrid Physics+Triangle-Mesh raycast surface snapping, room-shell-filtered collision auditing, and composite Viewport + Top-Down CJK Floorplan captures.
* **Phase 2 — Dual-Plugin Orchestration & Arbitration (20 tools):** Single-writer `ActorArbitrator` preventing `AutomaticStudio` and `PoseAliveStudio` from fighting over bones or blendshapes, full animation/pose/expression/lighting/sequence authoring, alignment presets, continuous body mounts, head/eye aim-at, surface contact pins + finger auto-wrap, hand grips, and procedural breathing/life.
* **Phase 3 — Mathematical Cinematography & Camera Spline Director (2 new tools + upgraded framing solver):**
  * **180°-Rule Line-of-Action** perpendicular framing for `two_shot` & `over_the_shoulder` cuts + exact pinhole **Rule-of-Thirds** screen offsets.
  * **Centripetal Catmull-Rom ($\alpha=0.5$)** position/target splines + **Unit-Quaternion SLERP** orientation + 5 easing curves + FOV zoom ramps + optional **Perlin-noise handheld breathing drift** + **Live Actor Bone Tracking**.
  * 8 cinematic move generators (`static`, `dolly_in`, `dolly_out`, `orbit`, `crane_up`, `crane_down`, `pan_between`, `custom_keyframes`) with per-waypoint inside-out room-wall clamping.
* **Phase 4 — Master Storyboard Compiler, Contact Sheet & Unified Timeline/VideoExport Pipeline (5 tools):**
  * `studio_compile_storyboard`: 1-call full scene compilation (environment, lighting rig, PoseAlive directives, AutomaticStudio character lanes, multi-shot Camera Director splines, and Timeline sync).
  * `studio_capture_storyboard_strip`: Deterministically scrubs all active plugins + camera director across 1–6 timestamps and returns a single labeled 2×2 / 3×2 Storyboard Contact Sheet JPEG.
  * `studio_master_timeline_sync`, `studio_timeline_control`, and `studio_video_export`: Unified Timeline 1.5.6 baking (`HS2_Studio_MCP -> Camera Director` + `AutomaticStudio -> Sequence Time` + optional `PoseAliveStudio` FK/IK tracks) ready for 1-click MP4 rendering via **VideoExport 2.1.1**.

## Install & Build
1. Close `StudioNEOV2.exe` and extract `HS2-Studio-MCP-v0.5.0.zip` into `H:\` (overwrite existing files in `H:\HS2-Studio-MCP\`).
2. Run in PowerShell:
   ```powershell
   cd H:\HS2-Studio-MCP
   Set-ExecutionPolicy -Scope Process -ExecutionPolicy Bypass -Force
   Get-ChildItem -Path H:\HS2-Studio-MCP -Recurse | Unblock-File
   .\scripts\build_and_install.ps1
   ```
3. Launch `StudioNEOV2.exe` and fully restart Antigravity.
