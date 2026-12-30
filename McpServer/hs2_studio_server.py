"""
HS2-Studio-MCP v0.5.0 — FastMCP Director Server for Honey Select 2 (StudioNEOV2).

Connects to HS2_Studio_MCP.dll on http://127.0.0.1:9895.
All tool schemas are strictly flat (zero `| None` / `anyOf` unions) for reliable MCP execution.
"""
from __future__ import annotations

import io
import json
import os
import time
import urllib.error
import urllib.parse
import urllib.request
from pathlib import Path
from typing import Any

from mcp.server.fastmcp import FastMCP, Image as McpImage
from PIL import Image as PilImage

from floorplan_renderer import build_director_composite_jpeg, build_storyboard_contact_sheet_jpeg

BRIDGE_URL = os.environ.get("HS2_STUDIO_BRIDGE_URL", "http://127.0.0.1:9895").rstrip("/")
WORK_DIR = Path(os.environ.get("HS2_STUDIO_WORK_DIR", str(Path(__file__).resolve().parent.parent / "WorkDir")))
WORK_DIR.mkdir(parents=True, exist_ok=True)

mcp = FastMCP("HS2-Studio-MCP")


def _prune_work_dir(prefix: str, keep: int = 20) -> None:
    try:
        files = sorted(
            WORK_DIR.glob(f"{prefix}*.jpg"),
            key=lambda p: p.stat().st_mtime,
            reverse=True,
        )
        for old in files[keep:]:
            try:
                old.unlink()
            except OSError:
                pass
    except OSError:
        pass


def _parse_http_error(exc: urllib.error.HTTPError) -> dict[str, Any]:
    raw = ""
    try:
        raw = exc.read().decode("utf-8", errors="replace")
        parsed = json.loads(raw)
        if isinstance(parsed, dict) and parsed.get("error"):
            return {"ok": False, "status": exc.code, "error": f"HTTP {exc.code}: {parsed['error']}"}
    except Exception:
        pass
    msg = raw.strip() or exc.reason
    return {"ok": False, "status": exc.code, "error": f"HTTP {exc.code}: {msg}"}


def _get_json(path: str, params: dict[str, Any] | None = None, timeout: float = 30.0) -> dict[str, Any]:
    url = BRIDGE_URL + path
    if params:
        url += "?" + urllib.parse.urlencode(params)
    req = urllib.request.Request(url, method="GET")
    try:
        with urllib.request.urlopen(req, timeout=timeout) as resp:
            return json.loads(resp.read().decode("utf-8"))
    except urllib.error.HTTPError as exc:
        return _parse_http_error(exc)
    except urllib.error.URLError as exc:
        return {"ok": False, "error": f"Studio bridge unreachable at {BRIDGE_URL}: {exc}"}
    except Exception as exc:
        return {"ok": False, "error": str(exc)}


def _post_json(path: str, payload: dict[str, Any], timeout: float = 30.0) -> dict[str, Any]:
    url = BRIDGE_URL + path
    data = json.dumps(payload).encode("utf-8")
    req = urllib.request.Request(url, data=data, headers={"Content-Type": "application/json"}, method="POST")
    try:
        with urllib.request.urlopen(req, timeout=timeout) as resp:
            return json.loads(resp.read().decode("utf-8"))
    except urllib.error.HTTPError as exc:
        return _parse_http_error(exc)
    except urllib.error.URLError as exc:
        return {"ok": False, "error": f"Studio bridge unreachable at {BRIDGE_URL}: {exc}"}
    except Exception as exc:
        return {"ok": False, "error": str(exc)}


def _get_bytes(path: str, params: dict[str, Any] | None = None, timeout: float = 30.0) -> bytes:
    url = BRIDGE_URL + path
    if params:
        url += "?" + urllib.parse.urlencode(params)
    req = urllib.request.Request(url, method="GET")
    with urllib.request.urlopen(req, timeout=timeout) as resp:
        return resp.read()


# =============================================================================
# A. SYSTEM & CATALOG DISCOVERY
# =============================================================================

@mcp.tool()
def studio_ping() -> dict[str, Any]:
    """Check connection to HS2_Studio_MCP (port 9895) and inspect detected Studio plugins (PoseAliveStudio, AutomaticStudio, Timeline, VideoExport)."""
    return _get_json("/ping")


@mcp.tool()
def studio_get_scene_manifest() -> dict[str, Any]:
    """Return all Studio objects (characters, items/props, lights, folders) with objectKey, transforms, parenting, current map, and camera state."""
    return _get_json("/scene/manifest")


@mcp.tool()
def studio_list_maps(query: str = "", limit: int = 40) -> dict[str, Any]:
    """Search available StudioNEOV2 maps by name or ID."""
    return _get_json("/catalog/maps", {"query": query, "limit": limit})


@mcp.tool()
def studio_list_character_cards(sex: str = "all", query: str = "", limit: int = 40) -> dict[str, Any]:
    """List saved character .png cards from UserData/chara/ (sex: 'all' | 'female' | 'male')."""
    return _get_json("/catalog/characters", {"sex": sex, "query": query, "limit": limit})


@mcp.tool()
def studio_search_items(query: str = "", group: int = -1, category: int = -1, limit: int = 40) -> dict[str, Any]:
    """Search Studio props/items across base game & Sideloader catalogs. Returns group, category, and no IDs for studio_spawn_item."""
    return _get_json("/catalog/items", {"query": query, "group": group, "category": category, "limit": limit})


