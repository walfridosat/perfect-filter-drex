using System.Globalization;
using PerfectFilterAdaptive.Core;

namespace StabLab;

public static class Stabilizers
{
    static readonly CultureInfo C = CultureInfo.InvariantCulture;

    static Dictionary<string, string> Sub(Dictionary<string, string> d, string prefix) =>
        d.Where(p => p.Key.StartsWith(prefix)).ToDictionary(p => p.Key[prefix.Length..], p => p.Value);

    public static IStab Make(Dictionary<string, string> d, string name)
    {
        double G(string k, double def) => d.TryGetValue(k, out var v) ? double.Parse(v, C) : def;
        string type = d.TryGetValue("type", out var ty) ? ty : "drex";
        if (type == "clamp")
        {
            var fd = Sub(d, "f."); var sd = Sub(d, "s.");
            IStab fast = new Drex(Program.Options(fd), name + "/fast");
            IStab slow = new Drex(Program.Options(sd), name + "/slow");
            return new SoftClamp(fast, slow, G("J", 5), d.TryGetValue("clamp", out var cm) ? cm : "tanh", name);
        }
        IStab inner = type == "raw" ? new RawHold() : new Drex(Program.Options(d), name);
        string post = d.TryGetValue("post", out var p) ? p : "none";
        return post switch
        {
            "robot" => new Robotic(inner, name)
            {
                S0 = G("s0", 0.5), S1 = G("s1", 1.5), TauHold = G("th", 30), JHold = G("jh", 8), TauLat = G("tl", 30), JLat = G("jl", 8),
                TauVel = G("tv", 4), TauLon = G("tlon", 0), Clamp = G("J", 12),
            },
            "euro" => new OneEuro(inner, G("fmin", 5), G("beta", 20), G("dcut", 30), name),
            "hold" => new HoldStab(inner, G("fmin", 3), G("jlag", 3), G("J", 6), G("tv", 1), G("dv", 2), name),
            "hyst" => new Hyst(inner, name, d.Keys.Any(k => k.StartsWith("v.")) ? new Drex(Program.Options(Sub(d, "v.")), name + "/speed") : null)
            {
                R0 = G("r0", 4), Slo = G("slo", 0.3), Shi = G("shi", 1.5), RLat = G("rlat", 0), TauGrow = G("tg", 10),
                TauV = G("tv", 2), Dv = G("dv", 4), SDir = G("sdir", 0.8), Leak = G("leak", 0),
            },
            "radial" => new RadialApprox(inner, G("ri", 10), G("ro", 30), G("leak", 0.0), name),
            "zone" => new ZoneStab(inner, name) { Zone = { HoldRadius = G("r0", 4.7), SideRadius = G("rlat", 3.0), FadeSpeed = G("fade", 0.68), CountsPerMm = G("cpm", 100) } },
            _ => inner,
        };
    }
}

// The plugin's Core.HoldZone, called exactly as AdaptivePerfectFilterV2 calls it.
public sealed class ZoneStab : IStab
{
    readonly IStab inner;
    public HoldZone Zone { get; } = new();
    public string Name { get; }
    public ZoneStab(IStab inner, string name) { this.inner = inner; Name = name; }
    public void Reset() { inner.Reset(); Zone.Reset(); }
    public void Push(double x, double y, double t) { inner.Push(x, y, t); Zone.PushRaw(x, y); }
    public bool Eval(double now, out double x, out double y)
    {
        if (!inner.Eval(now, out x, out y)) { Zone.Reset(); return false; }
        if (Zone.Enabled && inner.Eval(now - HoldZone.SpeedSpanMs, out double qx, out double qy)) Zone.Apply(now, ref x, ref y, qx, qy);
        return true;
    }
}

