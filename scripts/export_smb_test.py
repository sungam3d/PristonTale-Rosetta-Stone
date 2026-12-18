"""Animation only (.smb), both ways, in 3ds Max and Blender.

    python export_smb_test.py <smd2ase.exe> <work folder> <game folder> [--max <3dsmaxbatch.exe>] [--blender <blender.exe>]

Each case: import the character in T-pose, put the .smb on it ("Animation only"), export it as .smb over a copy.
The bones must move as the original file's do over the whole timeline (within 0.2 units: rounding adds up along
the hundreds of keys of a class file's cloth chains), none may be missing, the old file is kept
as .bak.  A scene without animation must be refused with the file left alone.
"""
import contextlib
import filecmp
import os
import shutil
import subprocess
import sys
import threading

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
TOOLS = os.path.join(os.path.dirname(HERE), 'tools')
CASES = [(r'char\monster\Tees\Tees.smd', r'char\monster\Tees\Tees.smb'),
         (r'char\tmABCD\MmbA01.smd', r'char\tmABCD\m1.smb')]

MAX_SCRIPT = r'''
global PTT_Log = createFile @"@LOG@" encoding:#utf8
fileIn @"@TOOLS@\max\PT_ASE_Importer.ms"
(
    PTASE_Converter = @"@EXE@"
    for j in #(@JOBS@) do try
    (
        resetMaxFile #noPrompt
        local o = deepCopy PTASE_Opts
        o[10] = #tpose
        PTASE_ImportFiles #(PTASE_ToAse j[1]) opts:o zoom:false
        local r = PTASE_ExportFile j[3] nodes:(objects as array) includeHidden:true
        format "RESULT none % % %\n" j[3] r[1] (substituteString r[2] "\n" " ") to:PTT_Log
        local n = PTASE_ApplyAnimation (PTASE_ToAse j[2])
        local t0 = timestamp()
        r = PTASE_ExportFile j[3] nodes:(objects as array) includeHidden:true
        format "RESULT smb % % (% bones, % s) %\n" j[3] r[1] n ((timestamp() - t0) / 1000) (substituteString r[2] "\n" " ") to:PTT_Log
        flush PTT_Log
    )
    catch (format "RESULT exception % %\n" j[3] (getCurrentException()) to:PTT_Log)
    PTASE_OpenExport()
    PTASE_ExportRollout.rdoType.state = 3
    PTASE_ExportRollout.rdoType.changed 3
    format "RESULT window % | textures % animation %\n" PTASE_ExportRollout.lblNext.text PTASE_ExportRollout.chkCopyTex.enabled PTASE_ExportRollout.ddAnim.enabled to:PTT_Log
    closeRolloutFloater PTASE_ExpFloater
    format "RESULT end\n" to:PTT_Log
    close PTT_Log
)
'''
BL_SCRIPT = r'''
import sys, time
sys.path.insert(0, @ADDONS@)
import bpy
import io_scene_pt_ase as A
A.register()
def run(f, **kw):
    try:
        return '%s' % f(**kw)
    except RuntimeError as e:
        return 'ERROR ' + ' '.join(str(e).split())
for smd, smb, out in @JOBS@:
    bpy.ops.wm.read_homefile(use_empty=True)
    run(bpy.ops.import_scene.pt_ase, filepath=smd, what='CHAR_TPOSE')
    print('RESULT none', out, run(bpy.ops.export_scene.pt_ase, filepath=out, which='ALL', save_as='SMB'))
    a = run(bpy.ops.import_scene.pt_ase, filepath=smb, what='ANIM_ONLY')
    t = time.time()
    print('RESULT smb', out, run(bpy.ops.export_scene.pt_ase, filepath=out, which='ALL', save_as='SMB'), 'import', a, '%.0f s' % (time.time() - t))
A.unregister()
print('RESULT end')
'''


def bones_diff(exe, a, b, d):
    """(bones only in a, only in b, largest distance and turn between the same bones over the timeline, last ticks)."""
    import numpy as np
    from ase_pose import Rig
    rigs = []
    for k, f in enumerate((a, b)):
        o = os.path.join(d, str(k))
        shutil.rmtree(o, ignore_errors=True)
        subprocess.run([exe, f, '-o', o], capture_output=True)
        p = next(os.path.join(dp, x) for dp, _, fn in os.walk(o) for x in fn if x.lower().endswith('.ase'))
        with contextlib.redirect_stdout(None):
            rigs.append(Rig(p))
    ra, rb = rigs
    na, nb = set(ra.bones), set(rb.bones)
    last = [max([k[0] for x in r.bones.values() for k in x.rot + x.pos] or [0]) for r in rigs]

    def worlds(r, t):
        w = {}

        def go(n):
            if n not in w:
                R, p = r._local(r.bones[n], t)
                q = r.bones[n].parent
                if q in r.bones:
                    PR, pp = go(q)
                    R, p = R @ PR, p @ PR + pp
                w[n] = (R, p)
            return w[n]
        for n in r.bones:
            go(n)
        return w
    dp = dr = 0.0
    for t in np.linspace(0, last[0], 80):
        wa, wb = worlds(ra, t), worlds(rb, t)
        for n in na & nb:
            dp = max(dp, float(np.abs(wa[n][1] - wb[n][1]).max()))
            dr = max(dr, float(np.abs(wa[n][0] - wb[n][0]).max()))
    return na - nb, nb - na, dp, dr, last


