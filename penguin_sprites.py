"""Procedural pixel-art generator for the blue-and-white plush penguin desktop pet.

Every frame is rasterised from a small pose description (body squash/stretch,
flipper angles, foot lifts, eye style, extras), so animations stay on-model and
are easy to tweak. Run:  .venv/bin/python penguin_sprites.py
"""
import json
import math
import os

from PIL import Image

CELL = 56          # frame size in pixels (square)
GROUND = 52        # y of the feet's contact line inside a cell
CX = 28            # horizontal centre of the character
SCALE = 4          # upscale factor for the preview sheet / GIFs
OUT = os.path.join(os.path.dirname(os.path.abspath(__file__)), "sprites")

# Palette sampled from the reference plush, nudged for readability at small size.
P = {
    "outline":   (58, 70, 112, 255),
    "blue":      (170, 192, 232, 255),
    "blue_hi":   (198, 214, 244, 255),
    "blue_sh":   (134, 157, 205, 255),
    "white":     (255, 255, 255, 255),
    "white_sh":  (221, 229, 244, 255),
    "yellow":    (253, 225, 118, 255),
    "yellow_hi": (255, 242, 178, 255),
    "yellow_sh": (232, 188, 78, 255),
    "eye":       (38, 38, 56, 255),
    "eye_hi":    (255, 255, 255, 255),
    "blush":     (247, 172, 192, 255),
    "mouth":     (196, 104, 96, 255),
    "ball":      (122, 196, 236, 255),
    "ball_hi":   (226, 246, 255, 255),
    "spark":     (255, 236, 140, 255),
    "z":         (120, 140, 196, 255),
    "shadow":    (40, 50, 90, 60),
}

DEFAULT = dict(
    dx=0.0, dy=0.0, bw=1.0, bh=1.0, head_dx=0.0, head_dy=0.0, look=0.0,
    eyes="happy", beak="closed", blush=True,
    fl_l=14.0, fl_r=14.0, front_l=False, front_r=False,
    foot_l=(0.0, 0.0), foot_r=(0.0, 0.0), feet="stand",
    shadow=1.0, extras=(),
)


def pose(**kw):
    p = dict(DEFAULT)
    p.update(kw)
    return p


def ell(px, py, cx, cy, rx, ry):
    return ((px - cx) / rx) ** 2 + ((py - cy) / ry) ** 2


class Canvas:
    def __init__(self):
        self.col = [[None] * CELL for _ in range(CELL)]
        self.grp = [[None] * CELL for _ in range(CELL)]

    def fill(self, test, color, group):
        for y in range(CELL):
            for x in range(CELL):
                c = test(x + 0.5, y + 0.5)
                if c:
                    self.col[y][x] = color(x + 0.5, y + 0.5) if callable(color) else color
                    self.grp[y][x] = group

    def put(self, x, y, color, group="detail"):
        x, y = int(round(x)), int(round(y))
        if 0 <= x < CELL and 0 <= y < CELL:
            self.col[y][x] = color
            self.grp[y][x] = group


def light(nx, ny):
    """Top-left key light: >0 is lit, <0 is in shade."""
    return -0.62 * nx - 0.78 * ny