// One-euro style post stage on the output stream: cutoff rises with the speed of the input.
public sealed class OneEuro : IStab
{
    readonly IStab inner; readonly double fmin, beta, dcut;
    double yx, yy, vx, vy, px, py, lastT; bool init;
    public string Name { get; }
    public OneEuro(IStab inner, double fmin, double beta, double dcut, string name) { this.inner = inner; this.fmin = fmin; this.beta = beta; this.dcut = dcut; Name = name; }
    public void Reset() { inner.Reset(); init = false; }
    public void Push(double x, double y, double t) => inner.Push(x, y, t);
    static double Alpha(double fc, double dtMs) => 1 - Math.Exp(-2 * Math.PI * fc * dtMs / 1000.0);
    public bool Eval(double now, out double x, out double y)
    {
        if (!inner.Eval(now, out double ix, out double iy)) { x = y = 0; return false; }
        if (!init) { yx = px = ix; yy = py = iy; vx = vy = 0; lastT = now; init = true; x = ix; y = iy; return true; }
        double dt = now - lastT;
        if (dt > 0)
        {
            double ad = Alpha(dcut, dt);
            vx += ad * ((ix - px) / dt - vx); vy += ad * ((iy - py) / dt - vy);
            double sp = Math.Sqrt(vx * vx + vy * vy);
            double a = Alpha(fmin + beta * sp, dt);
            yx += a * (ix - yx); yy += a * (iy - yy);
            px = ix; py = iy; lastT = now;
        }
        x = yx; y = yy; return true;
    }
}

// Two estimators of the same reports: a responsive one and a smooth one. The output is the smooth estimate, but never
// further than J counts from the responsive one (soft clamp): wiggles smaller than J are smoothed away, anything bigger
// moves the cursor at once, so the cursor is never more than J behind (or ahead of) the responsive estimate.
public sealed class SoftClamp : IStab
{
    readonly IStab fast, slow; readonly double J; readonly bool hard;
    public string Name { get; }
    public SoftClamp(IStab fast, IStab slow, double j, string mode, string name) { this.fast = fast; this.slow = slow; J = j; hard = mode == "hard"; Name = name; }
    public void Reset() { fast.Reset(); slow.Reset(); }
    public void Push(double x, double y, double t) { fast.Push(x, y, t); slow.Push(x, y, t); }
    public bool Eval(double now, out double x, out double y)
    {
        if (!fast.Eval(now, out double fx, out double fy)) { x = y = 0; return false; }
        if (J <= 0 || !slow.Eval(now, out double sx, out double sy)) { x = fx; y = fy; return true; }
        double dx = sx - fx, dy = sy - fy, d = Math.Sqrt(dx * dx + dy * dy);
        if (d < 1e-9) { x = fx; y = fy; return true; }
        double r = hard ? Math.Min(d, J) : J * Math.Tanh(d / J);
        x = fx + dx / d * r; y = fy + dy / d * r;
        return true;
    }
}

// "Robotic" stabilizer on top of a responsive estimate p:
//  - slow pen (speed < S0): isotropic smoothing (time constant TauHold), never more than JHold away from p;
//  - moving pen (speed > S1): the error along the direction of motion is removed at once (no lag along the path), the
//    sideways error is smoothed (TauLat) and kept within JLat: sideways wiggles are flattened, arrival time is not;
//  - in between, both updates are blended. A final soft clamp keeps the cursor within Clamp of p at all times.
public sealed class Robotic : IStab
{
    readonly IStab inner;
    public double S0, S1, TauHold, JHold, TauLat, JLat, TauVel, TauLon, Clamp;
    double cx, cy, px, py, vx, vy, lastT; bool init;
    public string Name { get; }
    public double WSum, WN;
    public Robotic(IStab inner, string name) { this.inner = inner; Name = name; }
    public void Reset() { inner.Reset(); init = false; }
    public void Push(double x, double y, double t) => inner.Push(x, y, t);
    static double A(double dt, double tau) => tau <= 0 ? 1 : 1 - Math.Exp(-dt / tau);
    static void Limit(ref double ex, ref double ey, double j)
    {
        if (j <= 0) return;
        double d = Math.Sqrt(ex * ex + ey * ey);
        if (d < 1e-9) return;
        double r = j * Math.Tanh(d / j);
        ex *= r / d; ey *= r / d;
    }
    public bool Eval(double now, out double x, out double y)
    {
        if (!inner.Eval(now, out double ix, out double iy)) { x = y = 0; return false; }
        if (!init) { cx = px = ix; cy = py = iy; vx = vy = 0; lastT = now; init = true; x = ix; y = iy; return true; }
        double dt = now - lastT;
        if (dt <= 0) { x = cx; y = cy; return true; }
        double bv = A(dt, TauVel);
        vx += bv * ((ix - px) / dt - vx); vy += bv * ((iy - py) / dt - vy);
        px = ix; py = iy; lastT = now;
        double sp = Math.Sqrt(vx * vx + vy * vy);
        double t = S1 > S0 ? Math.Clamp((sp - S0) / (S1 - S0), 0, 1) : (sp >= S1 ? 1 : 0);
        double w = t * t * (3 - 2 * t);
        WSum += w; WN++;

        double ex = ix - cx, ey = iy - cy;   // error of the cursor
        // isotropic (hold) update
        double ah = A(dt, TauHold);
        double hx = ex * (1 - ah), hy = ey * (1 - ah);   // remaining error after the hold update
        Limit(ref hx, ref hy, JHold);
        // anisotropic (moving) update
        double mx, my;
        if (sp > 1e-6)
        {
            double ux = vx / sp, uy = vy / sp;
            double el = ex * ux + ey * uy;               // along the motion
            double lx = ex - el * ux, ly = ey - el * uy; // sideways
            double al = A(dt, TauLat);
            lx *= 1 - al; ly *= 1 - al;
            Limit(ref lx, ref ly, JLat);
            double keepLon = TauLon > 0 ? el * (1 - A(dt, TauLon)) : 0;
            mx = lx + keepLon * ux; my = ly + keepLon * uy;
        }
        else { mx = hx; my = hy; }
        double rx = w * mx + (1 - w) * hx, ry = w * my + (1 - w) * hy;   // remaining error
        Limit(ref rx, ref ry, Clamp);
        cx = ix - rx; cy = iy - ry;
        x = cx; y = cy; return true;
    }
}