def program(name, run, exe, work, game, log):
    w = os.path.join(work, name)
    shutil.rmtree(w, ignore_errors=True)
    jobs = []
    for smd, smb in CASES:
        out = os.path.join(w, 'out', smb)
        os.makedirs(os.path.dirname(out), exist_ok=True)
        shutil.copy2(os.path.join(game, smb), out)
        jobs.append((os.path.join(game, smd), os.path.join(game, smb), out))
    text = run(w, jobs)
    bad = 0

    def say(ok, t):
        nonlocal bad
        bad += not ok
        log.append('%-7s %-5s %s' % (name, 'ok' if ok else 'FAIL', t))
    say('RESULT end' in text, 'ran to the end' if 'RESULT end' in text else 'stopped early:\n' + text[-3000:])
    for smd, smb, out in jobs:
        n = os.path.basename(smb)
        lines = [x for x in text.splitlines() if x.startswith('RESULT') and out in x]
        for x in lines:
            log.append(name + '   ' + x.replace(out, n)[:330])
        none = next((x for x in lines if x.startswith('RESULT none')), '')
        say('ERR' in none, n + ': without animation it is refused')
        if not os.path.isfile(out + '.bak'):
            say(False, n + ': not exported')
            continue
        say(filecmp.cmp(smb, out + '.bak', False), n + ': the original is kept as .bak')
        a, b, dp, dr, last = bones_diff(exe, smb, out, os.path.join(w, 'd'))
        say(not a and not b, '%s: the same bones (missing %s, extra %s)' % (n, sorted(a)[:5], sorted(b)[:5]))
        say(dp < 0.2 and dr < 0.02, '%s: bones within %.4f units, %.5f turn of the original over the timeline' % (n, dp, dr))
        say(abs(last[0] - last[1]) <= 160, '%s: timeline %s ticks' % (n, last))
    log += [name + '   ' + x for x in text.splitlines() if x.startswith('RESULT window')]
    return bad


def main():
    a = sys.argv[1:]

    def opt(n):
        if n in a:
            i = a.index(n)
            v = a[i + 1]
            del a[i:i + 2]
            return v
    mx, bl = opt('--max'), opt('--blender')
    exe, work, game = map(os.path.abspath, a[:3])

    def fill(s, **kw):
        for k, v in kw.items():
            s = s.replace('@' + k + '@', v)
        return s

    def run_max(w, jobs):
        ms, lg = os.path.join(w, 't.ms'), os.path.join(w, 'log.txt')
        open(ms, 'w', encoding='utf-8-sig').write(fill(
            MAX_SCRIPT, LOG=lg, TOOLS=TOOLS, EXE=exe,
            JOBS=', '.join('#(@"%s", @"%s", @"%s")' % j for j in jobs)))
        r = subprocess.run([mx, ms, '-v', '5'], capture_output=True, timeout=1500)
        t = r.stdout.decode('utf-16-le' if r.stdout[1:2] == b'\0' else 'utf-8', 'replace').replace('\r', '')
        return t + '\n' + (open(lg, encoding='utf-8-sig').read() if os.path.exists(lg) else '')

    def run_bl(w, jobs):
        app = os.path.join(w, 'appdata', 'PT_SMD2ASE')
        os.makedirs(app)
        open(os.path.join(app, 'converter.txt'), 'w', encoding='utf-8').write(exe)
        py = os.path.join(w, 't.py')
        open(py, 'w', encoding='utf-8').write(fill(BL_SCRIPT, ADDONS=repr(os.path.join(TOOLS, 'blender')), JOBS=repr(jobs)))
        env = dict(os.environ, APPDATA=os.path.dirname(app), BLENDER_USER_RESOURCES=os.path.join(w, 'user'),
                   PYTHONDONTWRITEBYTECODE='1', PYTHONIOENCODING='utf-8')
        r = subprocess.run([bl, '--background', '--factory-startup', '--python', py], capture_output=True, env=env, timeout=1500)
        return (r.stdout + r.stderr).decode('utf-8', 'replace').replace('\r', '')
    todo = ([('max', run_max)] if mx else []) + ([('blender', run_bl)] if bl else [])
    res, logs = {}, {n: [] for n, _ in todo}

    def go(n, f):
        try:
            res[n] = program(n, f, exe, work, game, logs[n])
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