# =============================================================================
# B. WORLD & ASSET ASSEMBLY
# =============================================================================

@mcp.tool()
def studio_load_map(map_no: int) -> dict[str, Any]:
    """Load a Studio map by its numeric mapNo (from studio_list_maps). Use -1 to clear/unload."""
    return _post_json("/map/load", {"mapNo": map_no})


@mcp.tool()
def studio_spawn_character(
    card_path: str,
    sex: str = "female",
    x: float = 0.0,
    y: float = 0.0,
    z: float = 0.0,
    yaw: float = 0.0,
    name: str = "",
) -> dict[str, Any]:
    """Spawn a character card (.png path) in HS2 Studio units (1 unit = 10.5 cm, ~9.52 units = 1 meter, standing character is ~15.5 units tall; space two standing characters ~10-12 units apart)."""
    return _post_json("/object/spawn_character", {
        "cardPath": card_path,
        "sex": sex,
        "x": x,
        "y": y,
        "z": z,
        "yaw": yaw,
        "name": name,
    })


@mcp.tool()
def studio_spawn_item(
    group: int,
    category: int,
    no: int,
    x: float = 0.0,
    y: float = 0.0,
    z: float = 0.0,
    yaw: float = 0.0,
    scale: float = 1.0,
    name: str = "",
) -> dict[str, Any]:
    """Spawn a Studio prop/item (group, category, no from studio_search_items) in HS2 Studio units (1 unit = 10.5 cm; ~9.52 units = 1 meter)."""
    return _post_json("/object/spawn_item", {
        "group": group,
        "category": category,
        "no": no,
        "x": x,
        "y": y,
        "z": z,
        "yaw": yaw,
        "scale": scale,
        "name": name,
    })


@mcp.tool()
def studio_set_transform(
    object_key: int,
    pos: list[float],
    rot: list[float],
    scale: list[float],
    relative: bool = False,
) -> dict[str, Any]:
    """Set world position [x,y,z], Euler rotation [rx,ry,rz], and scale [sx,sy,sz] of any Studio object. Pass empty [] for any axis you want to leave unchanged."""
    payload: dict[str, Any] = {"objectKey": object_key, "relative": relative}
    if len(pos) >= 3:
        payload["pos"] = pos[:3]
    if len(rot) >= 3:
        payload["rot"] = rot[:3]
    if len(scale) >= 3:
        payload["scale"] = scale[:3]
    return _post_json("/object/transform", payload)


@mcp.tool()
def studio_set_parent(child_key: int, parent_key: int = -1) -> dict[str, Any]:
    """Parent child_key under parent_key in Studio workspace hierarchy (pass parent_key=-1 to detach to scene root)."""
    return _post_json("/object/parent", {"childKey": child_key, "parentKey": parent_key})


@mcp.tool()
def studio_delete_object(object_key: int) -> dict[str, Any]:
    """Delete an object (character, prop, light, folder) from the Studio scene by objectKey."""
    return _post_json("/object/delete", {"objectKey": object_key})


@mcp.tool()
def studio_set_visibility(object_key: int, visible: bool = True) -> dict[str, Any]:
    """Show or hide a Studio object in the scene."""
    return _post_json("/object/visibility", {"objectKey": object_key, "visible": visible})


@mcp.tool()
def studio_set_character_clothes(
    object_key: int,
    state: str = "dressed",
    slot: int = -1,
    show_accessories: bool = True,
) -> dict[str, Any]:
    """Toggle character clothing state ('dressed' | 'half' | 'undressed') globally (slot=-1) or per clothing slot, plus accessories."""
    return _post_json("/character/clothes", {
        "objectKey": object_key,
        "state": state,
        "slot": slot,
        "showAccessories": show_accessories,
    })


@mcp.tool()
def studio_save_scene(file_path: str = "") -> dict[str, Any]:
    """Save the current Studio scene as a .png scene card (leave file_path empty for an auto-timestamped save in UserData/studio/scene/)."""
    return _post_json("/scene/save", {"filePath": file_path})


@mcp.tool()
def studio_load_scene(file_path: str, import_mode: bool = False) -> dict[str, Any]:
    """Load (or import if import_mode=True) a Studio .png scene card."""
    return _post_json("/scene/load", {"filePath": file_path, "importMode": import_mode}, timeout=95.0)


# =============================================================================
# C. 3D SPATIAL GROUNDING & COLLISION MATH
# =============================================================================

@mcp.tool()
def studio_get_spatial_manifest(include_map_bounds: bool = True) -> dict[str, Any]:
    """Return exact 3D world AABBs, anatomical actor landmarks (head, eyes_mid, chest, pelvis, feet, hands), facing vectors, prop boxes, and map bounds."""
    return _get_json("/spatial/manifest", {"include_map_bounds": "true" if include_map_bounds else "false"})


