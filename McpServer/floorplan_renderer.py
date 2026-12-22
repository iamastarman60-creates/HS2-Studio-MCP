"""
Top-Down 2D Room Floorplan & Composite Director View Renderer for HS2-Studio-MCP v0.5.0.

Calibrated for HS2 StudioNEOV2 units (1.0 unit = 10.5 cm, ~9.52 units = 1.0 meter).
Supports Windows CJK fonts (Meiryo / Yu Gothic / MS Gothic) so Japanese map & prop names render cleanly.
"""
from __future__ import annotations

import io
import math
import os
from typing import Any

from PIL import Image, ImageDraw, ImageFont

_FONT_CACHE: dict[int, ImageFont.FreeTypeFont | ImageFont.ImageFont] = {}


def _get_font(size: int = 12) -> ImageFont.FreeTypeFont | ImageFont.ImageFont:
    if size in _FONT_CACHE:
        return _FONT_CACHE[size]
    win_fonts = os.path.join(os.environ.get("WINDIR", r"C:\Windows"), "Fonts")
    candidates = [
        os.path.join(win_fonts, "meiryo.ttc"),
        os.path.join(win_fonts, "YuGothM.ttc"),
        os.path.join(win_fonts, "msgothic.ttc"),
        os.path.join(win_fonts, "segoeui.ttf"),
        "/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf",
    ]
    for fp in candidates:
        if os.path.isfile(fp):
            try:
                f = ImageFont.truetype(fp, size=size)
                _FONT_CACHE[size] = f
                return f
            except Exception:
                continue
    f = ImageFont.load_default()
    _FONT_CACHE[size] = f
    return f


def _safe_text(text: str, font: Any) -> str:
    # Only strip non-ASCII if running on Pillow's Latin-only bitmap fallback
    if isinstance(font, ImageFont.FreeTypeFont):
        return text
    return text.encode("ascii", errors="ignore").decode("ascii").strip() or "Map"


def _collect_xz_bounds(manifest: dict[str, Any]) -> tuple[float, float, float, float]:
    xs: list[float] = []
    zs: list[float] = []

    def add_pt(p: Any) -> None:
        if isinstance(p, (list, tuple)) and len(p) >= 3:
            xs.append(float(p[0]))
            zs.append(float(p[2]))

    for a in manifest.get("actors") or []:
        add_pt(a.get("rootPos"))
        add_pt(a.get("aabbMin"))
        add_pt(a.get("aabbMax"))
    for p in manifest.get("props") or []:
        if p.get("isRoomShell"):
            continue
        add_pt(p.get("rootPos"))
        add_pt(p.get("aabbMin"))
        add_pt(p.get("aabbMax"))
    for l in manifest.get("lights") or []:
        add_pt(l.get("pos"))

    cam = manifest.get("camera") or {}
    add_pt(cam.get("pos"))
    add_pt(cam.get("target"))

    if not xs or not zs:
        return -30.0, 30.0, -30.0, 30.0

    min_x, max_x = min(xs), max(xs)
    min_z, max_z = min(zs), max(zs)
    span = max(max_x - min_x, max_z - min_z, 30.0)
    pad = max(8.0, span * 0.20)
    cx = 0.5 * (min_x + max_x)
    cz = 0.5 * (min_z + max_z)
    half = 0.5 * span + pad
    return cx - half, cx + half, cz - half, cz + half


