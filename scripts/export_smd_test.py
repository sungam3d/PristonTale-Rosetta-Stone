"""Export to .smd from 3ds Max and Blender: import game files, export them as .smd and as .ase, compare.

    python export_smd_test.py <smd2ase.exe> <work folder> <file.smd> ... [--max <3dsmaxbatch.exe>] [--blender <blender.exe>]

Each .smd is copied to <work>/game/<its path from char or Field on>, imported by the plug-in, and exported over a copy
(the .bak must be the original) and as .ase.  The exported .smd must be what ENCODE makes of that .ase, byte
for byte; against the original: the same number of objects, faces and - models - bones.
Also: a map too big for the game must be refused with the old file left alone.
The plug-ins are the ones in tools\\ (Blender: as a package in a scratch profile).
"""
import contextlib
import filecmp
import os
import re
import shutil
import subprocess
import sys
import threading

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
TOOLS = os.path.join(os.path.dirname(HERE), 'tools')

MAX_SCRIPT = r'''
global PTT_Log = createFile @"%(log)s" encoding:#utf8
fileIn @"%(tools)s\max\PT_ASE_Importer.ms"
(
    PTASE_Converter = @"%(exe)s"
    for j in #(%(jobs)s) do
    (
        resetMaxFile #noPrompt
        local a = PTASE_ToAse j[1]
        PTASE_ImportFiles #(a) zoom:false
        local r = PTASE_ExportFile j[2] nodes:(objects as array) includeHidden:true
        format "RESULT smd % %%\n" j[2] r[1] ("\n" + r[2]) to:PTT_Log
        r = PTASE_ExportFile j[3] nodes:(objects as array) includeHidden:true copyTextures:false
        format "RESULT ase % %\n" j[3] r[1] to:PTT_Log
    )
    resetMaxFile #noPrompt
    local g = Plane length:3000 width:3000 lengthsegs:299 widthsegs:299 name:"dense_grid"
    convertToMesh g
    meshop.setNumMaps g 2
    meshop.setMapSupport g 0 true
    local r = PTASE_ExportFile @"%(big)s" nodes:#(g)
    format "RESULT big %%\n" r[1] ("\n" + r[2]) to:PTT_Log
    -- the windows open, and the export one's choice changes its hint
    PTASE_OpenExport()
    PTASE_ExportRollout.rdoType.state = 2
    PTASE_ExportRollout.rdoType.changed 2
    format "RESULT window % / %\n" PTASE_ExportRollout.btnExport.text PTASE_ExportRollout.lblNext.text to:PTT_Log
    closeRolloutFloater PTASE_ExpFloater
    format "RESULT files %\n" (PTASE_FindFiles @"%(game)s").count to:PTT_Log
    format "RESULT end\n" to:PTT_Log
    close PTT_Log
)
'''

BL_SCRIPT = r'''
import sys, os
sys.path.insert(0, %(addons)r)
import bpy
import io_scene_pt_ase as A
A.register()
def run(f, **kw):
    try:
        return f(**kw), ''
    except RuntimeError as e:
        return {'ERROR'}, str(e)
for src, smd, ase in %(jobs)r:
    bpy.ops.wm.read_homefile(use_empty=True)
    run(bpy.ops.import_scene.pt_ase, filepath=src, what='MAP_EDIT' if 'field' in src.lower() else 'CHAR_ANIM', import_lights=True, hide_collision=False)
    print('RESULT smd', smd, *run(bpy.ops.export_scene.pt_ase, filepath=smd, which='ALL', save_as='SMD'))
    print('RESULT ase', ase, *run(bpy.ops.export_scene.pt_ase, filepath=ase, which='ALL', copy_textures=False))
bpy.ops.wm.read_homefile(use_empty=True)
bpy.ops.mesh.primitive_grid_add(x_subdivisions=299, y_subdivisions=299, size=30)
bpy.context.object.name = 'dense_grid'
bpy.context.object.data.color_attributes.new('Col', 'BYTE_COLOR', 'CORNER')
print('RESULT big', *run(bpy.ops.export_scene.pt_ase, filepath=%(big)r, which='ALL', save_as='SMD'))
print('RESULT files', len(A.ase_import.find_files(%(game)r)))
A.unregister()
print('RESULT end')
'''