@mcp.tool()
def studio_place_on_surface(
    object_key: int,
    x: float,
    z: float,
    probe_top_y: float = 10.0,
    surface_offset: float = 0.0,
    target_surface_key: int = -2,
) -> dict[str, Any]:
    """Raycast downward from probe_top_y (HS2 units; default 10.0u = ~1.05m, clears beds/tables while staying below indoor ceilings) at (x, z) and snap the character's skeletal feet or prop bottom flush onto the floor/furniture surface."""
    return _post_json("/spatial/place_on_surface", {
        "objectKey": object_key,
        "x": x,
        "z": z,
        "probeTopY": probe_top_y,
        "surfaceOffset": surface_offset,
        "targetSurfaceKey": target_surface_key,
    })


@mcp.tool()
def studio_check_collisions(margin: float = 0.25, include_prop_pairs: bool = False) -> dict[str, Any]:
    """Audit 3D AABB overlaps for actors vs. actors and actors vs. non-shell furniture props (margin in HS2 units; default 0.25u = ~2.6cm). Set include_prop_pairs=True to also audit prop-vs-prop overlaps."""
    return _get_json("/spatial/collisions", {"margin": margin, "include_prop_pairs": "true" if include_prop_pairs else "false"})


@mcp.tool()
def studio_check_line_of_sight(
    from_pos: list[float],
    to_pos: list[float],
    ignore_keys: list[int],
) -> dict[str, Any]:
    """Raycast between two 3D points across map + props + actors to detect wall or prop occlusion."""
    return _post_json("/spatial/line_of_sight", {
        "fromPos": from_pos[:3],
        "toPos": to_pos[:3],
        "ignoreKeys": ignore_keys,
    })


# =============================================================================
# D. MATHEMATICAL CINEMATOGRAPHY & DUAL VISION
# =============================================================================

@mcp.tool()
def studio_set_camera(
    pos: list[float],
    target: list[float],
    fov: float = 35.0,
    roll: float = 0.0,
) -> dict[str, Any]:
    """Set Studio camera explicitly by world position [x,y,z], look target [x,y,z], vertical FOV (deg), and Dutch roll (deg)."""
    return _post_json("/camera/set", {
        "pos": pos[:3],
        "target": target[:3],
        "fov": fov,
        "roll": roll,
    })


@mcp.tool()
def studio_frame_shot(
    target_keys: list[int],
    shot_type: str = "medium",
    azimuth_deg: float = 0.0,
    elevation_deg: float = 6.0,
    fov: float = 32.0,
    roll_deg: float = 0.0,
    line_of_action_side: int = 1,
    strict_side: bool = False,
    auto_compensate_fov: bool = True,
    rule_of_thirds_x: float = 0.0,
    rule_of_thirds_y: float = 0.0,
    avoid_occlusion: bool = True,
) -> dict[str, Any]:
    """Analytical pinhole framing solver with 180-degree Line-of-Action framing, smart indoor open-side selection (unless strict_side=True), analytical wide-angle FOV compensation in tight rooms, foreground-aware OTS clearance, and Rule-of-Thirds offsets ([-1..+1])."""
    return _post_json("/camera/frame_shot", {
        "targetKeys": target_keys,
        "shotType": shot_type,
        "azimuthDeg": azimuth_deg,
        "elevationDeg": elevation_deg,
        "fov": fov,
        "rollDeg": roll_deg,
        "lineOfActionSide": line_of_action_side,
        "strictSide": strict_side,
        "autoCompensateFov": auto_compensate_fov,
        "ruleOfThirdsX": rule_of_thirds_x,
        "ruleOfThirdsY": rule_of_thirds_y,
        "avoidOcclusion": avoid_occlusion,
    })


@mcp.tool()
def studio_capture_view(hide_ui: bool = True, include_floorplan: bool = True) -> McpImage:
    """Capture a clean UI/gizmo-free Studio viewport JPEG. When include_floorplan=True, stitches the labeled Top-Down 2D Room Floorplan (actors, props, lights, camera FOV cone) side-by-side in a single Director View image."""
    raw_png = _get_bytes("/capture/viewport", {"hide_ui": "true" if hide_ui else "false"})
    if not raw_png:
        raise RuntimeError("Viewport capture returned empty bytes. Ensure StudioNEOV2.exe is open and not minimized.")

    im = PilImage.open(io.BytesIO(raw_png)).convert("RGB")
    manifest = _get_json("/spatial/manifest", {"include_map_bounds": "true"}) if include_floorplan else None
    jpg_bytes = build_director_composite_jpeg(im, manifest=manifest, target_height=640)

    ts = int(time.time())
    (WORK_DIR / f"director_view_{ts}.jpg").write_bytes(jpg_bytes)
    _prune_work_dir("director_view_", keep=20)
    return McpImage(data=jpg_bytes, format="jpeg")





@mcp.tool()
def studio_set_viewport_guides(visible: bool = False) -> dict[str, Any]:
    """Show or hide floating 3D FK/IK spheres, gizmos, and light guide markers in the live StudioNEOV2 viewport for clean cinema playback and recording."""
    return _post_json("/viewport/guides", {"visible": visible})


# =============================================================================
# E. ACTOR ARBITRATION (SINGLE-WRITER OWNERSHIP BETWEEN PLUGINS)
# =============================================================================

@mcp.tool()
def studio_get_arbitration_state() -> dict[str, Any]:
    """Inspect which plugin currently owns each character's body ('AutomaticStudioAnim' | 'AutomaticStudioPose' | 'PoseAlive') and face expression authority, plus live FK/IK flags."""
    return _get_json("/arbitration/state")