// Speed-adaptive smoothing with a bounded lag distance (one-euro idea, done on the responsive estimate):
// cutoff = fmin + beta * speed, beta chosen so that speed * time-constant never exceeds jlag counts. The speed comes from
// the responsive estimate itself (two evaluations dv ms apart), so it reacts within a couple of ms at a jump start.
public sealed class HoldStab : IStab
{
    readonly IStab inner; readonly double fmin, beta, J, tv, dv;
    double cx, cy, vx, vy, lastT; bool init;
    public string Name { get; }
    public HoldStab(IStab inner, double fmin, double jlag, double j, double tv, double dv, string name)
    { this.inner = inner; this.fmin = fmin; beta = jlag > 0 ? 1000.0 / (2 * Math.PI * jlag) : 1e9; J = j; this.tv = tv; this.dv = dv; Name = name; }
    public void Reset() { inner.Reset(); init = false; }
    public void Push(double x, double y, double t) => inner.Push(x, y, t);
    public bool Eval(double now, out double x, out double y)
    {
        if (!inner.Eval(now, out double ix, out double iy)) { x = y = 0; return false; }
        if (!init) { cx = ix; cy = iy; vx = vy = 0; lastT = now; init = true; x = ix; y = iy; return true; }
        double dt = now - lastT;
        if (dt <= 0) { x = cx; y = cy; return true; }
        lastT = now;
        if (inner.Eval(now - dv, out double qx, out double qy))
        {
            double a = tv <= 0 ? 1 : 1 - Math.Exp(-dt / tv);
            vx += a * ((ix - qx) / dv - vx); vy += a * ((iy - qy) / dv - vy);
        }
        double sp = Math.Sqrt(vx * vx + vy * vy);
        double fc = fmin + beta * sp;
        double al = 1 - Math.Exp(-2 * Math.PI * fc * dt / 1000.0);
        cx += al * (ix - cx); cy += al * (iy - cy);
        if (J > 0)
        {
            double ex = cx - ix, ey = cy - iy, d = Math.Sqrt(ex * ex + ey * ey);
            if (d > 1e-9) { double r = J * Math.Tanh(d / J); cx = ix + ex / d * r; cy = iy + ey / d * r; }
        }
        x = cx; y = cy; return true;
    }
}

