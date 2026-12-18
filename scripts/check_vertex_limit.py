"""Check the 65535-vertex limit of maps in the ASE -> SMD encoder, and the merging of identical vertices.

    python check_vertex_limit.py <smd2ase.exe> <work folder> [--old <earlier smd2ase.exe>] <.ase file or folder> ...

Every .ase is built as a map:
  - with the earlier smd2ase.exe: the same bytes, unless it has too many vertices (then: refused or merged)
  - --weld always against --weld never: every face the same where the game looks - corner positions and
    colours, material, normal, texture coordinates, area lists - and no vertex shared by faces whose
    materials move differently (wind_x1:, water: ...) unless it was already
The first small map is also split to three vertices a face until it is over the limit (merging must give the
same faces as the unsplit one), and gets a dense grid that cannot be merged (must be refused, with the
object named, the old .smd left alone and an exit code other than 0).
"""
import concurrent.futures
import os
import re
import struct
import subprocess
import sys

import numpy as np

H = 0x22C
LIMIT = 65535
VT = np.dtype([('run', '<i4', 2), ('pos', '<i4', 3), ('col', '<i2', 4)])
FT = np.dtype([('run', '<i4', 2), ('v', '<u2', 3), ('m', '<u2'), ('tl', '<u4'), ('n', '<i2', 4)])


def load(path):
    b = open(path, 'rb').read()
    assert b.startswith(b'SMD Stage'), path
    nv, nf, ntl, nl = struct.unpack_from('<4i', b, H + 0x40034)
    o = H + 0x40074
    cnt = struct.unpack_from('<I', b, o + 8)[0]
    o += 88
    wind = []
    for _ in range(cnt):
        wind.append(struct.unpack_from('<i', b, o + 172)[0])
        used = struct.unpack_from('<I', b, o)[0]
        o += 320
        if used:
            o += 4 + struct.unpack_from('<i', b, o)[0]
    v = np.frombuffer(b, VT, nv, o)
    f = np.frombuffer(b, FT, nf, o + 28 * nv)
    return dict(head=b[:H + 0x40034], mid=b[H + 0x40038:o], v=v, f=f, rest=b[o + 28 * (nv + nf):],
                wind=np.array(wind + [0], '<i4'))


def same_faces(a, b, only_faces=False):
    """What differs between two maps, as the game sees them."""
    bad = []
    if len(a['f']) != len(b['f']):
        return ['face count']
    for k in ('m', 'tl', 'n'):
        if not np.array_equal(a['f'][k], b['f'][k]):
            bad.append('face ' + k)
    for k in ('pos', 'col'):
        if not np.array_equal(a['v'][k][a['f']['v']], b['v'][k][b['f']['v']]):
            bad.append('corner ' + k)
    if not only_faces:
        bad += [k for k in ('head', 'mid', 'rest') if a[k] != b[k]]
    return bad


def mixed(d):
    """Vertices shared by faces whose materials move differently."""
    w = np.repeat(d['wind'][np.minimum(d['f']['m'], len(d['wind']) - 1)], 3)
    v = d['f']['v'].reshape(-1)
    lo = np.full(len(d['v']), 1 << 30)
    hi = np.full(len(d['v']), -1)
    np.minimum.at(lo, v, w)
    np.maximum.at(hi, v, w)
    return int(((hi >= 0) & (lo != hi)).sum())


def run(exe, ase, out, *opt):
    if os.path.exists(out):
        os.remove(out)
    r = subprocess.run([exe, '--ase2smd', ase, out, 'field\\test'] + list(opt), capture_output=True)
    return r.returncode, (r.stdout + r.stderr).decode('utf-8', 'replace')


def one(job):
    i, ase, exe, old, work = job
    t = [os.path.join(work, '%05d_%s.smd' % (i, k)) for k in ('old', 'new', 'always', 'never')]
    try:
        rc, log = run(exe, ase, t[1])
        over = os.path.exists(t[1]) is False and rc == 2 and 'ERROR' in log
        if not over and rc != 0:
            return ase, 'FAIL', log.strip()[-200:], 0, 0
        bad = []
        welded = 'identical vertices merged' in log
        if old:
            rco, logo = run(old, ase, t[0])
            if rco != 0:
                bad.append('the earlier one failed')
            elif not over and not welded and open(t[0], 'rb').read() != open(t[1], 'rb').read():
                bad.append('bytes differ from the earlier one')
        if over:
            return ase, 'OVER' if not bad else 'DIFF', '; '.join(bad) or log.strip()[:400], 0, 0
        rca, _ = run(exe, ase, t[2], '--weld', 'always')
        rcn, ln = run(exe, ase, t[3], '--weld', 'never')
        if rca:
            bad.append('--weld always failed')
        before = after = 0
        if not rca and not rcn:
            a, n = load(t[2]), load(t[3])
            bad += same_faces(a, n)
            if mixed(a) > mixed(n):
                bad.append('still and moving vertices merged')
            before, after = len(n['v']), len(a['v'])
        elif rcn and not welded:
            bad.append('--weld never failed: ' + ln.strip()[:100])
        return ase, 'DIFF' if bad else 'WELD' if welded else 'ok', '; '.join(bad), before, after
    finally:
        for p in t:
            if os.path.exists(p):
                os.remove(p)