# =============================================================================
# F. AUTOMATIC STUDIO ORCHESTRATION (ANIMATIONS, POSES, EXPRESSIONS, LIGHTING, SEQUENCES)
# =============================================================================

@mcp.tool()
def studio_search_animations(query: str = "", group: str = "", limit: int = 40) -> dict[str, Any]:
    """Search all base-game and Sideloader Studio animations via AutomaticStudio. Returns stableKey, group, category, no, and measured durationSec."""
    return _get_json("/auto/animations", {"query": query, "group": group, "limit": limit})


@mcp.tool()
def studio_play_animation(
    object_key: int,
    stable_key: str = "",
    group: int = -1,
    category: int = -1,
    no: int = -1,
    speed: float = 1.0,
    force_loop: bool = True,
) -> dict[str, Any]:
    """Play a Studio animation clip on a character via AutomaticStudio (automatically arbitrates FK/IK and suspends conflicting PoseAlive pins/life on that actor)."""
    return _post_json("/auto/play_animation", {
        "objectKey": object_key,
        "stableKey": stable_key,
        "group": group,
        "category": category,
        "no": no,
        "speed": speed,
        "forceLoop": force_loop,
    })


@mcp.tool()
def studio_search_poses(query: str = "", folder: str = "", limit: int = 40) -> dict[str, Any]:
    """Search saved Studio .dat/.png poses in UserData/studio/pose/ via AutomaticStudio."""
    return _get_json("/auto/poses", {"query": query, "folder": folder, "limit": limit})


@mcp.tool()
def studio_apply_pose(object_key: int, file_path: str = "", undo: bool = False) -> dict[str, Any]:
    """Apply a .dat/.png pose file (from studio_search_poses) onto a character, or pass undo=True to restore the previous pose."""
    return _post_json("/auto/apply_pose", {
        "objectKey": object_key,
        "filePath": file_path,
        "undo": undo,
    })


@mcp.tool()
def studio_set_expression(
    object_key: int,
    eyebrow_pattern: int = -1,
    eyes_pattern: int = -1,
    mouth_pattern: int = -1,
    eyebrow_open: float = 1.0,
    eyes_open: float = 1.0,
    mouth_open: float = 0.0,
    blink: bool = True,
    left_hand_pattern: int = -1,
    right_hand_pattern: int = -1,
    blendshapes_json: str = "",
    clear_overrides: bool = False,
) -> dict[str, Any]:
    """Set persistent native Studio face patterns, open values, blinking, hand gestures, and optional JSON blendshape overrides (0-200) via AutomaticStudio."""
    payload: dict[str, Any] = {
        "objectKey": object_key,
        "eyebrowPattern": eyebrow_pattern,
        "eyesPattern": eyes_pattern,
        "mouthPattern": mouth_pattern,
        "eyebrowOpen": eyebrow_open,
        "eyesOpen": eyes_open,
        "mouthOpen": mouth_open,
        "blink": blink,
        "leftHandPattern": left_hand_pattern,
        "rightHandPattern": right_hand_pattern,
        "clearOverrides": clear_overrides,
    }
    if blendshapes_json.strip():
        try:
            parsed = json.loads(blendshapes_json)
            if isinstance(parsed, dict):
                payload["blendshapes"] = parsed
        except Exception:
            pass
    return _post_json("/auto/expression", payload)


@mcp.tool()
def studio_apply_lighting_rig(
    preset: str = "3-Point Studio",
    target_actor_key: int = -1,
    mode: str = "auto_rig",
    light_key: int = -1,
    light_kind: int = 2,
    pos: list[float] = [],
    rot: list[float] = [],
    aim_at_actor_key: int = -1,
    color_hex: str = "#FFF5E8FF",
    intensity: float = 1.35,
    range_units: float = 60.0,
    spot_angle: float = 52.0,
    enabled: bool = True,
    intensity_scale: float = -1.0,
) -> dict[str, Any]:
    """Apply HS2-scaled lighting presets ('Front Key' | '3-Point Studio' | 'Dramatic Rim' | 'Warm Sunset' | 'Cool Night') via AutomaticStudio, or spawn/edit individual lights. intensity_scale=-1 auto-attenuates to 0.42x on pre-lit indoor maps (>=10 map lights) to prevent blown-out walls/skin."""
    payload: dict[str, Any] = {
        "mode": mode,
        "preset": preset,
        "targetActorKey": target_actor_key,
        "lightKey": light_key,
        "lightKind": light_kind,
        "aimAtActorKey": aim_at_actor_key,
        "colorHex": color_hex,
        "intensity": intensity,
        "range": range_units,
        "spotAngle": spot_angle,
        "enabled": enabled,
        "intensityScale": intensity_scale,
    }
    if len(pos) >= 3:
        payload["pos"] = pos[:3]
    if len(rot) >= 3:
        payload["rot"] = rot[:3]
    return _post_json("/auto/lighting_rig", payload)


