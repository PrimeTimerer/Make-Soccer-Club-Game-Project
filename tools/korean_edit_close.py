"""Localize the rotated Japanese magazine headlines in sb3/edit_close.par.

tex_edit_close_02.dds:
  - Left magazine ("SOCCER PEOPLE", ~9.5 deg CCW): MENU bullets + 电击就任! / 新世代の挑戦。
  - Top-right magazine ("SCOOP!", ~9.5 deg CCW): 期待の新監督に独占インタビュー
tex_edit_close_03.dds:
  - Magazine ("SUPPORTER / NEW HERO", ~23.5 deg CCW vertical): データから読み解く / シーズン期待の若手！

Preserves PAR structure, DDS headers, and every pixel outside the edited text boxes.
Uses DXT5 block-selective re-encoding from korean_ui_labels.py.
"""
import math
import sys
from io import BytesIO
from pathlib import Path
from PIL import Image, ImageDraw, ImageFilter, ImageFont

sys.path.insert(0, str(Path(__file__).resolve().parent))
from saka_par import entries  # noqa: E402
from korean_refine import ROOT, OVERLAY  # noqa: E402
from korean_ui_labels import FONTS, PREVIEW, encode_like, replace_relocating, source_of  # noqa: E402

sys.stdout.reconfigure(encoding="utf-8")


def inpaint_rot_rect(im, cx, cy, w, h, deg, mode="bright", thr=30, pad=1):
    """Replace pixels matching bright/dark/red text inside a rotated rect with local background median."""
    ca, sa = math.cos(math.radians(deg)), math.sin(math.radians(deg))
    px = im.load()
    W, H = im.size
    rad = int(math.hypot(w, h) / 2) + pad + 8
    x0, x1 = max(0, int(cx - rad)), min(W, int(cx + rad + 1))
    y0, y1 = max(0, int(cy - rad)), min(H, int(cy + rad + 1))

    # Build a mask of the rotated rect
    inside = []
    bg_samples = []
    hw, hh = w / 2.0, h / 2.0
    for y in range(y0, y1):
        dy = y - cy
        for x in range(x0, x1):
            dx = x - cx
            u = dx * ca - dy * sa
            v = dx * sa + dy * ca
            if abs(u) <= hw and abs(v) <= hh:
                inside.append((x, y, px[x, y]))
            elif abs(u) <= hw + 6 and abs(v) <= hh + 6:
                r, g, b, a = px[x, y]
                if a > 200:
                    bg_samples.append((r, g, b))

    if not bg_samples:
        return
    # Use a fast strip-wise background estimate: sample just above and below each row of text
    # First identify foreground pixels by contrast vs mode
    def is_fg(r, g, b):
        lum = 0.299 * r + 0.587 * g + 0.114 * b
        if mode == "bright":
            return lum > thr
        elif mode == "dark":
            return lum < thr
        elif mode == "red":
            return (r - g) > thr and (r - b) > thr
        return False

    # Sample strip colors at a few points along u axis, just outside v = +/- (hh + 3)
    def sample_bg(x, y):
        # Collect nearby non-fg pixels within a small radius
        rs, gs, bs = [], [], []
        for oy in (-10, -7, -4, 4, 7, 10):
            for ox in (-10, -5, 0, 5, 10):
                nx, ny = x + ox, y + oy
                if 0 <= nx < W and 0 <= ny < H:
                    r, g, b, a = px[nx, ny]
                    if a > 200 and not is_fg(r, g, b):
                        rs.append(r); gs.append(g); bs.append(b)
        if not rs:
            return None
        rs.sort(); gs.sort(); bs.sort()
        m = len(rs) // 2
        return (rs[m], gs[m], bs[m], 255)

    # First mark fg pixels and dilate slightly
    fg = set()
    for x, y, (r, g, b, a) in inside:
        if a > 200 and is_fg(r, g, b):
            fg.add((x, y))
    if pad > 0:
        dil = set(fg)
        for x, y in fg:
            for oy in range(-pad, pad + 1):
                for ox in range(-pad, pad + 1):
                    nx, ny = x + ox, y + oy
                    if 0 <= nx < W and 0 <= ny < H:
                        dil.add((nx, ny))
        fg = dil

    updates = []
    for x, y in fg:
        c = sample_bg(x, y)
        if c is not None:
            updates.append((x, y, c))
    for x, y, c in updates:
        px[x, y] = c