def render(p):
    cv = Canvas()
    G = GROUND + p["dy"]
    cx = CX + p["dx"]
    bw, bh = p["bw"], p["bh"]
    sitting = p["feet"] == "sit"

    # ---- geometry -------------------------------------------------------
    low_cx, low_cy, low_rx, low_ry = cx, G - 11.5 * bh, 13.2 * bw, 11.8 * bh
    hx = cx + p["head_dx"]
    hcy = G - 26.5 * bh + p["head_dy"]
    head_rx, head_ry = 11.4 * (1 + (bw - 1) * 0.5), 10.2 * (1 + (bh - 1) * 0.4)
    fx = hx + p["look"]  # face features shift to show where it's looking

    def in_body(x, y):
        return (ell(x, y, low_cx, low_cy, low_rx, low_ry) <= 1
                or ell(x, y, hx, hcy, head_rx, head_ry) <= 1)

    # ---- flippers -------------------------------------------------------
    def flipper(side, angle, front):
        sgn = -1 if side == "l" else 1
        pvx, pvy = cx + sgn * 11.0 * bw, G - 19.5 * bh
        t = math.radians(angle)
        ax, ay = sgn * math.sin(t), math.cos(t)       # axis, shoulder -> tip
        # v below is measured along the perpendicular that faces the belly
        L, R = 7.6, 2.9

        def test(x, y):
            dxp, dyp = x - pvx, y - pvy
            u = dxp * ax + dyp * ay
            v = dxp * (-ay * sgn) + dyp * (ax * sgn)
            return ((u - 6.2) / L) ** 2 + (v / R) ** 2 <= 1

        def color(x, y):
            dxp, dyp = x - pvx, y - pvy
            u = dxp * ax + dyp * ay
            v = dxp * (-ay * sgn) + dyp * (ax * sgn)
            # v > 0 is the side facing the belly (inner, lighter fabric)
            if v > 1.3:
                return P["white_sh"] if u > 10 else P["white"]
            if u > 11.5 or v < -1.6:
                return P["blue_sh"]
            return P["blue"]

        cv.fill(test, color, "flip_" + side)

    if not p["front_l"]:
        flipper("l", p["fl_l"], False)
    if not p["front_r"]:
        flipper("r", p["fl_r"], False)

    # ---- body -----------------------------------------------------------
    def body_col(x, y):
        if ell(x, y, hx, hcy, head_rx, head_ry) <= 1 and y < hcy + 4:
            l = light((x - hx) / head_rx, (y - hcy) / head_ry)
        else:
            l = light((x - low_cx) / low_rx, (y - low_cy) / low_ry)
        if l > 0.62:
            return P["blue_hi"]
        if l < -0.5:
            return P["blue_sh"]
        return P["blue"]

    cv.fill(in_body, body_col, "body")

    # white belly + chin + eye-mask lobes (clipped to the body)
    bel_cx, bel_cy = cx + p["look"] * 0.35 + p["head_dx"] * 0.3, G - 10.6 * bh
    bel_rx, bel_ry = 9.8 * bw, 10.4 * bh
    lobe_dx = 4.9

    def in_white(x, y):
        if not in_body(x, y):
            return False
        return (ell(x, y, bel_cx, bel_cy, bel_rx, bel_ry) <= 1
                or ell(x, y, fx, hcy + 5.2, 8.6, 4.6) <= 1
                or ell(x, y, fx - lobe_dx, hcy + 0.6, 4.3, 4.6) <= 1
                or ell(x, y, fx + lobe_dx, hcy + 0.6, 4.3, 4.6) <= 1
                or (abs(y - (hcy + 9)) < 3.2 and ell(x, y, (fx + bel_cx) / 2, hcy + 9, 8.4, 3.4) <= 1))

    def white_col(x, y):
        l = light((x - bel_cx) / bel_rx, (y - bel_cy) / bel_ry)
        return P["white_sh"] if l < -0.55 else P["white"]

    cv.fill(in_white, white_col, "body")

    # ---- feet -----------------------------------------------------------
    for side, sgn in (("l", -1), ("r", 1)):
        fdx, lift = p["foot_" + side]
        if sitting:
            fcx, fcy, frx, fry = cx + sgn * 7.4 + fdx, G - 1.9 - lift, 4.8, 2.4
        else:
            fcx, fcy, frx, fry = cx + sgn * 6.0 + fdx, G - 1.6 - lift, 4.2, 2.0

        def ft(x, y, fcx=fcx, fcy=fcy, frx=frx, fry=fry):
            return ell(x, y, fcx, fcy, frx, fry) <= 1

        def fc(x, y, fcx=fcx, fcy=fcy, frx=frx, fry=fry, sgn=sgn):
            if y > fcy + 0.6:
                return P["yellow_sh"]
            if y < fcy - 0.8 and (x - fcx) * sgn < 1:
                return P["yellow_hi"]
            return P["yellow"]

        cv.fill(ft, fc, "foot")

    # ---- front flippers (drawn over the belly) ---------------------------
    if p["front_l"]:
        flipper("l", p["fl_l"], True)
    if p["front_r"]:
        flipper("r", p["fl_r"], True)

    # ---- face -------------------------------------------------------------
    ey = round(hcy + 0.4)
    for sgn in (-1, 1):
        ex = round(fx + sgn * lobe_dx - 0.5)
        draw_eye(cv, ex, ey, p["eyes"], sgn)
        if p["blush"]:
            bx = round(fx + sgn * 7.4 - 0.5)
            cv.put(bx, ey + 3, P["blush"])
            cv.put(bx + 1, ey + 3, P["blush"])

    # beak: wide, flat, soft yellow — the plush's signature
    bcx, bcy = fx, hcy + 4.0
    if p["beak"] == "open":
        def bk(x, y):
            return ell(x, y, bcx, bcy - 0.4, 4.4, 1.7) <= 1 or ell(x, y, bcx, bcy + 2.2, 3.4, 1.5) <= 1

        def bkc(x, y):
            if ell(x, y, bcx, bcy + 1.1, 2.6, 0.9) <= 1:
                return P["mouth"]
            if y > bcy + 2.2:
                return P["yellow_sh"]
            if y < bcy - 1.2:
                return P["yellow_hi"]
            return P["yellow"]
        cv.fill(bk, bkc, "beak")
    else:
        def bk(x, y):
            return ell(x, y, bcx, bcy, 4.4, 2.3) <= 1

        def bkc(x, y):
            if y > bcy + 1.0:
                return P["yellow_sh"]
            if y < bcy - 1.0 and x < bcx + 1.5:
                return P["yellow_hi"]
            return P["yellow"]
        cv.fill(bk, bkc, "beak")

    # ---- outline pass ----------------------------------------------------
    col = [row[:] for row in cv.col]
    nbr = ((1, 0), (-1, 0), (0, 1), (0, -1))
    for y in range(CELL):
        for x in range(CELL):
            g = cv.grp[y][x]
            if g is None:
                if any(0 <= x + a < CELL and 0 <= y + b < CELL and cv.grp[y + b][x + a]
                       not in (None, "fx") for a, b in nbr):
                    col[y][x] = P["outline"]
            elif g == "body":
                # separate the body from flippers/feet that touch it
                for a, b in nbr:
                    if 0 <= x + a < CELL and 0 <= y + b < CELL:
                        o = cv.grp[y + b][x + a]
                        if o in ("flip_l", "flip_r", "foot"):
                            col[y][x] = P["outline"]
                            break
            elif g in ("flip_l", "flip_r"):
                for a, b in nbr:
                    if 0 <= x + a < CELL and 0 <= y + b < CELL:
                        o = cv.grp[y + b][x + a]
                        if o in ("foot",) or (o in ("flip_l", "flip_r") and o != g):
                            col[y][x] = P["outline"]
                            break
            elif g == "beak":
                for a, b in nbr:
                    if 0 <= x + a < CELL and 0 <= y + b < CELL and cv.grp[y + b][x + a] == "body":
                        if b >= 0 or a != 0:
                            col[y][x] = P["yellow_sh"] if col[y][x] != P["mouth"] else col[y][x]
                        break

    img = Image.new("RGBA", (CELL, CELL), (0, 0, 0, 0))
    px = img.load()

    # soft ground shadow (shrinks while airborne)
    s = max(0.35, p["shadow"])
    for y in range(CELL):
        for x in range(CELL):
            if ell(x + 0.5, y + 0.5, CX + p["dx"], GROUND + 1.2, 12.5 * s, 2.0 * s) <= 1:
                px[x, y] = P["shadow"]

    for y in range(CELL):
        for x in range(CELL):
            if col[y][x] is not None:
                px[x, y] = col[y][x]

    for e in p["extras"]:
        draw_extra(px, e)
    return img