@mcp.tool()
def studio_set_environment(
    ambient_color_hex: str = "",
    ambient_intensity: float = 1.0,
    fog_enabled: bool = False,
    fog_color_hex: str = "#808080FF",
    fog_density: float = 0.01,
    shadow_distance: float = 120.0,
    reset: bool = False,
) -> dict[str, Any]:
    """Configure scene ambient light, exponential fog, and shadow distance via AutomaticStudio (or pass reset=True to restore Studio defaults)."""
    payload: dict[str, Any] = {
        "ambientIntensity": ambient_intensity,
        "fogEnabled": fog_enabled,
        "fogColorHex": fog_color_hex,
        "fogDensity": fog_density,
        "shadowDistance": shadow_distance,
        "reset": reset,
    }
    if ambient_color_hex.strip():
        payload["ambientColorHex"] = ambient_color_hex.strip()
    return _post_json("/auto/environment", payload)


@mcp.tool()
def studio_build_sequence(
    name: str,
    character_lanes_json: str,
    playback_speed: float = 1.0,
    loop: bool = True,
    auto_play: bool = False,
) -> dict[str, Any]:
    """Build and load a multi-character lane sequence in AutomaticStudio. character_lanes_json is a JSON array of {'objectKey': int, 'name': str, 'actions': [{'type': 'Animation'|'Pose'|'Expression'|'Gesture'|'Wait', 'durationSec': float, 'durationMode': 'custom'|'auto'|'instant'|'hold', ...}]}."""
    try:
        lanes = json.loads(character_lanes_json)
    except Exception as exc:
        return {"ok": False, "error": f"Invalid character_lanes_json: {exc}"}
    if not isinstance(lanes, list):
        return {"ok": False, "error": "character_lanes_json must be a JSON list of lane objects."}
    return _post_json("/auto/sequence/build", {
        "name": name,
        "characterLanes": lanes,
        "playbackSpeed": playback_speed,
        "loop": loop,
        "autoPlay": auto_play,
    })


@mcp.tool()
def studio_sequence_control(command: str = "status", time_sec: float = 0.0) -> dict[str, Any]:
    """Control AutomaticStudio sequence playback & Timeline 1.5.6 baking. command: 'status' | 'play' | 'pause' | 'stop' | 'scrub' | 'bake_timeline' | 'remove_timeline'."""
    return _post_json("/auto/sequence/control", {"command": command, "timeSec": time_sec})


# =============================================================================
# G. POSEALIVE STUDIO ORCHESTRATION (KINEMATICS, CONTACTS, AIM, MOUNTS, LIFE)
# =============================================================================

@mcp.tool()
def studio_posealive_status() -> dict[str, Any]:
    """Inspect live PoseAliveStudio state: actors, active contact pins, mounts, head aims, procedural life mood/intensity, key poses, and Timeline baker readiness."""
    return _get_json("/posealive/status")


@mcp.tool()
def studio_align_actors(
    source_actor_key: int,
    target_key: int,
    preset: str = "FaceToFaceTalk",
    distance_offset_cm: float = 0.0,
    height_offset_cm: float = 0.0,
    side_offset_cm: float = 0.0,
    extra_yaw_deg: float = 0.0,
    create_follow_mount: bool = False,
) -> dict[str, Any]:
    """Align one character relative to another actor or prop via PoseAliveStudio. preset: 'FaceToFaceClose' | 'FaceToFaceTalk' | 'BehindHug' | 'SideBySideRight' | 'SideBySideLeft' | 'LapFacingPartner' | 'LapFacingAway' | 'KneelBefore' | 'FacePartnerInPlace' | 'SnapOntoProp'."""
    return _post_json("/posealive/align_actors", {
        "sourceActorKey": source_actor_key,
        "targetKey": target_key,
        "preset": preset,
        "distanceOffsetCm": distance_offset_cm,
        "heightOffsetCm": height_offset_cm,
        "sideOffsetCm": side_offset_cm,
        "extraYawDeg": extra_yaw_deg,
        "createFollowMount": create_follow_mount,
    })


@mcp.tool()
def studio_manage_mount(
    action: str = "create",
    source_actor_key: int = -1,
    target_type: str = "ActorBone",
    target_key: int = -1,
    target_bone: str = "Kosi02",
    keep_current_offset: bool = True,
    follow_rotation: bool = True,
    keep_upright: bool = True,
) -> dict[str, Any]:
    """Create, remove, or clear continuous parent-child Body Mounts in PoseAliveStudio (action: 'create' | 'remove' | 'clear'; target_type: 'ActorBone' | 'Prop')."""
    return _post_json("/posealive/mount", {
        "action": action,
        "sourceActorKey": source_actor_key,
        "targetType": target_type,
        "targetKey": target_key,
        "targetBone": target_bone,
        "keepCurrentOffset": keep_current_offset,
        "followRotation": follow_rotation,
        "keepUpright": keep_upright,
    })


@mcp.tool()
def studio_set_head_aim(
    actor_key: int = -1,
    mode: str = "aim",
    target_type: str = "Camera",
    target_key: int = -1,
    target_bone: str = "Head",
    sync_eyes: bool = True,
) -> dict[str, Any]:
    """Lock an actor's head, neck, and eye gaze onto a target via PoseAliveStudio. mode: 'aim' | 'mutual' (actor_key <-> target_key eye contact) | 'clear_actor' | 'clear_all'. target_type: 'Camera' | 'ActorBone' | 'Prop'."""
    return _post_json("/posealive/head_aim", {
        "actorKey": actor_key,
        "mode": mode,
        "targetType": target_type,
        "targetKey": target_key,
        "targetBone": target_bone,
        "syncEyes": sync_eyes,
    })


