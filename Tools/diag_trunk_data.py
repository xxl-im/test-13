import json, math
import numpy as np

path = r'c:/Users/sherr/test-13/Assets/unity_animations/sample_检查_unity_anim.json'
d = json.load(open(path, encoding='utf-8'))
frames = d['frames']
print('frames:', len(frames), 'fps:', d['fps'])

def pos(fr, name):
    for bp in fr['bone_poses']:
        if bp['bone_name'] == name and bp.get('local_position'):
            return np.array(bp['local_position'], dtype=float)
    return None

chain = ['Hips','Spine','Chest','UpperChest','Neck','Head']
UP = np.array([0.0, 1.0, 0.0])

def quat_from_to(v_from, v_to):
    a = v_from / np.linalg.norm(v_from)
    b = v_to / np.linalg.norm(v_to)
    dot = float(np.dot(a, b))
    if dot > 0.999999: return np.array([0,0,0,1.0])
    if dot < -0.999999:
        perp = np.array([1.0,0,0]) if abs(a[0]) < 0.9 else np.array([0,1.0,0])
        ax = np.cross(a, perp); ax /= np.linalg.norm(ax)
        return np.concatenate([ax, [0.0]])
    cr = np.cross(a, b)
    s = math.sqrt((1.0 + dot) * 2.0)
    return np.concatenate([cr / s, [s / 2.0]])

def rot(q, v):
    x, y, z, w = q
    t = 2.0 * np.cross(np.array([x,y,z]), v)
    return v + w * t + np.cross(np.array([x,y,z]), t)

def segang(q, pa, pb):
    if pa is None or pb is None: return None
    v = rot(q, pb - pa)
    n = np.linalg.norm(v)
    if n < 1e-8: return None
    return math.degrees(math.acos(np.clip(np.dot(v/n, UP), -1, 1)))

n = len(frames)
samples = [int(i * (n-1) / 8) for i in range(9)]
print('%6s %8s %8s %8s %8s %8s %10s %10s' % ('frame','HpSp','SpCh','ChUC','UCNk','NkHd','ChestOff','HeadOff'))
offs_chest, offs_head = [], []
for fi in range(n):
    fr = frames[fi]
    p = {nm: pos(fr, nm) for nm in chain}
    if p['Hips'] is None or p['Neck'] is None:
        continue
    up_data = p['Neck'] - p['Hips']
    q = quat_from_to(up_data, UP)   # 播放器当前的倾斜校正
    vals = []
    for a, b in [('Hips','Spine'),('Spine','Chest'),('Chest','UpperChest'),('UpperChest','Neck'),('Neck','Head')]:
        a2 = segang(q, p.get(a), p.get(b))
        vals.append('%.1f' % a2 if a2 is not None else '-')
    def offset(name):
        if p.get(name) is None: return None
        c = rot(q, p[name]); h = rot(q, p['Hips']); hd = rot(q, p['Head'])
        line = hd - h; ln = np.linalg.norm(line)
        if ln < 1e-8: return None
        v = c - h
        return float(np.linalg.norm(v - np.dot(v, line/ln) * line/ln))
    oc, oh = offset('Chest'), offset('Head')
    if oc is not None: offs_chest.append((fi, oc))
    if oh is not None: offs_head.append((fi, oh))
    show = fi in samples
    if show:
        print('%6d %8s %8s %8s %8s %8s %10s %10s' % (fi, vals[0], vals[1], vals[2], vals[3], vals[4],
              ('%.3f' % oc) if oc is not None else '-', ('%.3f' % oh) if oh is not None else '-'))

import statistics as st
def summary(offs, name):
    if not offs: return
    arr = [o for _, o in offs]
    worst = max(offs, key=lambda t: t[1])
    print('%s: n=%d  mean=%.3f  median=%.3f  max=%.3f (frame %d)' % (name, len(arr), st.mean(arr), st.median(arr), worst[1], worst[0]))
summary(offs_chest, 'Chest偏离Hips-Head直线')
summary(offs_head,  'Head偏离Hips-Head直线')
