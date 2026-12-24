"""Direction-dependent aim gain from local osu! stable replays.

For every jump between two hit objects (previous one a circle), compares where the player's clicks moved
(cursor at press of B minus cursor at press of A) with where the objects are (B minus A), in playfield units
(isotropic, so the same as screen px up to a constant). Fits a 2x2 gain matrix G with  dCursor = G dTarget.
G_yy / G_xx != 1 means the vertical and horizontal mappings feel different to the hand; the off-diagonal
antisymmetric part is a rotation bias. Read-only: it only reads Data/r replays and Songs .osu files.
"""
import hashlib, json, lzma, math, os, random, struct, sys, datetime as dt
from collections import defaultdict

OSU = os.path.join(os.environ["LOCALAPPDATA"], "osu!")
HERE = os.path.dirname(os.path.abspath(__file__))
CACHE = os.path.join(HERE, "md5cache.json")


def uleb(b, i):
    r = s = 0
    while True:
        x = b[i]; i += 1
        r |= (x & 0x7F) << s; s += 7
        if not x & 0x80:
            return r, i


def ostr(b, i):
    if b[i] == 0:
        return "", i + 1
    n, i = uleb(b, i + 1)
    return b[i:i + n].decode("utf-8", "ignore"), i + n


def read_replay(path):
    b = open(path, "rb").read()
    i = 0
    mode = b[i]; i += 1
    _ver = struct.unpack_from("<i", b, i)[0]; i += 4
    md5, i = ostr(b, i)
    _player, i = ostr(b, i)
    _rmd5, i = ostr(b, i)
    i += 2 * 6 + 4 + 2 + 1
    mods = struct.unpack_from("<i", b, i)[0]; i += 4
    _life, i = ostr(b, i)
    ticks = struct.unpack_from("<q", b, i)[0]; i += 8
    n = struct.unpack_from("<i", b, i)[0]; i += 4
    raw = lzma.decompress(b[i:i + n], format=lzma.FORMAT_ALONE).decode("ascii", "ignore")
    t = 0
    frames = []
    for f in raw.split(","):
        p = f.split("|")
        if len(p) < 4:
            continue
        w = int(p[0])
        if w == -12345:
            continue
        t += w
        x, y, z = float(p[1]), float(p[2]), int(float(p[3]))
        if y == -500:
            continue
        frames.append((t, x, y, z))
    when = dt.datetime(1, 1, 1) + dt.timedelta(microseconds=ticks // 10)
    return mode, md5, mods, when, frames


def md5_map():
    cache = {}
    if os.path.exists(CACHE):
        cache = json.load(open(CACHE))
        return cache
    songs = os.path.join(OSU, "Songs")
    for root, _dirs, files in os.walk(songs):
        for fn in files:
            if fn.lower().endswith(".osu"):
                p = os.path.join(root, fn)
                try:
                    cache[hashlib.md5(open(p, "rb").read()).hexdigest()] = p
                except OSError:
                    pass
    json.dump(cache, open(CACHE, "w"))
    return cache


def read_osu(path):
    sec = None; mode = 0; cs = 4.0; od = 5.0; objs = []
    for line in open(path, "rb").read().decode("utf-8", "ignore").splitlines():
        line = line.strip()
        if line.startswith("[") and line.endswith("]"):
            sec = line; continue
        if sec == "[General]" and line.startswith("Mode:"):
            mode = int(line.split(":")[1])
        elif sec == "[Difficulty]" and line.startswith("CircleSize:"):
            cs = float(line.split(":")[1])
        elif sec == "[Difficulty]" and line.startswith("OverallDifficulty:"):
            od = float(line.split(":")[1])
        elif sec == "[HitObjects]" and line:
            p = line.split(",")
            if len(p) < 4:
                continue
            ty = int(p[3])
            if ty & 8 or ty & 128:   # spinner / mania hold
                continue
            objs.append((int(float(p[2])), float(p[0]), float(p[1]), bool(ty & 1)))
    return mode, cs, od, objs


HR, EZ, RX, AUTO, AP, TOUCH = 16, 2, 128, 2048, 8192, 4


def jumps_for(rep, osu):
    mode, md5, mods, when, frames = rep
    bmode, cs, od, objs = osu
    if mode != 0 or bmode != 0 or mods & (RX | AUTO | AP | TOUCH) or len(frames) < 100:
        return None
    if mods & HR:
        cs = min(10, cs * 1.3); od = min(10, od * 1.4)
        objs = [(t, x, 384 - y, c) for t, x, y, c in objs]
    if mods & EZ:
        cs *= 0.5; od *= 0.5
    radius = 54.4 - 4.48 * cs
    w50 = 200 - 10 * od
    presses = []
    prev = 0
    for t, x, y, z in frames:
        new = z & ~prev & 3
        if new:
            presses.append((t, x, y))
        prev = z
    hits = []
    pi = 0
    for t, ox, oy, circ in objs:
        while pi < len(presses) and presses[pi][0] < t - w50:
            pi += 1
        if pi < len(presses) and presses[pi][0] <= t + w50:
            pt, px, py = presses[pi]
            if math.hypot(px - ox, py - oy) <= 1.5 * radius:
                hits.append((t, ox, oy, circ, px, py)); pi += 1; continue
        hits.append(None)
    out = []
    for a, b in zip(hits, hits[1:]):
        if a is None or b is None or not a[3]:
            continue
        gap = b[0] - a[0]
        dx, dy = b[1] - a[1], b[2] - a[2]
        if not (50 <= gap <= 600) or math.hypot(dx, dy) < 60:
            continue
        out.append((dx, dy, b[4] - a[4], b[5] - a[5], b[4] - b[1], b[5] - b[2], radius))
    return out


def fit(J):
    sxx = sxy = syy = 0.0; cxx = cxy = cyx = cyy = 0.0
    for dx, dy, cx, cy, *_ in J:
        sxx += dx * dx; sxy += dx * dy; syy += dy * dy
        cxx += cx * dx; cxy += cx * dy; cyx += cy * dx; cyy += cy * dy
    det = sxx * syy - sxy * sxy
    ixx, ixy, iyy = syy / det, -sxy / det, sxx / det
    gxx = cxx * ixx + cxy * ixy; gxy = cxx * ixy + cxy * iyy
    gyx = cyx * ixx + cyy * ixy; gyy = cyx * ixy + cyy * iyy
    return gxx, gxy, gyx, gyy


def summary(G):
    gxx, gxy, gyx, gyy = G
    rot = math.degrees(math.atan2(gyx - gxy, gxx + gyy))   # positive = clockwise on screen (y down)
    return gyy / gxx, rot


def main():
    since = dt.datetime.fromisoformat(sys.argv[1]) if len(sys.argv) > 1 else dt.datetime(2026, 11, 19)
    until = dt.datetime.fromisoformat(sys.argv[2]) if len(sys.argv) > 2 else dt.datetime(2100, 1, 1)
    m = md5_map()
    print(f"beatmaps indexados: {len(m)}")
    rdir = os.path.join(OSU, "Data", "r")
    per = []
    skipped = defaultdict(int)
    osu_cache = {}
    for fn in os.listdir(rdir):
        if not fn.endswith(".osr"):
            continue
        p = os.path.join(rdir, fn)
        mt = dt.datetime.fromtimestamp(os.path.getmtime(p))
        if not (since <= mt < until):
            continue
        try:
            rep = read_replay(p)
        except Exception:
            skipped["replay ilegível"] += 1; continue
        bp = m.get(rep[1])
        if not bp:
            skipped["mapa não encontrado"] += 1; continue
        if bp not in osu_cache:
            osu_cache[bp] = read_osu(bp)
        J = jumps_for(rep, osu_cache[bp])
        if not J:
            skipped["sem saltos / modo / mods"] += 1; continue
        per.append((mt, J))
    allJ = [j for _, js in per for j in js]
    print(f"replays usados: {len(per)} ({since:%d/%m} a {min(until, dt.datetime.now()):%d/%m}), saltos: {len(allJ)}; pulados: {dict(skipped)}")
    if len(allJ) < 200:
        return
    G = fit(allJ)
    ratio, rot = summary(G)
    random.seed(1)
    bs = []
    for _ in range(400):
        sample = [j for _ in range(len(per)) for j in per[random.randrange(len(per))][1]]
        bs.append(summary(fit(sample)))
    br = sorted(b[0] for b in bs); bo = sorted(b[1] for b in bs)
    lo, hi = int(0.025 * len(bs)), int(0.975 * len(bs)) - 1
    print(f"G = [[{G[0]:.3f} {G[1]:+.3f}] [{G[2]:+.3f} {G[3]:.3f}]]  (1 = clique cai exatamente no alvo)")
    print(f"ganho horizontal {G[0]:.3f}, vertical {G[3]:.3f}; vertical/horizontal = {ratio:.3f} (IC95 {br[lo]:.3f}-{br[hi]:.3f})")
    print(f"rotação do clique vs alvo: {rot:+.2f} graus (IC95 {bo[lo]:+.2f} a {bo[hi]:+.2f}); + = horário na tela")
    # per direction: gain along the jump and angular error
    bins = defaultdict(list)
    for dx, dy, cx, cy, *_ in allJ:
        ang = math.degrees(math.atan2(dy, dx)) % 180   # axis, both senses together
        d2 = dx * dx + dy * dy
        g = (cx * dx + cy * dy) / d2
        a = math.degrees(math.atan2(dx * cy - dy * cx, dx * cx + dy * cy))
        bins[int(((ang + 11.25) % 180) // 22.5)].append((g, a))
    names = ["horizontal", "22 graus", "45 (diag \\)", "67 graus", "vertical", "112 graus", "135 (diag /)", "157 graus"]
    print("direção do salto   n      ganho ao longo   erro angular")
    for k in range(8):
        v = bins.get(k, [])
        if not v:
            continue
        gs = sorted(x[0] for x in v); as_ = sorted(x[1] for x in v)
        print(f"{names[k]:<16} {len(v):6d}   {gs[len(gs)//2]:.3f} (méd {sum(gs)/len(gs):.3f})   {as_[len(as_)//2]:+.2f}°")
    # by month, to see if it is stable
    bym = defaultdict(list)
    for mt, js in per:
        bym[mt.strftime("%Y-%m-%d")[:8] + ("1ª" if mt.day <= 15 else "2ª")].extend(js)
    print("estabilidade por quinzena:")
    for k in sorted(bym):
        if len(bym[k]) > 300:
            r, o = summary(fit(bym[k]))
            print(f"  {k}: {len(bym[k]):6d} saltos, vert/horiz {r:.3f}, rotação {o:+.2f}°")


if __name__ == "__main__":
    main()