// Speed-adaptive dead zone ("hysteresis"). The cursor does not move while the pen stays within R of it; when the pen goes
// further, the cursor is dragged so the pen is exactly R away. R is R0 while the pen is (nearly) still and shrinks to 0
// as the pen speeds up, so fast moves carry no offset. R shrinks at once and grows back with TauGrow, so the cursor follows
// the pen all the way into a stop and only then freezes. Optionally, while moving, a sideways-only zone of RLat removes
// sideways micro reversals without any lag along the path. Leak (1/ms) slowly re-centres the cursor while frozen.
public sealed class Hyst : IStab
{
    readonly IStab inner, speedSrc;
    public double R0, Slo, Shi, RLat, TauGrow, TauV, Dv, SDir, Leak;
    double cx, cy, vx, vy, r, lastT; bool init;
    public string Name { get; }
    public Hyst(IStab inner, string name, IStab speedSource = null) { this.inner = inner; speedSrc = speedSource; Name = name; }
    public void Reset() { inner.Reset(); speedSrc?.Reset(); init = false; }
    public void Push(double x, double y, double t) { inner.Push(x, y, t); speedSrc?.Push(x, y, t); }
    static double Smooth(double t) { t = Math.Clamp(t, 0, 1); return t * t * (3 - 2 * t); }
    public bool Eval(double now, out double x, out double y)
    {
        if (!inner.Eval(now, out double px, out double py)) { x = y = 0; return false; }
        if (!init) { cx = px; cy = py; vx = vy = 0; r = 0; lastT = now; init = true; x = px; y = py; return true; }
        double dt = now - lastT;
        if (dt <= 0) { x = cx; y = cy; return true; }
        lastT = now;
        var src = speedSrc ?? inner;
        if (src.Eval(now, out double sx0, out double sy0) && src.Eval(now - Dv, out double qx, out double qy))
        {
            double a = TauV <= 0 ? 1 : 1 - Math.Exp(-dt / TauV);
            vx += a * ((sx0 - qx) / Dv - vx); vy += a * ((sy0 - qy) / Dv - vy);
        }
        double s = Math.Sqrt(vx * vx + vy * vy);
        double target = R0 * (1 - Smooth((s - Slo) / Math.Max(1e-6, Shi - Slo)));
        if (target < r) r = target;
        else r += (TauGrow <= 0 ? 1 : 1 - Math.Exp(-dt / TauGrow)) * (target - r);

        double ex = px - cx, ey = py - cy;   // pen relative to cursor
        if (RLat > 0 && s > SDir)
        {
            double ux = vx / s, uy = vy / s;
            double lon = ex * ux + ey * uy, lat = -ex * uy + ey * ux;
            double rl = Math.Max(r, RLat * Smooth((s - SDir) / Math.Max(1e-6, SDir)));
            lon = Math.Clamp(lon, -r, r); lat = Math.Clamp(lat, -rl, rl);
            cx = px - (lon * ux - lat * uy); cy = py - (lon * uy + lat * ux);
        }
        else
        {
            double d = Math.Sqrt(ex * ex + ey * ey);
            if (d > r) { double k = r / d; cx = px - ex * k; cy = py - ey * k; }
            else if (Leak > 0) { double k = 1 - Math.Exp(-Leak * dt); cx += ex * k; cy += ey * k; }
        }
        x = cx; y = cy; return true;
    }
}

// Radial-follow style post stage (approximation): no movement inside ri, the cursor is pulled so it never trails by more than
// ro, with a smooth transition, plus an optional leak (fraction of the remaining distance removed per ms).
public sealed class RadialApprox : IStab
{
    readonly IStab inner; readonly double ri, ro, leak;
    double cx, cy, lastT; bool init;
    public string Name { get; }
    public RadialApprox(IStab inner, double ri, double ro, double leak, string name) { this.inner = inner; this.ri = ri; this.ro = Math.Max(ro, ri + 1e-6); this.leak = leak; Name = name; }
    public void Reset() { inner.Reset(); init = false; }
    public void Push(double x, double y, double t) => inner.Push(x, y, t);
    public bool Eval(double now, out double x, out double y)
    {
        if (!inner.Eval(now, out double ix, out double iy)) { x = y = 0; return false; }
        if (!init) { cx = ix; cy = iy; lastT = now; init = true; x = ix; y = iy; return true; }
        double dt = Math.Max(0, now - lastT); lastT = now;
        double dx = ix - cx, dy = iy - cy, dist = Math.Sqrt(dx * dx + dy * dy);
        if (dist > 1e-9)
        {
            double keep;   // remaining distance after this update
            if (dist <= ri) keep = dist;
            else { double u = (dist - ri) / (ro - ri); keep = ri + (ro - ri) * Math.Tanh(u); }
            if (leak > 0) keep *= Math.Exp(-leak * dt);
            double move = dist - keep;
            cx += dx / dist * move; cy += dy / dist * move;
        }
        x = cx; y = cy; return true;
    }
}