def render_floorplan_image(manifest: dict[str, Any], size: int = 720) -> Image.Image:
    """Render a labeled top-down XZ floorplan PIL Image from `/spatial/manifest` JSON."""
    img = Image.new("RGB", (size, size), (22, 25, 32))
    draw = ImageDraw.Draw(img)
    font_sm = _get_font(11)
    font_hdr = _get_font(13)

    pad_px = 52
    plot = size - 2 * pad_px
    min_x, max_x, min_z, max_z = _collect_xz_bounds(manifest)
    span = max(1e-3, max_x - min_x)

    def to_px(wx: float, wz: float) -> tuple[float, float]:
        u = (wx - min_x) / span
        v = (wz - min_z) / span
        return pad_px + u * plot, pad_px + (1.0 - v) * plot

    # 1. Grid in HS2 Studio units (10u ≈ 1.05m)
    step = 10 if span <= 120 else (20 if span <= 260 else 50)
    gx0 = int(math.floor(min_x / step) * step)
    gx1 = int(math.ceil(max_x / step) * step)
    gz0 = int(math.floor(min_z / step) * step)
    gz1 = int(math.ceil(max_z / step) * step)

    for gx in range(gx0, gx1 + 1, step):
        px, _ = to_px(float(gx), min_z)
        if pad_px <= px <= size - pad_px:
            col = (64, 72, 90) if gx == 0 else (34, 39, 49)
            draw.line([(px, pad_px), (px, size - pad_px)], fill=col, width=1)
            draw.text((px - 10, size - pad_px + 8), f"{gx}u", fill=(140, 150, 170), font=font_sm)

    for gz in range(gz0, gz1 + 1, step):
        _, py = to_px(min_x, float(gz))
        if pad_px <= py <= size - pad_px:
            col = (64, 72, 90) if gz == 0 else (34, 39, 49)
            draw.line([(pad_px, py), (size - pad_px, py)], fill=col, width=1)
            draw.text((6, py - 6), f"{gz}u", fill=(140, 150, 170), font=font_sm)

    draw.rectangle([pad_px, pad_px, size - pad_px, size - pad_px], outline=(75, 85, 105), width=2)

    # 2. Non-shell props
    visible_props = 0
    for prop in manifest.get("props") or []:
        if prop.get("isRoomShell"):
            continue
        visible_props += 1
        bmin = prop.get("aabbMin") or prop.get("rootPos") or [0, 0, 0]
        bmax = prop.get("aabbMax") or prop.get("rootPos") or [0, 0, 0]
        x0, y0 = to_px(float(bmin[0]), float(bmax[2]))
        x1, y1 = to_px(float(bmax[0]), float(bmin[2]))
        if abs(x1 - x0) < 6:
            cx = 0.5 * (x0 + x1)
            x0, x1 = cx - 3, cx + 3
        if abs(y1 - y0) < 6:
            cy = 0.5 * (y0 + y1)
            y0, y1 = cy - 3, cy + 3
        draw.rectangle([x0, y0, x1, y1], fill=(34, 62, 82), outline=(85, 165, 205), width=1)
        if (x1 - x0) >= 24 and (y1 - y0) >= 16:
            lbl = _safe_text(f"#{prop.get('objectKey')} {str(prop.get('name', ''))[:12]}", font_sm)
            draw.text((x0 + 2, y0 + 2), lbl, fill=(185, 222, 245), font=font_sm)

    # 3. Studio Lights (compact dots when >10 lights to avoid label clutter)
    lights_list = manifest.get("lights") or []
    show_light_labels = len(lights_list) <= 10
    for lt in lights_list:
        pos = lt.get("pos") or [0, 0, 0]
        lx, ly = to_px(float(pos[0]), float(pos[2]))
        if show_light_labels:
            r = 6
            draw.polygon([(lx, ly - r), (lx + r, ly), (lx, ly + r), (lx - r, ly)], fill=(245, 195, 66), outline=(255, 240, 180))
            draw.text((lx + 8, ly - 6), f"L#{lt.get('objectKey')}", fill=(245, 210, 110), font=font_sm)
        else:
            draw.ellipse([lx - 2, ly - 2, lx + 2, ly + 2], fill=(225, 175, 55))

    # 4. Characters (coral circles + facing arrows)
    for act in manifest.get("actors") or []:
        rp = act.get("rootPos") or [0, 0, 0]
        fwd = act.get("forwardXZ") or [0, 0, 1]
        ax, ay = to_px(float(rp[0]), float(rp[2]))
        bmin = act.get("aabbMin")
        bmax = act.get("aabbMax")
        rad_px = 14.0
        if bmin and bmax:
            bw = abs(float(bmax[0]) - float(bmin[0]))
            bd = abs(float(bmax[2]) - float(bmin[2]))
            rad_px = max(9.0, min(26.0, 0.5 * max(bw, bd) / span * plot))
        draw.ellipse([ax - rad_px, ay - rad_px, ax + rad_px, ay + rad_px], fill=(205, 78, 102), outline=(255, 195, 205), width=2)
        fx, fz = float(fwd[0]), float(fwd[2])
        ex, ey = to_px(float(rp[0]) + fx * 5.0, float(rp[2]) + fz * 5.0)
        draw.line([(ax, ay), (ex, ey)], fill=(255, 235, 140), width=3)
        draw.ellipse([ex - 3, ey - 3, ex + 3, ey + 3], fill=(255, 235, 140))
        lbl = _safe_text(f"#{act.get('objectKey')} {str(act.get('name', 'Actor'))[:16]}", font_sm)
        draw.text((ax + rad_px + 4, ay - 6), lbl, fill=(255, 225, 230), font=font_sm)

    # 5. Camera + target + horizontal FOV frustum
    cam = manifest.get("camera") or {}
    cpos = cam.get("pos")
    ctgt = cam.get("target")
    if isinstance(cpos, list) and len(cpos) >= 3 and isinstance(ctgt, list) and len(ctgt) >= 3:
        cx, cy = to_px(float(cpos[0]), float(cpos[2]))
        tx, ty = to_px(float(ctgt[0]), float(ctgt[2]))
        dx = float(ctgt[0]) - float(cpos[0])
        dz = float(ctgt[2]) - float(cpos[2])
        dist_xz = max(3.0, math.hypot(dx, dz))
        base_ang = math.atan2(dz, dx)
        vfov = float(cam.get("fov", 35.0))
        aspect = float(cam.get("aspect", 16.0 / 9.0))
        hfov_half = math.atan(math.tan(math.radians(vfov) * 0.5) * aspect)
        cone_len = min(max(dist_xz * 1.15, 12.0), span * 0.65)
        lx, ly = to_px(float(cpos[0]) + math.cos(base_ang + hfov_half) * cone_len, float(cpos[2]) + math.sin(base_ang + hfov_half) * cone_len)
        rx, ry = to_px(float(cpos[0]) + math.cos(base_ang - hfov_half) * cone_len, float(cpos[2]) + math.sin(base_ang - hfov_half) * cone_len)
        draw.line([(cx, cy), (lx, ly)], fill=(95, 235, 165), width=2)
        draw.line([(cx, cy), (rx, ry)], fill=(95, 235, 165), width=2)
        draw.line([(cx, cy), (tx, ty)], fill=(70, 175, 125), width=1)
        draw.rectangle([cx - 6, cy - 6, cx + 6, cy + 6], fill=(95, 235, 165), outline=(230, 255, 240), width=2)
        draw.ellipse([tx - 4, ty - 4, tx + 4, ty + 4], outline=(95, 235, 165), width=2)
        draw.text((cx + 9, cy - 6), f"CAM ({vfov:.0f}deg)", fill=(150, 250, 195), font=font_sm)

    map_info = manifest.get("map") or {}
    map_no = map_info.get("mapNo", -1)
    raw_name = str(map_info.get("name") or f"Map #{map_no}")
    map_label = _safe_text(raw_name, font_hdr)
    if not map_label:
        map_label = f"Map #{map_no}"
    header = (
        f"TOP-DOWN XZ (10u=1.05m) | {map_label} (#{map_no}) | "
        f"Actors:{len(manifest.get('actors') or [])} Props:{visible_props} Lights:{len(lights_list)}"
    )
    draw.rectangle([0, 0, size, 30], fill=(15, 18, 24))
    draw.text((10, 7), header, fill=(220, 230, 245), font=font_hdr)
    return img