def counts(exe, smd, out):
    """Objects / faces / bones of a .smd, from its decoded .ase."""
    shutil.rmtree(out, ignore_errors=True)
    subprocess.run([exe, smd, '-o', out], capture_output=True)
    for dp, _, fn in os.walk(out):
        for f in fn:
            if f.lower() == os.path.splitext(os.path.basename(smd))[0].lower() + '.ase':
                t = open(os.path.join(dp, f), encoding='latin-1').read()
                return (sum(int(x) for x in re.findall(r'\*MESH_NUMFACES\s+(\d+)', t)), t.count('*PHYSIQUE_NUMVERTEXASSIGNMENT'),
                        t.count('*CONTROL_ROT_SAMPLE') or t.count('*CONTROL_ROT_TRACK'), t.count('*LIGHTOBJECT'))
    return None


def ase_in(d, smd):
    want = os.path.splitext(os.path.basename(smd))[0].lower() + '.ase'
    return next(os.path.join(dp, f) for dp, _, fn in os.walk(d) for f in fn if f.lower() == want)


def pose_diff(a, b):
    """The largest distance between the same vertex of two skinned .ase over the whole animation."""
    import numpy as np
    from ase_pose import Rig
    with contextlib.redirect_stdout(None):
        ra, rb = Rig(a), Rig(b)
    last = max([k[0] for x in ra.bones.values() for k in x.rot + x.pos] or [0])
    d = 0.0
    for t in np.linspace(0, last, 60):
        pa, pb = np.array(ra.pose(t)), np.array(rb.pose(t))
        if pa.shape != pb.shape:
            return 1e9
        d = max(d, float(np.abs(pa - pb).max()))
    return d


def game_rel(p):
    parts = os.path.abspath(p).split('\\')
    i = next(i for i, x in enumerate(parts) if x.lower() in ('char', 'field', 'image'))
    return os.path.join(*parts[i:])


def program(name, cmd_of, script, exe, work, files, log):
    w = os.path.join(work, name)
    shutil.rmtree(w, ignore_errors=True)
    jobs = []
    for f in files:
        rel = game_rel(f)
        src, smd = os.path.join(w, 'game', rel), os.path.join(w, 'out', rel)
        ase = os.path.join(w, 'ase', rel[:-4] + '.ase')
        for d in (src, smd):                                       # (with its .smb, .inx and textures)
            shutil.copytree(os.path.dirname(f), os.path.dirname(d), dirs_exist_ok=True)
        os.makedirs(os.path.dirname(ase), exist_ok=True)
        jobs.append((src, smd, ase))
    big = os.path.join(w, 'out', 'Field', 'big', 'big.smd')
    os.makedirs(os.path.dirname(big))
    open(big, 'wb').write(b'the old file')
    out, n_out = cmd_of(w, script, dict(tools=TOOLS, exe=exe, big=big, game=os.path.join(w, 'game')), jobs)
    bad = 0

    def say(ok, text):
        nonlocal bad
        bad += not ok
        log.append('%-7s %-5s %s' % (name, 'ok' if ok else 'FAIL', text))
    say('RESULT end' in out, 'ran to the end' if 'RESULT end' in out else 'stopped early:\n' + out[-3000:])
    for (src, smd, ase), orig in zip(jobs, files):
        tag = os.path.basename(orig)
        m = re.search(r'RESULT smd ' + re.escape(smd) + r'.*?(?=RESULT)', out, re.S)
        log.append(name + '   ' + (m.group(0).strip().replace('\n', '\n        ') if m else 'no result for ' + tag))
        say(os.path.isfile(smd + '.bak') and filecmp.cmp(orig, smd + '.bak', False), tag + ': the original is kept as .bak')
        if not os.path.isfile(ase):
            say(False, tag + ': no .ase')
            continue
        enc = os.path.join(w, 'enc')
        shutil.rmtree(enc, ignore_errors=True)
        # (the map's lighting is read from the .smd in the output folder)
        rel = game_rel(orig)
        os.makedirs(os.path.dirname(os.path.join(enc, rel)))
        shutil.copy2(orig, os.path.join(enc, rel))
        r = subprocess.run([exe, '--to-game', os.path.join(w, 'ase', rel[:-4] + '.ase'), '-o', enc], capture_output=True)
        a, b = os.path.join(enc, rel), smd
        say(filecmp.cmp(a, b, False), tag + ': the .smd is what ENCODE makes of the .ase')
        smb = rel[:-4] + '.smb'
        if os.path.isfile(os.path.join(enc, smb)) or os.path.isfile(smd[:-4] + '.smb.bak'):
            say(os.path.isfile(os.path.join(enc, smb)) and filecmp.cmp(os.path.join(enc, smb), smd[:-4] + '.smb', False),
                tag + ': its .smb too')
        c0, c1 = counts(exe, orig, os.path.join(w, 'd0')), counts(exe, smd, os.path.join(w, 'd1'))
        # (keys may be fewer or more - both programs thin out or line up keys - the motion must be the same)
        ok = bool(c0 and c1) and c0[:2] + c0[3:] == c1[:2] + c1[3:] and bool(c1[2]) == bool(c0[2])
        if ok and c0[1]:
            d = pose_diff(ase_in(os.path.join(w, 'd0'), orig), ase_in(os.path.join(w, 'd1'), smd))
            say(d < 0.05, '%s: every vertex within %.4f units of the original through the animation' % (tag, d))
        say(ok, '%s: faces, skinned meshes, keys, lights %s, original %s' % (tag, c1, c0))
    m = re.search(r'RESULT big.*?(?=RESULT)', out, re.S)
    say(bool(m) and '65535' in m.group(0) and open(big, 'rb').read() == b'the old file',
        'too big: ' + (' '.join(m.group(0).split())[:260] if m else 'no result'))
    for x in re.findall(r'RESULT (?:window|files).*', out):
        log.append(name + '   ' + x.strip())
    return bad


