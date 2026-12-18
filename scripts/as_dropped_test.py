"""The window's output layout (smd2ase --as-dropped): a file gives that file, a folder gives that folder.

  python scripts/as_dropped_test.py <smd2ase.exe> <work folder> <game folder>

Checks, with files of the game folder (only read): a single file writes nothing else; a dropped folder
comes out with the same files in the same subfolders and nothing beside it; two of the same name do not
mix; writing a folder over itself is refused; and going back (ENCODE) gives the same bytes as the game's
own layout does, although char\\monster\\... is no longer in the path.
"""
import filecmp
import os
import shutil
import subprocess
import sys

EXE, WORK, GAME = [os.path.abspath(a) for a in sys.argv[1:4]]
shutil.rmtree(WORK, ignore_errors=True)
os.makedirs(WORK)
ENV = dict(os.environ, PT_ROSETTA_DATA=os.path.join(WORK, 'data'))
bad = 0


def say(ok, text):
    global bad
    bad += not ok
    print('%-5s %s' % ('ok' if ok else 'WRONG', text), flush=True)


def run(*a):
    r = subprocess.run([EXE] + list(a), capture_output=True, env=ENV)
    return r.returncode, (r.stdout + r.stderr).decode('utf-8', 'replace')


def tree(d):
    return {os.path.relpath(os.path.join(dp, f), d) for dp, _, fn in os.walk(d) for f in fn}


def g(*p):
    return os.path.join(GAME, *p)


def w(*p):
    return os.path.join(WORK, *p)


def low(s):
    return {x.lower() for x in s}


# ---------------------------------------------------------------- single files
INFO = next(os.path.join(dp, f) for dp, _, fn in os.walk(g('char', 'monster')) for f in fn if f.lower().endswith('.inx'))
for i, (f, want) in enumerate([
        (g('Field', 'forest', 'fore-3.smd'), ['fore-3.ase']),
        (g('char', 'monster', 'Tees', 'Tees.smd'), ['tees.ase']),
        (g('image', 'Sinimage', 'Items', 'DropItem', 'itBC101.smd'), ['itbc101.ase'])]):
    rc, t = run('--client', '--as-dropped', f, '-o', w('one%d' % i))
    say(rc == 0 and low(tree(w('one%d' % i))) == set(want), 'single %s -> %s' % (os.path.basename(f), sorted(tree(w('one%d' % i)))))
    print('      ' + '\n      '.join(x for x in t.splitlines() if x.startswith(('note', 'OK', 'ERR'))))
rc, t = run('--client', '--as-dropped', '--no-server-copy', INFO, '-o', w('inx'))
say(rc == 0 and len(tree(w('inx'))) == 1, 'single %s -> %s' % (os.path.basename(INFO), sorted(tree(w('inx')))))

# ---------------------------------------------------------------- folders
STEM = {'.smd': '.ase', '.bgm': '.bgm.wav'}
FOLDERS = [g('Field', 'forest'), g('char', 'monster', 'Tees'), os.path.dirname(INFO), g('sky')]
FOLDERS = list(dict.fromkeys(FOLDERS))
NAMES = []
for d in FOLDERS:
    n = os.path.basename(d)
    if n.lower() in low(NAMES):
        continue
    NAMES.append(n)
    rc, t = run('--client', '--as-dropped', d, '-o', w('out'))
    say(rc == 0, '%s converted%s' % (n, '' if rc == 0 else ': ' + t[-600:]))
    top = set(os.listdir(w('out')))
    say(top == set(NAMES), '%s: only the dropped folder(s) in the output: %s' % (n, sorted(top)))
    src, out = tree(d), low(tree(w('out', n)))
    want = {(os.path.splitext(x)[0] + STEM[os.path.splitext(x)[1].lower()] if os.path.splitext(x)[1].lower() in STEM else x).lower()
            for x in src if os.path.splitext(x)[1].lower() in ('.smd', '.bmp', '.tga', '.wav', '.bgm')}
    extra = {x for x in out - want if not x.startswith('_server') and x != 'missing_textures.txt'
             and not x.endswith(('_motions.ase', '.ini', '.inf', '.in', '.txt'))}
    say(not (want - out) and not extra, '%s: %d files in their subfolders; missing %s, extra %s' % (n, len(want), sorted(want - out)[:5], sorted(extra)[:5]))

