#!/usr/bin/env python3
"""Turns the phone mocks' icon sprite (docs/design/mock.js + phone/phone.js) into Android VectorDrawables."""
import re, sys, os, json

root = sys.argv[1]
out = sys.argv[2]

def sprite(path):
    text = open(path).read()
    block = text[text.index('var P = {'):]
    block = block[:block.index('};')]
    return dict(re.findall(r"(\w+):\s*'([^']*)'", block))

P = {}
P.update(sprite(os.path.join(root, 'docs/design/mock.js')))
P.update(sprite(os.path.join(root, 'docs/design/phone/phone.js')))

# The "10" inside back10/fwd10 is SVG text; drawable vectors have no text, so it is drawn as two shapes.
TEN = ('M9.15 12.15 10.45 11h1.05v5.3h-1.25v-3.75l-.9.65z'
       'M13.95 11c1.05 0 1.75 1.05 1.75 2.65s-.7 2.65-1.75 2.65-1.75-1.05-1.75-2.65.7-2.65 1.75-2.65z'
       'm0 1.05c-.35 0-.55.55-.55 1.6s.2 1.6.55 1.6.55-.55.55-1.6-.2-1.6-.55-1.6z')

def f(v):
    return float(v)

def rect(a):
    x, y, w, h = f(a['x']), f(a['y']), f(a['width']), f(a['height'])
    r = f(a.get('rx', '0'))
    if r <= 0:
        return f'M{x} {y}h{w}v{h}h{-w}z'
    return (f'M{x + r} {y}H{x + w - r}A{r} {r} 0 0 1 {x + w} {y + r}V{y + h - r}A{r} {r} 0 0 1 {x + w - r} {y + h}'
            f'H{x + r}A{r} {r} 0 0 1 {x} {y + h - r}V{y + r}A{r} {r} 0 0 1 {x + r} {y}z')

def circle(a):
    cx, cy, r = f(a['cx']), f(a['cy']), f(a['r'])
    return f'M{cx - r} {cy}a{r} {r} 0 1 0 {2 * r} 0a{r} {r} 0 1 0 {-2 * r} 0z'

def attrs(s):
    return dict(re.findall(r'([\w-]+)="([^"]*)"', s))

def paths(svg, mono):
    result = []
    for tag, body in re.findall(r'<(path|rect|circle|text)\s([^>]*?)/?>', svg):
        a = attrs(body)
        if tag == 'path':
            d = a['d']
        elif tag == 'rect':
            d = rect(a)
        elif tag == 'circle':
            d = circle(a)
        else:
            d = TEN
        alpha = '1' if mono else a.get('opacity', '1')
        rule = 'evenOdd' if a.get('fill-rule') == 'evenodd' or tag == 'text' else 'nonZero'
        result.append((d, alpha, rule))
    return result

def vector(items, size=24, color='#FFFFFFFF'):
    lines = ['<?xml version="1.0" encoding="utf-8"?>',
             '<!-- Generated from the phone mocks\' icon sprite (docs/design/mock.js, docs/design/phone/phone.js). -->',
             f'<vector xmlns:android="http://schemas.android.com/apk/res/android" android:width="{size}dp" android:height="{size}dp"',
             '    android:viewportWidth="24" android:viewportHeight="24">']
    for d, alpha, rule in items:
        extra = f' android:fillAlpha="{alpha}"' if alpha != '1' else ''
        extra += ' android:fillType="evenOdd"' if rule == 'evenOdd' else ''
        lines.append(f'  <path android:fillColor="{color}"{extra} android:pathData="{d}" />')
    lines.append('</vector>')
    return '\n'.join(lines) + '\n'

want = ['mark', 'search', 'home', 'list', 'tv', 'mic', 'play', 'pause', 'plus', 'check', 'down', 'next', 'subs', 'vol',
        'back10', 'fwd10', 'power', 'volup', 'voldown', 'close', 'right', 'thumb', 'dots']
os.makedirs(out, exist_ok=True)
for name in want:
    with open(os.path.join(out, f'ic_{name}.xml'), 'w') as fh:
        fh.write(vector(paths(P[name], mono=False)))
# Notification small icon: the mark as one white silhouette.
with open(os.path.join(out, 'ic_stat_mark.xml'), 'w') as fh:
    fh.write(vector(paths(P['mark'], mono=True)))
# Launcher foreground: the amber mark (back chevron at 55%) centred in the 108 dp adaptive-icon canvas.
items = paths(P['mark'], mono=False)
lines = ['<?xml version="1.0" encoding="utf-8"?>',
         '<!-- The app icon (docs/design/app-icon.svg): the amber mark, back chevron at 55%, on ink. -->',
         '<vector xmlns:android="http://schemas.android.com/apk/res/android" android:width="108dp" android:height="108dp"',
         '    android:viewportWidth="108" android:viewportHeight="108">',
         '  <group android:scaleX="2.1" android:scaleY="2.1" android:translateX="24.6" android:translateY="28.8">']
for d, alpha, rule in items:
    extra = f' android:fillAlpha="{alpha}"' if alpha != '1' else ''
    lines.append(f'    <path android:fillColor="#FFFFB23E"{extra} android:pathData="{d}" />')
lines += ['  </group>', '</vector>']
with open(os.path.join(out, 'ic_launcher_fg.xml'), 'w') as fh:
    fh.write('\n'.join(lines) + '\n')
print('wrote', len(want) + 2, 'drawables')