@mcp.tool()
def studio_pin_feet(actor_key: int = -1, action: str = "pin_feet") -> dict[str, Any]:
    """Pin an actor's feet to the floor in place via PoseAliveStudio (preserving live pose & keeping upper body free), or remove pins (action: 'pin_feet' | 'remove_actor' | 'clear_all')."""
    return _post_json("/posealive/pin_feet", {"actorKey": actor_key, "action": action})


@mcp.tool()
def studio_pin_limb(
    actor_key: int,
    limb: str = "Right Hand",
    target_type: str = "actor_bone",
    target_key: int = -1,
    target_bone: str = "Shoulder_L",
    reach_to_target: bool = True,
    auto_wrap_fingers: bool = True,
    use_surface_raycast: bool = True,
) -> dict[str, Any]:
    """Pin a character's limb IK effector ('Left Hand' | 'Right Hand' | 'Left Foot' | 'Right Foot' | 'Pelvis') onto another actor's skin/bone or a prop, with automatic surface raycast palm alignment and finger auto-wrap."""
    return _post_json("/posealive/pin_limb", {
        "actorKey": actor_key,
        "limb": limb,
        "targetType": target_type,
        "targetKey": target_key,
        "targetBone": target_bone,
        "reachToTarget": reach_to_target,
        "autoWrapFingers": auto_wrap_fingers,
        "useSurfaceRaycast": use_surface_raycast,
    })


@mcp.tool()
def studio_set_hand_grip(
    actor_key: int,
    grip: str = "Relaxed",
    side: str = "Both",
) -> dict[str, Any]:
    """Apply a 30-bone hand grip preset via PoseAliveStudio. grip: 'Open' | 'Relaxed' | 'Grab' | 'Fist' | 'Point' | 'Spread' | 'Cup' | 'Caress' | 'HoldHand' | 'Peace'. side: 'Both' | 'Left' | 'Right'."""
    return _post_json("/posealive/hand_grip", {
        "actorKey": actor_key,
        "grip": grip,
        "side": side,
    })


@mcp.tool()
def studio_set_face_preset(actor_key: int, preset: str = "SoftSmile") -> dict[str, Any]:
    """Apply a PoseAliveStudio facial expression preset ('Neutral' | 'SoftSmile' | 'ClosedEyes' | 'ShyBlush' | 'Intense' | 'GlanceUp' | 'Surprised')."""
    return _post_json("/posealive/face_preset", {"actorKey": actor_key, "preset": preset})


@mcp.tool()
def studio_set_procedural_life(
    enabled: bool = True,
    mood: str = "Calm",
    intensity: float = 0.75,
    revive_static_scene: bool = False,
) -> dict[str, Any]:
    """Enable organic breathing, subtle sway, blinking, and gaze life via PoseAliveStudio. mood: 'Calm' | 'Intimate' | 'Active' | 'Intense'. Set revive_static_scene=True for 1-click Static Scene Revival."""
    return _post_json("/posealive/life", {
        "enabled": enabled,
        "mood": mood,
        "intensity": intensity,
        "reviveStaticScene": revive_static_scene,
    })




@mcp.tool()
def studio_init_natural_pose(
    actor_key: int,
    base_animation: str = "b:69:661:6616",
    settle_frames: int = 5,
    convert_to_fk: bool = True,
    sculpt_preset: str = "",
) -> dict[str, Any]:
    """Initialize a character into a natural relaxed standing posture (arms hanging cleanly at sides, NEVER T-pose) by loading a real standing idle mocap clip ('b:69:661:6616' Neutral or 'b:69:661:6611' Idle 1), waiting settle_frames, and converting cleanly into Pure FK for PoseAlive sculpting."""
    return _post_json("/posealive/init_natural_pose", {
        "actorKey": actor_key,
        "baseAnimation": base_animation,
        "settleFrames": settle_frames,
        "convertToFk": convert_to_fk,
        "sculptPreset": sculpt_preset,
    })


@mcp.tool()
def studio_sculpt_pose(
    actor_key: int,
    preset: str = "RelaxedStand",
    bones_json: str = "",
    relative: bool = True,
) -> dict[str, Any]:
    """Sculpt natural FK body posture on a character via PoseAliveStudio (prevents stiff mannequin poses). preset: '' | 'RelaxedStand' | 'ContrappostoLeft' | 'ContrappostoRight' | 'GentleLeanForward' | 'ShyPosture' | 'WarmOpenWelcome'. Optional bones_json: JSON dict mapping normalized bone names ('Spine01','Spine02','Spine03','Kosi01','Shoulder_L','ArmUp00_L','ArmLow01_L','Head', etc.) to [rx, ry, rz] Euler degrees."""
    payload: dict[str, Any] = {
        "actorKey": actor_key,
        "preset": preset,
        "relative": relative,
    }
    if bones_json.strip():
        try:
            parsed = json.loads(bones_json)
            if isinstance(parsed, dict):
                payload["bones"] = parsed
        except Exception as exc:
            return {"ok": False, "error": f"Invalid bones_json: {exc}"}
    return _post_json("/posealive/sculpt_pose", payload)