def run_max(maxexe):
    def f(w, script, v, jobs):
        v = dict(v, log=os.path.join(w, 'log.txt'), jobs=', '.join('#(@"%s", @"%s", @"%s")' % j for j in jobs))
        ms = os.path.join(w, 'test.ms')
        open(ms, 'w', encoding='utf-8-sig').write(re.sub(r'%\((\w+)\)s', lambda m: v[m.group(1)], script))
        r = subprocess.run([maxexe, ms, '-v', '5'], capture_output=True, timeout=900)
        t = r.stdout
        t = t.decode('utf-16-le' if t[1:2] == b'\0' else 'utf-8', 'replace').replace('\r', '')
        if os.path.exists(v['log']):
            t += '\n' + open(v['log'], encoding='utf-8-sig').read()
        return t, r.returncode
    return f


def run_blender(bexe, exe):
    def f(w, script, v, jobs):
        app = os.path.join(w, 'appdata')
        os.makedirs(os.path.join(app, 'PT_SMD2ASE'))
        open(os.path.join(app, 'PT_SMD2ASE', 'converter.txt'), 'w', encoding='utf-8').write(exe)
        py = os.path.join(w, 'test.py')
        open(py, 'w', encoding='utf-8').write(script % dict(v, jobs=jobs, addons=os.path.join(TOOLS, 'blender')))
        env = dict(os.environ, APPDATA=app, BLENDER_USER_RESOURCES=os.path.join(w, 'user'), PYTHONDONTWRITEBYTECODE='1',
                   PYTHONIOENCODING='utf-8')
        r = subprocess.run([bexe, '--background', '--factory-startup', '--python', py], capture_output=True, env=env, timeout=900)
        return (r.stdout + r.stderr).decode('utf-8', 'replace').replace('\r', ''), r.returncode
    return f


def main():
    a = sys.argv[1:]

    def opt(n):
        if n in a:
            i = a.index(n)
            v = a[i + 1]
            del a[i:i + 2]
            return v
    mx, bl = opt('--max'), opt('--blender')
    exe, work, files = os.path.abspath(a[0]), os.path.abspath(a[1]), a[2:]
    todo = []
    if mx:
        todo.append(('max', run_max(mx), MAX_SCRIPT))
    if bl:
        todo.append(('blender', run_blender(bl, exe), BL_SCRIPT))
    res, logs = {}, {n: [] for n, _, _ in todo}

    def go(n, c, s):
        try:
            res[n] = program(n, c, s, exe, work, files, logs[n])
        except Exception as e:
            res[n] = 1
            logs[n].append('%s FAIL %r' % (n, e))
    th = [threading.Thread(target=go, args=t) for t in todo]
    [t.start() for t in th]
    [t.join() for t in th]
    for n in logs:
        print('\n'.join(logs[n]))
    print({n: '%d problem(s)' % b for n, b in res.items()})
    return 1 if any(res.values()) else 0


if __name__ == '__main__':
    sys.stdout.reconfigure(encoding='utf-8')
    sys.exit(main())