def split(text, copies=1):
    """Every face its own three vertices, in every mesh."""
    def mesh(m):
        t = m.group(0)
        v = dict(re.findall(r'\*MESH_VERTEX\s+(\d+)\s+([^\r\n]*)', t))
        faces = re.findall(r'\*MESH_FACE\s+\d+:\s+A:\s+(\d+)\s+B:\s+(\d+)\s+C:\s+(\d+)', t)
        nl = []
        for f in faces:
            for c in f:
                nl.append('\t\t\t*MESH_VERTEX %d\t%s\n' % (len(nl), v[c]))
        t = re.sub(r'(\*MESH_NUMVERTEX\s+)\d+', lambda k: k.group(1) + str(len(nl)), t)
        t = re.sub(r'(\*MESH_VERTEX_LIST \{\s*?\n)(?:[^\n]*\*MESH_VERTEX\s[^\n]*\n)*', lambda k: k.group(1) + ''.join(nl), t)
        n = [0]

        def face(k):
            i = n[0]
            n[0] += 3
            return '%sA: %d B: %d C: %d' % (k.group(1), i, i + 1, i + 2)
        return re.sub(r'(\*MESH_FACE\s+\d+:\s+)A:\s+\d+\s+B:\s+\d+\s+C:\s+\d+', face, t)
    return re.sub(r'\*MESH_NUMVERTEX.*?(?=\*GEOMOBJECT|\*LIGHTOBJECT|\Z)', mesh, text, flags=re.S)


def grid(n):
    s = ['*GEOMOBJECT {\n\t*NODE_NAME "dense_grid"\n\t*MESH {\n\t\t*TIMEVALUE 0\n\t\t*MESH_NUMVERTEX %d\n\t\t*MESH_NUMFACES %d\n'
         '\t\t*MESH_VERTEX_LIST {\n' % (n * n, 2 * (n - 1) ** 2)]
    s += ['\t\t\t*MESH_VERTEX %d\t%d.0\t%d.0\t0.0\n' % (y * n + x, x * 4, y * 4) for y in range(n) for x in range(n)]
    s.append('\t\t}\n\t\t*MESH_FACE_LIST {\n')
    i = 0
    for y in range(n - 1):
        for x in range(n - 1):
            a = y * n + x
            for f in ((a, a + 1, a + n), (a + 1, a + n + 1, a + n)):
                s.append('\t\t\t*MESH_FACE %d:    A: %d B: %d C: %d AB: 1 BC: 1 CA: 1\t *MESH_SMOOTHING 1 \t*MESH_MTLID 0\n' % ((i,) + f))
                i += 1
    s.append('\t\t}\n\t}\n\t*MATERIAL_REF 0\n}\n')
    return ''.join(s)


def made_up(exe, work, ases):
    """A split map and a map with a grid; returns the number of failures."""
    fails = 0
    out, ref = os.path.join(work, 'made.smd'), os.path.join(work, 'made_ref.smd')
    src = os.path.join(work, 'made.ase')
    for ase in ases:
        rc, log = run(exe, ase, ref)
        m = re.search(r'(\d+) vertices, (\d+) faces', log)
        if rc or not m or not (LIMIT < 3 * int(m.group(2)) and int(m.group(1)) < 50000):
            continue
        text = open(ase, encoding='latin-1', newline='').read().replace('\r\n', '\n')
        open(src, 'w', encoding='latin-1', newline='').write(split(text))
        rc, log = run(exe, src, out)
        bad = ['refused: ' + log[:200]] if rc else same_faces(load(out), load(ref), True)
        if 'identical vertices merged' not in log:
            bad.append('nothing merged')
        rcn, _ = run(exe, src, os.path.join(work, 'made_never.smd'), '--weld', 'never')
        if rcn == 0:
            bad.append('--weld never wrote a broken map')
        print('%-5s split to 3 vertices a face: %s  %s' % ('DIFF' if bad else 'ok', os.path.basename(ase), '; '.join(bad) or log.strip().replace('\n', ' |')))
        fails += bool(bad)
        open(src, 'w', encoding='latin-1', newline='').write(text.rstrip() + '\n' + grid(300))
        open(out, 'wb').write(b'the old file')
        r = subprocess.run([exe, '--ase2smd', src, out, 'field\\test'], capture_output=True)
        err = r.stderr.decode('utf-8', 'replace')
        bad = []
        if r.returncode == 0 or 'ERROR' not in err or 'dense_grid' not in err:
            bad.append('not refused as it should be')
        if open(out, 'rb').read() != b'the old file':
            bad.append('the old .smd was touched')
        print('%-5s with a 300 x 300 grid: exit code %d, %s %s' % ('DIFF' if bad else 'ok', r.returncode, err.strip(), '; '.join(bad)))
        fails += bool(bad)
        break
    else:
        print('(no map here fits the made-up tests)')
    for p in (out, ref, src):
        if os.path.exists(p):
            os.remove(p)
    return fails


def main():
    a = sys.argv[1:]
    exe, work = os.path.abspath(a[0]), a[1]
    a = a[2:]
    old = None
    if a[0] == '--old':
        old = os.path.abspath(a[1])
        a = a[2:]
    os.makedirs(work, exist_ok=True)
    ases = []
    for p in a:
        if os.path.isfile(p):
            ases.append(p)
        for dp, _, fn in os.walk(p):
            ases += [os.path.join(dp, f) for f in sorted(fn) if f.lower().endswith('.ase')]
    n = {}
    jobs = [(i, p, exe, old, work) for i, p in enumerate(ases)]
    tot = [0, 0]
    with concurrent.futures.ProcessPoolExecutor(max(1, (os.cpu_count() or 2) - 2)) as ex:
        for ase, what, text, before, after in ex.map(one, jobs):
            n[what] = n.get(what, 0) + 1
            tot[0] += before
            tot[1] += after
            if what != 'ok':
                print('%-5s %s  %s' % (what, ase, text), flush=True)
    print('%d files: %s; vertices %d, merged everywhere %d' % (len(ases), n, tot[0], tot[1]))
    f = made_up(exe, work, ases)
    return 1 if f or n.get('DIFF') or n.get('FAIL') else 0


if __name__ == '__main__':
    sys.exit(main())
