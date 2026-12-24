"""Output timing of the Drex v2 plugin from its CSV log: how fast reports become outputs, and how evenly the
2 kHz timer ticks land. Usage: python -I timing.py <csv> [max_MB]. Reads the first max_MB only."""
import sys
sys.stdout.reconfigure(encoding="utf-8")

path = sys.argv[1]
limit = float(sys.argv[2]) * 2**20 if len(sys.argv) > 2 else float("inf")

rep_gap, rep_to_out, tick_gap = [], [], []
last_i = None          # time of the newest report
pending = None         # report not yet followed by an output
last_tick = None       # last timer-driven output
read = 0
with open(path, "r", encoding="ascii", errors="ignore") as f:
    f.readline()
    for line in f:
        read += len(line)
        if read > limit:
            break
        k = line[:1]
        if k not in "io":
            continue
        try:
            t = float(line.split(",", 2)[1])
        except (IndexError, ValueError):
            continue
        if k == "i":
            if last_i is not None and t - last_i < 5:
                rep_gap.append(t - last_i)
            if last_i is None or t - last_i >= 5:
                last_tick = None
            last_i = t; pending = t
        else:
            if pending is not None:
                d = t - pending
                pending = None
                if d < 0.2:            # the output fired by the report itself
                    rep_to_out.append(d)
                    continue
            if last_i is not None and t - last_i < 5:
                if last_tick is not None and t - last_tick < 3:
                    tick_gap.append(t - last_tick)
                last_tick = t


def q(v, p):
    v = sorted(v)
    return v[min(len(v) - 1, int(p * len(v)))]


print(f"lido: {read / 2**20:.0f} MB")
print(f"reports: {len(rep_gap)} intervalos; p50 {q(rep_gap, .5):.3f} ms, p99 {q(rep_gap, .99):.3f}, "
      f"> 1,5 ms {100 * sum(g > 1.5 for g in rep_gap) / len(rep_gap):.2f}%")
print(f"report -> saída: n {len(rep_to_out)}; p50 {1000 * q(rep_to_out, .5):.0f} µs, p90 {1000 * q(rep_to_out, .9):.0f}, "
      f"p99 {1000 * q(rep_to_out, .99):.0f}, p99,9 {1000 * q(rep_to_out, .999):.0f}")
print(f"ticks do timer (sem contar os envios feitos por report): n {len(tick_gap)}; p1 {q(tick_gap, .01):.3f}, p50 {q(tick_gap, .5):.3f}, "
      f"p99 {q(tick_gap, .99):.3f}, p99,9 {q(tick_gap, .999):.3f} ms")
hist = {}
for g in tick_gap:
    b = round(g * 10) / 10
    hist[b] = hist.get(b, 0) + 1
top = sorted(hist.items(), key=lambda kv: -kv[1])[:6]
print("intervalos mais comuns entre ticks: " + ", ".join(f"{b:.1f} ms {100 * c / len(tick_gap):.1f}%" for b, c in sorted(top)))
