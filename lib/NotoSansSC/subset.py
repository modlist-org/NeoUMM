# Rebuilds NotoSansSC-Regular.otf and NotoSansSC-Medium.otf here: a Chinese window's font, cut from 8 MB to under 2 MB by
# keeping Latin, punctuation and GB2312 (its 6763 hanzi cover everyday Simplified Chinese). Rarer characters fall back to an
# OS font, as all Chinese did before.
# usage: python3 subset.py <noto-cjk>/Sans/SubsetOTF/SC   (github.com/notofonts/noto-cjk, Sans2.004; fonttools)
import os, sys
from fontTools import subset
from fontTools.ttLib import TTFont

here = os.path.dirname(os.path.abspath(__file__))
codes = set(range(0x20, 0x7F)) | set(range(0xA0, 0x180)) | set(range(0x2000, 0x2070)) | set(range(0x3000, 0x3040)) | set(range(0xFF00, 0xFFF0))
for hi in range(0xA1, 0xF8):
    for lo in range(0xA1, 0xFF):
        try:
            codes |= {ord(c) for c in bytes([hi, lo]).decode('gb2312')}
        except UnicodeDecodeError:
            pass

for weight in ('Regular', 'Medium'):
    font = TTFont(os.path.join(sys.argv[1], f'NotoSansSC-{weight}.otf'))
    subsetter = subset.Subsetter(subset.Options(hinting=False, layout_features=['*'], name_IDs=['*'], notdef_outline=True))
    subsetter.populate(unicodes=codes)
    subsetter.subset(font)
    font.save(os.path.join(here, f'NotoSansSC-{weight}.otf'))
print(len(codes), 'characters')