def build_director_composite_jpeg(
    viewport_img: Image.Image,
    manifest: dict[str, Any] | None = None,
    target_height: int = 640,
) -> bytes:
    """Stitch clean Studio viewport (left) + labeled Top-Down Floorplan (right) into a single JPEG."""
    vp = viewport_img.convert("RGB")
    vp_w = max(320, int(round(vp.width * (target_height / max(1, vp.height)))))
    vp = vp.resize((vp_w, target_height), Image.Resampling.LANCZOS)

    if manifest is None or not manifest.get("ok"):
        buf = io.BytesIO()
        vp.save(buf, format="JPEG", quality=86)
        return buf.getvalue()

    fp = render_floorplan_image(manifest, size=target_height)
    footer_h = 28
    canvas = Image.new("RGB", (vp.width + fp.width, target_height + footer_h), (14, 16, 22))
    canvas.paste(vp, (0, 0))
    canvas.paste(fp, (vp.width, 0))
    draw = ImageDraw.Draw(canvas)
    font_ft = _get_font(12)
    draw.line([(vp.width, 0), (vp.width, target_height)], fill=(70, 80, 100), width=2)

    cam = manifest.get("camera") or {}
    cpos = cam.get("pos") or [0, 0, 0]
    ctgt = cam.get("target") or [0, 0, 0]
    footer = (
        f"VIEWPORT + FLOORPLAN | CamPos: [{cpos[0]:.1f}, {cpos[1]:.1f}, {cpos[2]:.1f}] -> "
        f"Target: [{ctgt[0]:.1f}, {ctgt[1]:.1f}, {ctgt[2]:.1f}] | FOV: {cam.get('fov', 35)}deg | 10u = 1.05m"
    )
    draw.text((12, target_height + 6), footer, fill=(185, 200, 220), font=font_ft)

    buf = io.BytesIO()
    canvas.save(buf, format="JPEG", quality=85)
    return buf.getvalue()


