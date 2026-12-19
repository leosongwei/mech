"""Render the wheel-leg mech with each weapon the client can hang on its right
arm, at the sizes `scene/arms.js` and `Core/Defs.cs` draw them.

    python3 docs/draft/leg-wheel/make_variants.py [name ...]

Reads `mech.tmpl.sculta` (the two `%RIGHT_ARM%` / `%GUN_GROUP%` holes) and
writes `variants/<name>.sculta`, then evaluates each one through the client's
own sculta and leaves its GLB and iso render beside it.  Names: rocket, top,
saclos, loiter, g105.
"""
import os
import subprocess
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.abspath(os.path.join(HERE, '..', '..', '..'))
SCULTA = os.path.join(REPO, 'frontend', 'node_modules', '.bin', 'sculta')
BASE = open(os.path.join(HERE, 'mech.tmpl.sculta')).read()
TRZ = 3.36          # trunnion height, m
OY = -0.88          # right arm station line, m
OX = 0.05           # trunnion x, m


def rack(name, cols, rows, bore, pitch, length, centre, box, square=False, colour='fc'):
    """A launcher of tubes: box around a lattice of cells, as arms.js `rack()`."""
    bx = OX + centre
    bw, bh, bl = box
    geom = (f"# {name}: {cols} x {rows} tubes, bore {bore}, pitch {pitch}, "
            f"box {bl} x {bw} x {bh}\n"
            f"arm_box = {colour}(box({bl}, {bw}, {bh}) | bevel(vertical, 0.05)"
            f" | move({bx}, {OY}, {TRZ}))\n")
    if square:
        cell = (f"_cell = gn(cyl({bore / 1.4142}, {length}, segs=4, axis=x)"
                f" | rot(45, 0, 0))\n")
    else:
        cell = f"_cell = gn(cyl({bore / 2}, {length}, segs=6, axis=x))\n"
    at = (f"inst(_cell, at=[({bx}, {OY} + (i % {cols} - {(cols - 1) / 2}) * {pitch}, "
          f"{TRZ} + (i // {cols} - {(rows - 1) / 2}) * {pitch}) for i in range({cols * rows})],\n"
          f"     name=\"cell\", group=\"body/turret/gun\")\n")
    parts = ["trunnion", "bracket_l", "bracket_r", "station", "barrel", "brake", "arm_box"]
    return geom + cell + at, parts


def heavy105():
    # 105 mm gun house: the tight self-contained envelope (see g105.sculta),
    # 2.40 long x 0.75 across x 0.95 tall, hung 0.68 m below the bore axis for
    # the twelve-round magazine and 0.27 m above it.
    geom = (
        "# 105 mm: box 2.40 x 0.75 x 0.95 (0.68 below the bore axis, 0.27 above)\n"
        f"arm_box = am(box(2.40, 0.75, 0.95) | bevel(vertical, 0.06)"
        f" | move({OX + 0.25}, {OY}, {TRZ} - 0.205))\n"
        f"arm_a = gn(cyl(0.13, 5.00, segs=10, axis=x) | move({OX + 0.25 + 1.20 + 2.50}, {OY}, {TRZ}))\n"
        f"arm_b = dk(cyl(0.1625, 3.10, segs=10, axis=x) | move({OX + 0.25 + 1.20 + 1.90}, {OY}, {TRZ}))\n"
        f"arm_c = dk(cyl(0.169, 0.22, segs=10, axis=x) | move({OX + 6.34}, {OY}, {TRZ}))\n"
    )
    parts = ["trunnion", "bracket_l", "bracket_r", "station", "barrel", "brake",
             "arm_box", "arm_a", "arm_b", "arm_c"]
    return geom, parts


VARIANTS = {
    # bore = 1.15 x the round's drawn body, pitch = 1.15 x bore, tube = body + 0.05
    'rocket': rack('UNGUIDED ROCKET POD', 5, 8, 0.092, 0.106, 1.85, 0.60,
                   (0.58, 0.89, 1.60)),
    'top': rack('TOP-ATTACK IR ATGM', 2, 4, 0.207, 0.238, 1.55, 0.0,
                (0.50, 0.97, 1.05)),
    'saclos': rack('SACLOS ATGM', 4, 4, 0.207, 0.238, 1.55, 0.0,
                   (0.97, 0.97, 1.05)),
    'loiter': rack('LOITERING MUNITION', 4, 4, 0.207, 0.238, 1.55, 0.0,
                   (0.97, 0.97, 1.05), square=True),
    'g105': heavy105(),
}

if __name__ == '__main__':
    out = os.path.join(HERE, 'variants')
    os.makedirs(out, exist_ok=True)
    for name in (sys.argv[1:] or list(VARIANTS)):
        geom, parts = VARIANTS[name]
        gun_group = ('group("body/turret/gun", ' + repr(parts).replace("'", '"')
                     + f', pivot=({OX}, 0, {TRZ}))')
        src = BASE.replace('# %RIGHT_ARM%', geom.rstrip())
        src = src.replace('# %GUN_GROUP%', gun_group)
        path = os.path.join(out, f'{name}.sculta')
        open(path, 'w').write(src)
        tmp = os.path.join('/tmp', 'leg-wheel')
        os.makedirs(tmp, exist_ok=True)
        r = subprocess.run([SCULTA, 'eval', '--strict', '--scene',
                            '--out', os.path.join(tmp, f'{name}.glb'),
                            '--render', os.path.join(tmp, f'{name}.png'),
                            '--view', 'iso', '--size', '700', path],
                           capture_output=True, text=True)
        print(name, r.stdout.strip().splitlines()[0] if r.stdout else r.stderr[-300:])
