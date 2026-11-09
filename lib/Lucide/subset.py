# Rebuilds Lucide.ttf with only the icons listed in UnityModManager/Icons.cs.
# usage: python3 subset.py <lucide-static package>/font/lucide.ttf   (fonttools; lucide-static is on npm)
import os, re, sys
from fontTools import subset
from fontTools.ttLib import TTFont

here = os.path.dirname(os.path.abspath(__file__))
source = open(os.path.join(here, '..', '..', 'UnityModManager', 'Icons.cs'), encoding='utf-8-sig').read()
codes = sorted({int(c, 16) for c in re.findall(r'"\\u([0-9a-fA-F]{4})"', source)})

font = TTFont(sys.argv[1])
subsetter = subset.Subsetter(subset.Options(hinting=False, layout_features=[], name_IDs=['*'], notdef_outline=True))
subsetter.populate(unicodes=codes)
subsetter.subset(font)
# The line box is the glyph box, so an icon centred as text is centred on its glyph.
em = font['head'].unitsPerEm
hhea, os2 = font['hhea'], font['OS/2']
hhea.ascent = os2.sTypoAscender = os2.usWinAscent = em
hhea.descent = os2.sTypoDescender = os2.usWinDescent = 0
hhea.lineGap = os2.sTypoLineGap = 0
font.save(os.path.join(here, 'Lucide.ttf'))
print(len(codes), 'icons')