def draw_eye(cv, ex, ey, style, sgn):
    E = P["eye"]
    if style == "happy":          # closed, smiling arcs — like the plush
        for dx, dy in ((-2, 1), (-1, 0), (0, 0), (1, 0), (2, 1)):
            cv.put(ex + dx, ey + dy, E)
    elif style == "blink":        # squeezed shut
        for dx in (-2, -1, 0, 1, 2):
            cv.put(ex + dx, ey + 1, E)
    elif style == "open":         # round and shiny
        for dx in (0, 1):
            for dy in (-1, 0, 1):
                cv.put(ex + dx, ey + dy, E)
        cv.put(ex + (0 if sgn < 0 else 0), ey - 1, P["eye_hi"])
    elif style == "wide":
        for dx in (-1, 0, 1):
            for dy in (-1, 0, 1, 2):
                if not (abs(dx) == 1 and dy in (-1, 2)):
                    cv.put(ex + dx, ey + dy, E)
        cv.put(ex - 1 + (1 if sgn > 0 else 0), ey, P["eye_hi"])
        cv.put(ex, ey - 1, P["eye_hi"])
    elif style == "sleep":        # droopy U
        for dx, dy in ((-2, 0), (-1, 1), (0, 1), (1, 1), (2, 0)):
            cv.put(ex + dx, ey + dy, E)
    elif style == "squint":       # > <
        pts = ((-1, -1), (0, 0), (1, 1), (0, 2), (-1, 3)) if sgn < 0 else ((1, -1), (0, 0), (-1, 1), (0, 2), (1, 3))
        for dx, dy in pts:
            cv.put(ex + dx, ey + dy - 1, E)