# ---------------------------------------------------------------- back to the game: same bytes as from the game's layout
for d in FOLDERS[:3]:
    n = os.path.basename(d)
    rel = os.path.relpath(d, GAME)
    run('--client', d, '-o', w('layout'))
    run('--to-game', w('layout', rel), '-o', w('gameA'))
    rc, t = run('--to-game', '--as-dropped', w('out', n), '-o', w('gameB'))
    a, b = tree(w('gameA', rel)), tree(w('gameB', n))
    ma, mb = {x.lower(): x for x in a}, {x.lower(): x for x in b}
    diff = [x for x in ma if x in mb and not filecmp.cmp(w('gameA', rel, ma[x]), w('gameB', n, mb[x]), False)]
    kinds = {}
    for x in ma:
        kinds[os.path.splitext(x)[1]] = kinds.get(os.path.splitext(x)[1], 0) + 1
    say(rc == 0 and set(ma) == set(mb) and not diff, '%s back: %s same; only one side %s, bytes differ %s' % (
        n, kinds, sorted(set(ma) ^ set(mb))[:5], diff[:5]))
    say(all(os.sep not in os.path.relpath(p, w('gameB')) for p in [w('gameB', n)]) and set(os.listdir(w('gameB'))) <= set(NAMES),
        '%s back: only the dropped folder(s)' % n)
run('--to-game', '--as-dropped', w('one1', 'Tees.ase'), '-o', w('back1'))
say(low(tree(w('back1'))) == {'tees.smd', 'tees.smb'}, 'single Tees.ase back -> %s' % sorted(tree(w('back1'))))
for x in tree(w('back1')):
    y = w('gameA', 'char', 'monster', 'Tees', x)
    say(os.path.exists(y) and filecmp.cmp(w('back1', x), y, False), 'single %s: same bytes as from the folder' % x)
run('--to-game', '--as-dropped', w('one0', 'fore-3.ase'), '-o', w('back0'))
say(low(tree(w('back0'))) == {'fore-3.smd'}, 'single fore-3.ase back -> %s' % sorted(tree(w('back0'))))

# ---------------------------------------------------------------- same names, itself
a, b = w('x', 'Tees'), w('y', 'Tees')
shutil.copytree(g('char', 'monster', 'Tees'), a)
shutil.copytree(g('char', 'monster', 'Tees'), b)
rc, t = run('--client', '--as-dropped', a, b, '-o', w('two'))
say(rc == 0 and set(os.listdir(w('two'))) == {'Tees', 'Tees (2)'}, 'two folders of one name: %s' % sorted(os.listdir(w('two'))))
before = tree(a)
rc, t = run('--client', '--as-dropped', a, '-o', w('x'))
say(rc != 0 and tree(a) == before, 'a folder over itself is refused: ' + t.strip()[-160:])
# ---------------------------------------------------------------- loose files, output next to or inside them
m = w('loose', 'mod')
shutil.copytree(g('char', 'monster', 'Tees'), os.path.join(m, 'sub'))
shutil.copy(g('Field', 'forest', 'fore-3.smd'), m)
src = {x: open(os.path.join(m, x), 'rb').read() for x in tree(m)}
rc, t = run('--client', '--as-dropped', os.path.join(m, 'fore-3.smd'), '-o', m)
say(rc == 0 and tree(m) - set(src) == {'fore-3.ase'}, 'a loose file, output beside it')
os.remove(os.path.join(m, 'fore-3.ase'))
for k in (1, 2):
    rc, t = run('--client', '--as-dropped', m, '-o', os.path.join(m, 'out'))
    got = {x.replace(os.sep, '/') for x in tree(os.path.join(m, 'out')) if '_server' not in x}
    say(rc == 0 and {'mod/fore-3.ase', 'mod/sub/Tees.ase'} <= got and not any('/out/' in x for x in got), 'a folder, output inside it, time %d: %d files' % (k, len(got)))
tga = next(x for x in src if x.lower().endswith('.tga'))
rc, t = run('--client', '--as-dropped', os.path.join(m, tga), '-o', os.path.join(m, 'sub'))
say(rc != 0, 'a texture over itself is refused')
rc, t = run('--to-game', '--as-dropped', os.path.join(m, tga), '-o', os.path.join(m, 'sub'))
say(rc != 0, 'ENCODE over itself is refused')
say(all(open(os.path.join(m, x), 'rb').read() == b for x, b in src.items()), 'the originals are unchanged')
print('%d problem(s)' % bad)
sys.exit(bad != 0)