def paste_rot_text(im, text, cx, cy, size, color, deg, weight="bold", vertical=False,
                   outline=None, shadow=None, squeeze=1.0, align="center"):
    font = ImageFont.truetype(FONTS[weight], size)
    lines = list(text) if vertical else text.split("\n")
    probe = ImageDraw.Draw(Image.new("L", (1, 1)))
    boxes = [probe.textbbox((0, 0), ln, font=font) for ln in lines]
    lh = max(b[3] - b[1] for b in boxes)
    gap = max(1, size // (6 if vertical else 5))
    w = max(b[2] - b[0] for b in boxes)
    h = lh * len(lines) + gap * (len(lines) - 1)
    mask = Image.new("L", (w + 16, h + 16), 0)
    d = ImageDraw.Draw(mask)
    for i, (ln, b) in enumerate(zip(lines, boxes)):
        lw = b[2] - b[0]
        x = 8 + (0 if align == "left" else w - lw if align == "right" else (w - lw) // 2) - b[0]
        y = 8 + i * (lh + gap) - b[1]
        d.text((x, y), ln, font=font, fill=255)
    if squeeze != 1.0:
        mask = mask.resize((max(1, int(round(mask.width * squeeze))), mask.height), Image.LANCZOS)
    mask = mask.rotate(deg, resample=Image.BICUBIC, expand=True)

    if outline:
        oc, ow = outline
        pad = ow + 2
        wide = Image.new("L", (mask.width + pad * 2, mask.height + pad * 2), 0)
        wide.paste(mask, (pad, pad))
        rim = wide.filter(ImageFilter.MaxFilter(2 * ow + 1)).filter(ImageFilter.GaussianBlur(0.5))
        layer = Image.new("RGBA", wide.size, tuple(oc) + (0,))
        layer.putalpha(rim)
        top = Image.new("RGBA", wide.size, tuple(color) + (0,))
        top.putalpha(wide)
        layer.alpha_composite(top)
    elif shadow:
        sc, off, alpha = shadow
        pad = abs(off) + 4
        wide = Image.new("L", (mask.width + pad * 2, mask.height + pad * 2), 0)
        wide.paste(mask, (pad + off, pad + off))
        wide = wide.filter(ImageFilter.GaussianBlur(1.5)).point(lambda v: int(v * alpha))
        layer = Image.new("RGBA", wide.size, tuple(sc) + (0,))
        layer.putalpha(wide)
        top_m = Image.new("L", wide.size, 0)
        top_m.paste(mask, (pad, pad))
        top = Image.new("RGBA", wide.size, tuple(color) + (0,))
        top.putalpha(top_m)
        layer.alpha_composite(top)
    else:
        layer = Image.new("RGBA", mask.size, tuple(color) + (0,))
        layer.putalpha(mask)

    px = int(round(cx - layer.width / 2))
    py = int(round(cy - layer.height / 2))
    im.alpha_composite(layer, (px, py))


def localize_02(im):
    deg = 9.0  # CCW rotation matching magazine cover tilt
    # 1. Left magazine MENU strip (3 bright white lines on dark bar)
    # Paint the dark banner area cleanly for all 3 lines (leaving "MENU" red header untouched)
    inpaint_rot_rect(im, 198, 283, 285, 28, deg, mode="bright", thr=125, pad=2)
    inpaint_rot_rect(im, 158, 308, 200, 24, deg, mode="bright", thr=125, pad=2)
    inpaint_rot_rect(im, 158, 336, 200, 28, deg, mode="bright", thr=125, pad=2)

    paste_rot_text(im, "특집! 클럽 만들기의 미래", 192, 284, 16, (238, 234, 224), deg,
                   shadow=((20, 20, 18), 1, 0.7), squeeze=0.88)
    paste_rot_text(im, "최고의 클럽의 조건", 156, 309, 15, (238, 234, 224), deg,
                   shadow=((20, 20, 18), 1, 0.7), squeeze=0.92)
    paste_rot_text(im, "업계에 부는 새 바람", 156, 333, 15, (238, 234, 224), deg,
                   shadow=((20, 20, 18), 1, 0.7), squeeze=0.92)

    # 2. Left magazine main headline: 電撃就任！ (cream/white) & 新世代の挑戦。 (red)
    inpaint_rot_rect(im, 474, 322, 286, 68, deg, mode="bright", thr=165, pad=3)
    inpaint_rot_rect(im, 474, 386, 266, 58, deg, mode="red", thr=28, pad=3)

    paste_rot_text(im, "전격 취임!", 470, 322, 50, (242, 236, 214), deg,
                   outline=((38, 34, 28), 2), squeeze=0.96)
    paste_rot_text(im, "신세대의 도전.", 472, 386, 36, (206, 56, 44), deg,
                   outline=((240, 232, 210), 1), squeeze=0.96)

    # 3. Top-right magazine SCOOP! subtitle: 期待の新監督に独占インタビュー
    inpaint_rot_rect(im, 845, 16, 310, 32, 8.0, mode="bright", thr=140, pad=2)
    paste_rot_text(im, "기대의 신감독 독점 인터뷰", 838, 18, 18, (240, 238, 230), 8.0,
                   shadow=((15, 15, 15), 1, 0.8), squeeze=0.95)


def localize_03(im):
    # Vertical red text rotated ~23.5 deg CCW along the player's left side
    deg = 23.5
    inpaint_rot_rect(im, 266, 526, 54, 355, deg, mode="red", thr=20, pad=3)
    inpaint_rot_rect(im, 214, 565, 54, 365, deg, mode="red", thr=20, pad=3)

    paste_rot_text(im, "데이터로 읽어내는", 266, 526, 27, (192, 52, 46), deg,
                   vertical=True, outline=((245, 240, 228), 1))
    paste_rot_text(im, "시즌 기대의 유망주!", 214, 565, 26, (192, 52, 46), deg,
                   vertical=True, outline=((245, 240, 228), 1))


def main():
    preview = "--preview" in sys.argv
    rel = "sb3/edit_close.par"
    source = source_of(rel)
    repl = {}
    for name, _, _, _, payload in entries(source):
        if name not in ("tex_edit_close_02.dds", "tex_edit_close_03.dds"):
            continue
        im = Image.open(BytesIO(payload)).convert("RGBA")
        before = im.copy()
        if name == "tex_edit_close_02.dds":
            localize_02(im)
        else:
            localize_03(im)
        new, changed = encode_like(payload, im)
        repl[name] = new
        print(f"{rel} {name}: {changed} DXT5 blocks re-encoded")
        if preview:
            PREVIEW.mkdir(parents=True, exist_ok=True)
            check = Image.open(BytesIO(new)).convert("RGBA")
            side = Image.new("RGB", (im.width * 2 + 8, im.height), (90, 96, 104))
            side.paste(before.convert("RGB"), (0, 0))
            side.paste(check.convert("RGB"), (im.width + 8, 0))
            side.save(PREVIEW / f"edit_close__{Path(name).stem}.png")
    dest = OVERLAY / rel
    dest.parent.mkdir(parents=True, exist_ok=True)
    dest.write_bytes(replace_relocating(source, repl))
    print(f"Wrote {dest}")


if __name__ == "__main__":
    main()