def put(px, x, y, c):
    x, y = int(round(x)), int(round(y))
    if 0 <= x < CELL and 0 <= y < CELL:
        px[x, y] = c


Z_GLYPH_S = ("111", "001", "010", "100", "111")
Z_GLYPH_L = ("1111", "0001", "0010", "0100", "1000", "1111")


def draw_glyph(px, x, y, glyph, c):
    for j, row in enumerate(glyph):
        for i, ch in enumerate(row):
            if ch == "1":
                put(px, x + i, y + j, c)


def draw_extra(px, e):
    kind = e[0]
    if kind == "z":                       # ("z", x, y, big?)
        _, x, y, big = e
        draw_glyph(px, x, y, Z_GLYPH_L if big else Z_GLYPH_S, P["z"])
    elif kind == "ball":                  # ("ball", cx, cy)
        _, bx, by = e
        for y in range(CELL):
            for x in range(CELL):
                d = ell(x + 0.5, y + 0.5, bx, by, 2.9, 2.9)
                if d <= 1:
                    px[x, y] = P["ball_hi"] if (x + 0.5 - bx) + (y + 0.5 - by) < -1.6 else P["ball"]
                elif d <= 1.75 and px[x, y][3] < 255:
                    px[x, y] = P["outline"]
    elif kind == "spark":                 # ("spark", x, y, size)
        _, x, y, s = e
        put(px, x, y, P["spark"])
        for k in range(1, s + 1):
            for a, b in ((k, 0), (-k, 0), (0, k), (0, -k)):
                put(px, x + a, y + b, P["spark"])
    elif kind == "speed":                 # ("speed", y, len)
        _, y, ln = e
        for i in range(ln):
            put(px, 4 + i, y, (210, 222, 246, 200))
    elif kind == "dust":                  # ("dust", x, y)
        _, x, y = e
        for a, b in ((0, 0), (1, 0), (0, -1), (1, -1)):
            put(px, x + a, y + b, (226, 232, 246, 220))


# ---------------------------------------------------------------------------
# Animations
# ---------------------------------------------------------------------------
def anim_idle():
    breath = [1.0, 0.99, 0.975, 0.965, 0.975, 0.99, 1.0, 1.0]
    eyes = ["happy", "happy", "happy", "happy", "happy", "blink", "happy", "happy"]
    fl = [14, 15, 17, 18, 17, 15, 14, 14]
    return [pose(bh=b, bw=1 + (1 - b) * 0.6, eyes=e, fl_l=f, fl_r=f) for b, e, f in zip(breath, eyes, fl)]


def anim_walk():
    out = []
    lift_l = [0, 1.5, 2.5, 1.5, 0, 0, 0, 0]
    lift_r = [0, 0, 0, 0, 0, 1.5, 2.5, 1.5]
    sway = [0, 0.6, 1.0, 0.6, 0, -0.6, -1.0, -0.6]
    bob = [0, -0.5, -1, -0.5, 0, -0.5, -1, -0.5]
    for i in range(8):
        out.append(pose(
            dx=sway[i] * 0.6, dy=bob[i], head_dx=sway[i] * 1.2, look=2,
            eyes="open", blush=True,
            fl_l=16 + 14 * max(0, -sway[i]), fl_r=16 + 14 * max(0, sway[i]),
            foot_l=(0.8 * (lift_l[i] > 0), lift_l[i]), foot_r=(0.8 * (lift_r[i] > 0), lift_r[i]),
        ))
    return out


def anim_run():
    out = []
    lift_l = [0, 2, 3.5, 1, 0, 0]
    lift_r = [1, 0, 0, 0, 2, 3.5]
    bob = [0, -1.5, -2.5, -1, 0, -1.5]
    flap = [60, 80, 95, 75, 60, 80]
    for i in range(6):
        ex = [("speed", 26 + (i % 3) * 3, 6), ("speed", 36 - (i % 2) * 4, 4)]
        if lift_l[i] == 0 and i in (0, 3):
            ex.append(("dust", 15, GROUND))
        out.append(pose(
            dx=1, dy=bob[i], head_dx=2.4, look=3.2, bw=1.0, bh=0.98,
            eyes="open", fl_l=flap[i], fl_r=flap[(i + 3) % 6],
            foot_l=(2.0 * (lift_l[i] > 0), lift_l[i]), foot_r=(2.0 * (lift_r[i] > 0), lift_r[i]),
            extras=tuple(ex),
        ))
    return out