def build_storyboard_contact_sheet_jpeg(
    frames: list[dict[str, Any]],
    title: str = "HS2 Studio Storyboard Contact Sheet",
    panel_width: int = 560,
) -> bytes:
    """Stitch 1..6 captured timestamp frames into a labeled 2x2 or 3x2 cinematic contact sheet JPEG."""
    import base64

    pil_frames: list[tuple[Image.Image, str]] = []
    for f in frames:
        b64 = f.get("jpegBase64") or ""
        if not b64:
            continue
        raw = base64.b64decode(b64)
        im = Image.open(io.BytesIO(raw)).convert("RGB")
        ph = max(180, int(round(im.height * (panel_width / max(1, im.width)))))
        im = im.resize((panel_width, ph), Image.Resampling.LANCZOS)

        t_sec = float(f.get("timeSec", 0.0))
        shot = str(f.get("shotName") or "Scene")
        cam = f.get("camera") or {}
        fov = cam.get("fov", 32)
        cpos = cam.get("pos") or [0, 0, 0]
        label = f"t={t_sec:.2f}s | {shot[:24]} | FOV {fov}deg | Pos[{cpos[0]:.1f},{cpos[1]:.1f},{cpos[2]:.1f}]"
        pil_frames.append((im, label))

    if not pil_frames:
        raise RuntimeError("No valid storyboard frames returned by Studio bridge.")

    n = len(pil_frames)
    cols = 1 if n == 1 else (2 if n <= 4 else 3)
    rows = int(math.ceil(n / cols))
    pw, ph = pil_frames[0][0].size
    hdr_h = 32
    lbl_h = 24
    pad = 8

    cw = cols * pw + (cols + 1) * pad
    ch = hdr_h + rows * (ph + lbl_h) + (rows + 1) * pad
    canvas = Image.new("RGB", (cw, ch), (15, 18, 24))
    draw = ImageDraw.Draw(canvas)
    font_hdr = _get_font(14)
    font_lbl = _get_font(12)

    draw.rectangle([0, 0, cw, hdr_h], fill=(22, 27, 38))
    draw.text((12, 8), _safe_text(f"{title} ({n} frames)", font_hdr), fill=(225, 236, 250), font=font_hdr)

    for idx, (im, lbl) in enumerate(pil_frames):
        r = idx // cols
        c = idx % cols
        x = pad + c * (pw + pad)
        y = hdr_h + pad + r * (ph + lbl_h + pad)
        draw.rectangle([x - 1, y - 1, x + pw, y + ph + lbl_h], outline=(65, 78, 102), width=1)
        draw.rectangle([x, y, x + pw, y + lbl_h], fill=(24, 30, 42))
        draw.text((x + 6, y + 4), _safe_text(lbl, font_lbl), fill=(195, 228, 250), font=font_lbl)
        canvas.paste(im, (x, y + lbl_h))

    buf = io.BytesIO()
    canvas.save(buf, format="JPEG", quality=86)
    return buf.getvalue()