@mcp.tool()
def studio_posealive_keypose(
    command: str = "status",
    name: str = "",
    index: int = 0,
    hold_sec: float = 0.5,
    transition_sec: float = 1.5,
    time_sec: float = 0.0,
    duration_sec: float = 4.0,
    fps: int = 10,
    restore_pre_play: bool = False,
) -> dict[str, Any]:
    """Control PoseAliveStudio's KeyPose Motion Synthesizer and Timeline 1.5.6 Keyframe Baker. command: 'status' | 'capture' | 'preview' | 'play' | 'pause' | 'stop' | 'scrub' | 'clear' | 'bake_timeline' | 'clear_timeline' | 'resume_solvers'."""
    return _post_json("/posealive/keypose", {
        "command": command,
        "name": name,
        "index": index,
        "holdSec": hold_sec,
        "transitionSec": transition_sec,
        "timeSec": time_sec,
        "durationSec": duration_sec,
        "fps": fps,
        "restorePrePlay": restore_pre_play,
    })





@mcp.tool()
def studio_posebridge_list_files() -> dict[str, Any]:
    """List all .posebridge.json motion/pose files in UserData/PoseAliveStudio/PoseBridge/ and report active PoseBridge v3 preview status."""
    return _get_json("/posealive/posebridge/files")


@mcp.tool()
def studio_posebridge_import(
    actor_key: int,
    file_path: str = "",
    posebridge_json: str = "",
    save_name: str = "",
    role_map_json: str = "",
    import_mode: str = "keyposes",
    replace_existing_poses: bool = True,
    frame_index: int = 0,
    temporal_smooth: bool = True,
    apply_json_anchors: bool = True,
    enable_cross_actor_interactions: bool = True,
    auto_align_contact_palms: bool = True,
    auto_bend_floor_toes: bool = True,
    mirror_pose: bool = False,
    max_import_key_poses: int = 60,
    bake_to_timeline: bool = False,
    bake_duration_sec: float = 0.0,
    bake_fps: int = 12,
) -> dict[str, Any]:
    """Import a PoseBridge v3 biomechanical motion/pose JSON (single-actor OR multi-actor with cross-actor contacts, hands, feet, face, anchors, fkOffsets) directly into PoseAliveStudio. Pass either file_path (.posebridge.json) or raw posebridge_json. import_mode: 'keyposes' (converts full 3D motion into PoseAlive KeyPoses) | 'bake_pose' (single-frame pose) | 'preview'. Set bake_to_timeline=True to immediately start baking onto Timeline 1.5.6."""
    payload: dict[str, Any] = {
        "actorKey": actor_key,
        "filePath": file_path,
        "posebridgeJson": posebridge_json,
        "saveName": save_name,
        "importMode": import_mode,
        "replaceExistingPoses": replace_existing_poses,
        "frameIndex": frame_index,
        "temporalSmooth": temporal_smooth,
        "applyJsonAnchors": apply_json_anchors,
        "enableCrossActorInteractions": enable_cross_actor_interactions,
        "autoAlignContactPalms": auto_align_contact_palms,
        "autoBendFloorToes": auto_bend_floor_toes,
        "mirrorPose": mirror_pose,
        "maxImportKeyPoses": max_import_key_poses,
        "bakeToTimeline": bake_to_timeline,
        "bakeDurationSec": bake_duration_sec,
        "bakeFps": bake_fps,
    }
    if role_map_json.strip():
        try:
            parsed = json.loads(role_map_json)
            if isinstance(parsed, dict):
                payload["roleMap"] = parsed
        except Exception as exc:
            return {"ok": False, "error": f"Invalid role_map_json: {exc}"}
    return _post_json("/posealive/posebridge/import", payload, timeout=60.0)


@mcp.tool()
def studio_posebridge_control(
    command: str = "status",
    actor_key: int = -1,
    frame_index: int = 0,
    loop: bool = True,
    replace_existing_poses: bool = True,
    role_id: str = "actor_a",
    target_actor_key: int = -1,
) -> dict[str, Any]:
    """Control an active PoseBridge v3 clip in PoseAliveStudio. command: 'status' | 'preview_frame' | 'play_preview' | 'stop_preview' | 'bake_pose' | 'revert' | 'import_keyposes' | 'assign_role'."""
    return _post_json("/posealive/posebridge/control", {
        "command": command,
        "actorKey": actor_key,
        "frameIndex": frame_index,
        "loop": loop,
        "replaceExistingPoses": replace_existing_poses,
        "roleId": role_id,
        "targetActorKey": target_actor_key,
    })


# =============================================================================
# H. PHASE 3 — MATHEMATICAL CAMERA SPLINE DIRECTOR (CATMULL-ROM + SLERP + HANDHELD)
# =============================================================================