def anim_sit():
    # frames 0-3: sitting down (play once), frames 4-7: seated loop
    out = [
        pose(bh=0.97, bw=1.02, eyes="open", fl_l=20, fl_r=20),
        pose(dy=0, bh=0.92, bw=1.05, eyes="open", fl_l=26, fl_r=26),
        pose(dy=0, bh=0.86, bw=1.09, eyes="happy", feet="sit", fl_l=22, fl_r=22),
        pose(dy=0, bh=0.88, bw=1.08, eyes="happy", feet="sit", fl_l=10, fl_r=10),
    ]
    for b in (0.88, 0.875, 0.87, 0.875):
        out.append(pose(bh=b, bw=1.08 + (0.88 - b), eyes="happy", feet="sit", fl_l=8, fl_r=8))
    out[6]["eyes"] = "blink"
    return out


def anim_sleep():
    out = []
    zs = [
        (("z", 41, 14, False),),
        (("z", 42, 12, False),),
        (("z", 43, 10, False), ("z", 38, 16, False)),
        (("z", 44, 7, True), ("z", 39, 14, False)),
        (("z", 45, 4, True), ("z", 40, 12, False)),
        (("z", 41, 10, True),),
    ]
    breath = [0.84, 0.845, 0.85, 0.845, 0.84, 0.835]
    for i in range(6):
        out.append(pose(
            bh=breath[i], bw=1.12, head_dy=2.4, head_dx=0.6, eyes="sleep", feet="sit",
            fl_l=4, fl_r=4, extras=zs[i],
        ))
    return out


def anim_jump():
    return [
        pose(bh=0.86, bw=1.1, eyes="squint", fl_l=34, fl_r=34),
        pose(dy=-5, bh=1.1, bw=0.93, eyes="open", fl_l=120, fl_r=120,
             foot_l=(0, 0.8), foot_r=(0, 0.8), shadow=0.75, extras=(("dust", 16, GROUND), ("dust", 38, GROUND))),
        pose(dy=-11, bh=1.05, bw=0.96, eyes="wide", fl_l=150, fl_r=150, foot_l=(0, 1), foot_r=(0, 1), shadow=0.55),
        pose(dy=-13, bh=1.0, eyes="happy", beak="open", fl_l=160, fl_r=160, foot_l=(0, 1.2), foot_r=(0, 1.2),
             shadow=0.5, extras=(("spark", 8, 14, 2), ("spark", 48, 12, 2))),
        pose(dy=-10, bh=1.02, eyes="happy", fl_l=120, fl_r=120, foot_l=(0, 0.6), foot_r=(0, 0.6), shadow=0.6),
        pose(dy=-4, bh=1.06, bw=0.96, eyes="open", fl_l=80, fl_r=80, shadow=0.8),
        pose(bh=0.84, bw=1.12, eyes="squint", fl_l=50, fl_r=50, extras=(("dust", 13, GROUND), ("dust", 41, GROUND))),
        pose(bh=0.96, bw=1.02, eyes="happy", fl_l=20, fl_r=20),
    ]


def anim_play():
    # bats a little snowball between its flippers
    ball = [(10, 17), (14, 8), (28, 4), (42, 8), (46, 17), (42, 8), (28, 4), (14, 8)]
    look = [-2, -1, 0, 1, 2, 1, 0, -1]
    out = []
    for i in range(8):
        bxp, byp = ball[i]
        hit_l, hit_r = i == 0, i == 4
        out.append(pose(
            look=look[i], head_dx=look[i] * 0.4, eyes="happy" if not (hit_l or hit_r) else "squint",
            beak="open" if (hit_l or hit_r) else "closed",
            bh=0.97 if (hit_l or hit_r) else 1.0,
            fl_l=150 if hit_l else (110 if i in (1, 7) else 60),
            fl_r=150 if hit_r else (110 if i in (3, 5) else 60),
            extras=(("ball", bxp, byp),) + ((("spark", bxp - 5, byp - 3, 1),) if hit_l else ())
            + ((("spark", bxp + 5, byp - 3, 1),) if hit_r else ()),
        ))
    return out