@mcp.tool()
def studio_camera_build_track(
    name: str,
    shots_json: str,
    loop: bool = False,
    preview_start: bool = True,
    auto_play: bool = False,
) -> dict[str, Any]:
    """Build a multi-shot cinematic camera track with Centripetal Catmull-Rom splines, quaternion SLERP, FOV zoom ramps, optional Perlin handheld shake, and live actor tracking. shots_json is a JSON array of shot objects: {'name': str, 'move': 'static'|'dolly_in'|'dolly_out'|'orbit'|'crane_up'|'crane_down'|'pan_between'|'custom_keyframes', 'durationSec': float, 'shotType': str, 'targetKeys': [int,...], 'azimuthDeg': float, 'startAzimuthDeg': float, 'endAzimuthDeg': float, 'elevationDeg': float, 'fov': float, 'endFov': float, 'lineOfActionSide': 1|-1, 'ruleOfThirdsX': float, 'handheldAmplitude': float, 'trackActorKey': int, 'easing': 'smoothstep'|'linear'|'ease_in'|'ease_out'|'ease_in_out_cubic'}."""
    try:
        shots = json.loads(shots_json)
    except Exception as exc:
        return {"ok": False, "error": f"Invalid shots_json: {exc}"}
    if not isinstance(shots, list) or not shots:
        return {"ok": False, "error": "shots_json must be a non-empty JSON list of shot objects."}
    return _post_json("/camera/build_track", {
        "name": name,
        "shots": shots,
        "loop": loop,
        "previewStart": preview_start,
        "autoPlay": auto_play,
    })


@mcp.tool()
def studio_camera_director_control(command: str = "status", time_sec: float = 0.0) -> dict[str, Any]:
    """Control Camera Director playback, scrubbing, and Timeline 1.5.6 baking. command: 'status' | 'play' | 'pause' | 'stop' | 'scrub' | 'clear' | 'bake_timeline' | 'remove_timeline'."""
    return _post_json("/camera/director", {"command": command, "timeSec": time_sec})


# =============================================================================
# I. PHASE 4 — MASTER STORYBOARD COMPILER, CONTACT SHEET, TIMELINE & VIDEOEXPORT
# =============================================================================

@mcp.tool()
def studio_capture_storyboard_strip(
    timestamps: list[float],
    title: str = "Storyboard Contact Sheet",
    hide_ui: bool = True,
    restore_camera: bool = True,
) -> McpImage:
    """Scrub AutomaticStudio + PoseAliveStudio + Camera Director synchronously across 1..6 timestamps and return a single labeled 2x2 or 3x2 Storyboard Contact Sheet JPEG to verify every cut and spline move visually."""
    clean_ts = [float(t) for t in timestamps[:6]] if timestamps else [0.0]
    resp = _post_json("/capture/storyboard_strip", {
        "timestamps": clean_ts,
        "hideUi": hide_ui,
        "restoreCamera": restore_camera,
    }, timeout=60.0)
    if not resp.get("ok"):
        raise RuntimeError(resp.get("error", "Storyboard strip capture failed."))

    jpg = build_storyboard_contact_sheet_jpeg(resp.get("frames") or [], title=title, panel_width=560)
    ts = int(time.time())
    (WORK_DIR / f"storyboard_strip_{ts}.jpg").write_bytes(jpg)
    _prune_work_dir("storyboard_strip_", keep=20)
    return McpImage(data=jpg, format="jpeg")


@mcp.tool()
def studio_compile_storyboard(storyboard_json: str) -> dict[str, Any]:
    """1-call Master Director Storyboard Compiler. Accepts JSON with optional keys: 'name', 'environment', 'lightingRig', 'poseAlive' ({'alignments', 'pinFeetKeys', 'headAims', 'proceduralLife'}), 'characterLanes' (AutomaticStudio lanes), 'cameraShots' (Camera Director shots), 'bakeToTimeline' (bool), 'bakePoseAlive' (bool), 'poseAliveFps' (int), 'autoPlay' (bool)."""
    try:
        sb = json.loads(storyboard_json)
    except Exception as exc:
        return {"ok": False, "error": f"Invalid storyboard_json: {exc}"}
    if not isinstance(sb, dict):
        return {"ok": False, "error": "storyboard_json must be a JSON object."}
    return _post_json("/director/compile_storyboard", sb, timeout=60.0)


@mcp.tool()
def studio_master_timeline_sync(
    bake_automatic_studio: bool = True,
    bake_pose_alive: bool = False,
    bake_camera: bool = True,
    pose_alive_fps: int = 10,
    duration_sec: float = 0.0,
) -> dict[str, Any]:
    """Synchronize and bake AutomaticStudio ('Sequence Time'), optional PoseAliveStudio FK/IK tracks, and HS2_Studio_MCP ('Camera Director') onto one unified Timeline 1.5.6 duration ready for VideoExport 2.1.1."""
    return _post_json("/timeline/sync_master", {
        "bakeAutomaticStudio": bake_automatic_studio,
        "bakePoseAlive": bake_pose_alive,
        "bakeCamera": bake_camera,
        "poseAliveFps": pose_alive_fps,
        "durationSec": duration_sec,
    }, timeout=45.0)


@mcp.tool()
def studio_timeline_control(command: str = "status", time_sec: float = 0.0, hide_guides: bool = False) -> dict[str, Any]:
    """Control Timeline 1.5.6 playback directly. command: 'status' | 'play' | 'pause' | 'stop' | 'seek' | 'toggle_ui'. Pass hide_guides=True with 'play' for a clean gizmo-free cinema preview."""
    return _post_json("/timeline/control", {"command": command, "timeSec": time_sec, "hideGuides": hide_guides})


@mcp.tool()
def studio_video_export(command: str = "status") -> dict[str, Any]:
    """Inspect or trigger VideoExport 2.1.1 for MP4/GIF rendering. command: 'status' | 'toggle_ui' | 'start_recording' | 'stop_recording'."""
    return _post_json("/video_export/control", {"command": command})


if __name__ == "__main__":
    mcp.run()