def anim_stretch():
    return [
        pose(eyes="happy", fl_l=14, fl_r=14),
        pose(bh=0.95, bw=1.04, eyes="blink", fl_l=50, fl_r=50),
        pose(bh=1.04, bw=0.98, eyes="blink", fl_l=115, fl_r=115),
        pose(bh=1.12, bw=0.93, eyes="blink", beak="open", fl_l=165, fl_r=165, foot_l=(0, 0.6), foot_r=(0, 0.6)),
        pose(bh=1.13, bw=0.92, eyes="blink", beak="open", fl_l=172, fl_r=172, foot_l=(0, 0.8), foot_r=(0, 0.8)),
        pose(bh=1.05, bw=0.97, eyes="blink", fl_l=120, fl_r=120),
        pose(bh=0.93, bw=1.06, eyes="happy", fl_l=40, fl_r=40),
        pose(eyes="happy", fl_l=14, fl_r=14, extras=(("spark", 10, 16, 1), ("spark", 46, 18, 1))),
    ]


ANIMS = [
    # name, builder, fps, loop, loop_start
    ("idle", anim_idle, 6, True, 0),
    ("walk", anim_walk, 10, True, 0),
    ("run", anim_run, 14, True, 0),
    ("sit", anim_sit, 6, True, 4),
    ("sleep", anim_sleep, 3, True, 0),
    ("jump", anim_jump, 12, False, 0),
    ("play", anim_play, 9, True, 0),
    ("stretch", anim_stretch, 7, False, 0),
]


def main():
    os.makedirs(os.path.join(OUT, "gifs"), exist_ok=True)
    os.makedirs(os.path.join(OUT, "frames"), exist_ok=True)
    cols = max(len(b()) for _, b, *_ in ANIMS)
    sheet = Image.new("RGBA", (cols * CELL, len(ANIMS) * CELL), (0, 0, 0, 0))
    meta = {
        "image": "penguin_spritesheet.png",
        "frameWidth": CELL, "frameHeight": CELL,
        "facing": "right (mirror horizontally for left)",
        "groundY": GROUND + 2,
        "animations": {},
    }
    for row, (name, builder, fps, loop, loop_start) in enumerate(ANIMS):
        frames = [render(p) for p in builder()]
        for i, f in enumerate(frames):
            sheet.paste(f, (i * CELL, row * CELL))
            f.save(os.path.join(OUT, "frames", f"{name}_{i:02d}.png"))
        meta["animations"][name] = {
            "row": row, "frames": len(frames), "fps": fps, "loop": loop,
            "loopStart": loop_start,
            "rects": [[i * CELL, row * CELL, CELL, CELL] for i in range(len(frames))],
        }
        big = [Image.new("RGBA", (CELL * SCALE, CELL * SCALE), (236, 242, 252, 255)) for _ in frames]
        for b, f in zip(big, frames):
            up = f.resize((CELL * SCALE, CELL * SCALE), Image.NEAREST)
            b.alpha_composite(up)
        big[0].save(os.path.join(OUT, "gifs", f"{name}.gif"), save_all=True, append_images=big[1:],
                    duration=int(1000 / fps), loop=0, disposal=2)
    sheet.save(os.path.join(OUT, "penguin_spritesheet.png"))
    sheet.resize((sheet.width * SCALE, sheet.height * SCALE), Image.NEAREST).save(
        os.path.join(OUT, "penguin_spritesheet_4x.png"))
    with open(os.path.join(OUT, "penguin_spritesheet.json"), "w") as fh:
        json.dump(meta, fh, indent=2)
    embed_in_preview(os.path.join(OUT, "penguin_spritesheet.png"))
    print("sheet", sheet.size, "->", OUT)


def embed_in_preview(sheet_path):
    """Inline the sheet into preview.html so the demo works as a single file."""
    import base64
    import re
    html_path = os.path.join(os.path.dirname(OUT), "preview.html")
    if not os.path.exists(html_path):
        return
    with open(sheet_path, "rb") as fh:
        uri = "data:image/png;base64," + base64.b64encode(fh.read()).decode()
    with open(html_path) as fh:
        html = fh.read()
    html = re.sub(r'sheet\.src = "[^"]*";', f'sheet.src = "{uri}";', html)
    with open(html_path, "w") as fh:
        fh.write(html)


if __name__ == "__main__":
    main()
